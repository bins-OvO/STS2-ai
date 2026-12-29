using System.Text.Json;
using STS2AIAgent.Config;
using STS2AIAgent.Llm;

namespace STS2AIAgent.Agent;

internal sealed partial class AgentLoop
{
    internal CoopDiagnostics? Diagnostics { get; init; }

    private async Task<AgentTurnResult> PlayReadyAsync(ActionableState ready, CancellationToken cancellationToken,
        Action<string>? checkState, Action<string>? reportPhase, Action<double?>? observeDecider)
    {
        checkState?.Invoke(ready.CompactJson);
        if (!ready.Actionable)
        {
            return new AgentTurnResult
            {
                Error = "Timed out waiting for an actionable state.",
                StateFingerprint = NoProgressPolicy.Fingerprint(ready.CompactJson),
                WaitingForGame = true,
                ToolRounds = 0,
                RequestsSpent = 0
            };
        }

        var stateJson = ready.CompactJson;
        var settings = _settings();
        if (settings.NonCombatOnlyEnabled && NonCombatOnlyPolicy.IsCombatSnapshot(stateJson))
        {
            return WaitForCombat();
        }

        var escape = await TryEscapeSandpitAsync(stateJson, cancellationToken, checkState, reportPhase);
        if (escape != null) return escape;
        // Read before the forced-move check: queued player guidance must reach a model, not be skipped.
        var playInstruction = _peekPlayInstruction?.Invoke(stateJson);
        if (playInstruction != null) CoopDiagnostics.Current?.Emit("instruction");
        var forced = await TryAutopilotAsync(stateJson, playInstruction != null, cancellationToken, checkState, reportPhase);
        if (forced != null) return forced;

        // Dual-layer mode: when a decider is wired in, Jev picks the concrete action and the LLM only
        // plans. A confident-enough Jev answer is executed here and the LLM prompt below never runs;
        // a low-confidence or failed answer falls through to it, so an unsure fast model can never
        // strand the turn -- the slow path is always there to take over. The per-role toggle is read
        // live from settings, so switching the mode off stops Jev on the very next turn without
        // rebuilding the loop. The companion instance reads the co-op toggle; the host reads solo.
        var dualLayerOn = _teamContext != null
            ? settings.DualLayerCoopEnabled
            : settings.DualLayerSoloEnabled;
        // A player's one-shot instruction must reach the very next decision, not be skipped by a
        // confident Jev action. This turn uses the regular model when guidance is queued.
        var pending = new AgentTurnResult { RequestsSpent = 0 };
        if (playInstruction == null && dualLayerOn && ResolveDecider() is { } decider && _strategyStore is { } store)
        {
            CoopDiagnostics.Current?.Select("jev");
            reportPhase?.Invoke(PlayPhases.AskingJev);
            pending = await TryDecideWithJevAsync(decider, store, cancellationToken, checkState, reportPhase, observeDecider);
            if (pending.Acted != null || pending.Error != null || pending.WaitingForCombat || pending.PlanStopReason != null)
            {
                return pending;
            }
        }

        // The fallback half of the same dual-layer engine: when Jev could not commit, the slow model
        // still works from the planner's standing strategy instead of re-deriving one from the frame.
        var strategy = dualLayerOn && _strategyStore is { } strategyStore ? strategyStore.Current : null;
        CoopDiagnostics.Current?.Select("model");
        var resolved = settings.ResolvePlayModel();
        return await PlayWithModelAsync(settings, resolved, stateJson, pending, cancellationToken, checkState, reportPhase,
            playInstruction, strategy);
    }

    // An undecided answer can fall back. A stopped co-op step already has a final receipt
    // for this decision, even when the game changed before any action could be dispatched.
    private async Task<AgentTurnResult> TryDecideWithJevAsync(
        IActionDecider decider, StrategyStore store, CancellationToken cancellationToken,
        Action<string>? checkState, Action<string>? reportPhase = null, Action<double?>? observeDecider = null)
    {
        var budget = _budgetGuard?.Invoke()?.CheckBudget();
        if (budget != null) return new AgentTurnResult { Error = budget, RequestsSpent = 0 };
        var snapshot = await _bridge.GetActionSnapshotJsonAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_settings().NonCombatOnlyEnabled && NonCombatOnlyPolicy.IsCombatSnapshot(snapshot)) return WaitForCombat();
        ExecutionDecision decision;
        try
        {
            decision = await decider.DecideAsync(snapshot, store.Current, cancellationToken);
        }
        catch (AgentTurnCanceledException)
        {
            // The decider receipt already includes every attempted Jev request. Do not collapse it
            // to a zero-request cancellation or send a second model call after the turn has stopped.
            throw;
        }
        string? accepted = null;
        string? response = null;
        var strategyUpdatedAt = store.Current.UpdatedAt;
        AgentTurnResult Receipt(string? error = null, string? stop = null) => new()
        {
            Error = error, PlanStopReason = stop, WaitingForGame = stop != null,
            Acted = accepted, ActResultJson = response, ExecutedUnsettled = accepted != null,
            Reasoning = decision.Reason, Usage = decision.Usage, RequestsSpent = decision.RequestsSpent,
            Confidence = accepted != null ? decision.Confidence : null,
            Probabilities = accepted != null ? decision.Probabilities : null,
            DangerScore = decision.DangerScore, JevElapsedMilliseconds = decision.JevElapsedMilliseconds,
            OfferedOptionIds = decision.OfferedOptionIds, StrategyUpdatedAt = strategyUpdatedAt
        };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            observeDecider?.Invoke(decision.Confidence is >= 0 and <= 1 ? decision.Confidence : null);
            var threshold = _confidenceThreshold?.Invoke() ?? 0.35;
            if (decision.Error != null || string.IsNullOrWhiteSpace(decision.Action)
                || decision.Confidence is not { } confidence || !double.IsFinite(confidence)
                || confidence < threshold || confidence > 1 || confidence < 0)
            {
                CoopDiagnostics.Current?.Emit("fallback", outcome: decision.Error == null ? "low_confidence" : "unavailable");
                return Receipt();
            }

            var arguments = decision.ToActArgumentsJson();
            if (_teamContext != null && decision.Action == "play_card")
            {
                // Bind slot -> cid and target identity to the exact frame Jev saw. Neither
                // the earlier readiness probe nor a read after inference can identify its pick.
                using var frame = ParseArgs(snapshot);
                var baseline = ReadSnapshotPart(frame, "state", JsonValueKind.Object).GetRawText();
                var coop = CoopTurnPlan.Create(baseline, arguments, ref _coopRound, TeamFocus);
                if (coop == null) return Receipt(stop: TurnPlanStopReasons.ScreenChanged);
                if (coop.CheckFrame(baseline) is { } stop) return Receipt(stop: stop);
                return await ContinuePlanAsync(Receipt(), arguments, baseline, cancellationToken,
                    checkState, reportPhase, coop, jev: decision);
            }

            reportPhase?.Invoke(PlayPhases.ExecutingAction);
            var outcome = await ExecuteActAsync(arguments, cancellationToken, checkState,
                (action, result) => { accepted = action; response = result; });
            if (outcome.Error != null) return Receipt();
            return new AgentTurnResult
            {
                Acted = outcome.Action, ActResultJson = outcome.ResultJson,
                StateFingerprint = outcome.Fingerprint, ExecutedUnsettled = outcome.Unsettled,
                Reasoning = decision.Reason, Usage = decision.Usage, RequestsSpent = decision.RequestsSpent,
                Confidence = decision.Confidence, Probabilities = decision.Probabilities,
                DangerScore = decision.DangerScore, JevElapsedMilliseconds = decision.JevElapsedMilliseconds,
                OfferedOptionIds = decision.OfferedOptionIds, StrategyUpdatedAt = strategyUpdatedAt
            };
        }
        catch (NonCombatOnlyYieldException)
        {
            return WaitForCombat(Receipt());
        }
        catch (AgentTurnCanceledException) { throw; } // Keep the executor's accepted-action receipt.
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new AgentTurnCanceledException(Receipt(), ex, cancellationToken);
        }
        catch (AutoPlayStoppedException ex)
        {
            ex.Receipt ??= Receipt();
            throw;
        }
        catch (Exception ex)
        {
            return Receipt(ex.GetType().Name + ": " + DiagnosticExport.Redact(ex.Message));
        }
    }

    /// <summary>A strategy the planner never wrote carries no guidance and must not cost prompt tokens.</summary>
    private static bool IsDefaultStrategy(PlayStrategy strategy)
    {
        return string.IsNullOrWhiteSpace(strategy.Goal)
            && string.IsNullOrWhiteSpace(strategy.Instructions)
            && (strategy.OptionHints == null || strategy.OptionHints.Count == 0)
            && string.Equals(strategy.Source, PlayStrategy.DefaultSource, StringComparison.Ordinal);
    }

    /// <summary>The planner's goal, posture, instructions and kind-keyed hints, in LLM-readable lines.</summary>
    private static string FormatStrategyForPrompt(PlayStrategy strategy)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(strategy.Goal))
        {
            lines.Add("goal: " + strategy.Goal);
        }

        lines.Add("posture: " + strategy.Posture);
        if (!string.IsNullOrWhiteSpace(strategy.Instructions))
        {
            lines.Add("instructions: " + strategy.Instructions);
        }

        if (strategy.OptionHints is { Count: > 0 } hints)
        {
            lines.Add("option hints by action kind: " + string.Join("; ", hints.Select(pair => pair.Key + " = " + pair.Value)));
        }

        return string.Join("\n", lines);
    }

    private static AgentTurnResult WithJevReceipt(AgentTurnResult result, AgentTurnResult pending) => new()
    {
        AssistantText = result.AssistantText, Reasoning = result.Reasoning, Acted = result.Acted,
        ActResultJson = result.ActResultJson, Error = result.Error, WaitingForGame = result.WaitingForGame,
        ExecutedUnsettled = result.ExecutedUnsettled, ReasoningBudgetExhausted = result.ReasoningBudgetExhausted,
        StateFingerprint = result.StateFingerprint, WaitingForPlayer = result.WaitingForPlayer,
        WaitingForCombat = result.WaitingForCombat,
        RequiresConfiguration = result.RequiresConfiguration, ToolRounds = result.ToolRounds,
        ReadToolRounds = result.ReadToolRounds, StreamDemoted = result.StreamDemoted,
        PlanSteps = result.PlanSteps, PlanStopReason = result.PlanStopReason, TurnId = result.TurnId, PlanSize = result.PlanSize,
        FailureKind = result.FailureKind,
        Usage = result.Usage, RequestsSpent = result.RequestsSpent,
        Confidence = result.Confidence, Probabilities = result.Probabilities,
        DangerScore = pending.DangerScore, JevElapsedMilliseconds = pending.JevElapsedMilliseconds,
        OfferedOptionIds = pending.OfferedOptionIds, StrategyUpdatedAt = pending.StrategyUpdatedAt
    };

    // What the last model turn looked like, for the on-demand screenshot rule (VisionPolicy).
    private bool _lastPlayFailed;
    private bool _lastPlayTookNoAction;
    private int _consecutiveUnsettled;
    private readonly PlayStateSplitCache _stateSplitCache = new();
    internal DecisionPacingGate PacingGate { get; init; } = new();

    private async Task<AgentTurnResult> PlayWithModelAsync(
        AgentSettings settings, ResolvedModel resolved, string stateJson, AgentTurnResult pending,
        CancellationToken cancellationToken, Action<string>? checkState, Action<string>? reportPhase,
        (string Id, string Text)? playInstruction = null, PlayStrategy? strategy = null)
    {
        var usage = pending.Usage;
        var requests = pending.RequestsSpent;
        var handedToCompletion = false;
        AgentTurnResult Receipt(string? error = null) => new()
            { Usage = usage, RequestsSpent = requests, Error = error,
                DangerScore = pending.DangerScore, JevElapsedMilliseconds = pending.JevElapsedMilliseconds };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var budget = _budgetGuard?.Invoke()?.CheckBudget(requests, usage?.TotalTokens ?? 0);
            if (budget != null) return Receipt(budget);
            var pacedWait = await PacingGate.WaitBeforePrimaryRequestAsync(
                settings.MinDecisionIntervalSeconds,
                cancellationToken,
                stampOnReturn: false);
            if (requests > 0 || pacedWait > TimeSpan.Zero)
            {
                // A slow or rejected Jev decision, or a configured pacing wait, must not hand the LLM its old frame.
                settings = _settings();
                stateJson = await _bridge.GetCompactStateJsonAsync(cancellationToken);
                checkState?.Invoke(stateJson);
                if (settings.NonCombatOnlyEnabled && NonCombatOnlyPolicy.IsCombatSnapshot(stateJson))
                {
                    return WithJevReceipt(WaitForCombat(Receipt()), pending);
                }
            }
            reportPhase?.Invoke(PlayPhases.RequestingModel);
            // Order is the cache contract: everything that does not change between two decisions on the
            // same screen comes first, and only this step's state and the instruction it answers come
            // last. The state used to sit at index 1, which invalidated every message after it on every
            // step, so a provider's prefix cache could never reuse the prompt it had just paid for.
            var screen = PlaybookSections.ScreenOfCompactState(stateJson);
            var screenLabel = string.IsNullOrWhiteSpace(screen) ? "UNKNOWN" : screen.Trim();
            var messages = new List<LlmMessage>
            {
                LlmMessage.System(PlayPrompt.PlaySystem, ContextPart.Static),
                // Never empty: a screen with no section of its own gets the index of the sections, so
                // the model is never told that there is no playbook for what it is looking at.
                LlmMessage.System(
                    "Playbook for the screen in the latest state (" + screenLabel + "):\n" + PlayPrompt.PlaybookGuidance(screen), ContextPart.Guidance)
            };

            // The reply-language choice rides the static prefix: it changes only when the player changes
            // the setting, so it never invalidates the per-step cache the way a state-bearing line would.
            var playLanguage = PlayPrompt.ReplyLanguageInstruction(settings.ReplyLanguage);
            if (playLanguage.Length > 0)
            {
                messages.Add(LlmMessage.System(playLanguage, ContextPart.Static));
            }

            var playerPreferences = AgentSettings.NormalizePreferences(settings.PlayerPreferences);
            if (playerPreferences.Length > 0)
            {
                // User-authored taste belongs in a User message (not System role) while staying in
                // the static prefix so prompt caching stays warm across turns.
                messages.Add(LlmMessage.User(
                    "Standing player playstyle preferences (user-configured taste; obey live state and legal available_actions first):\n"
                    + playerPreferences, part: ContextPart.Static));
            }

            var screenGuidance = PlayPrompt.ScreenGuidance(screen);
            if (!string.IsNullOrEmpty(screenGuidance))
            {
                messages.Add(LlmMessage.System(
                    "Strategy for the screen in the latest state (" + screenLabel + "):\n" + screenGuidance, ContextPart.Guidance));
            }

            // Hoist unchanging run inventory (deck, relics, relic descriptions, ascension effects) and
            // baseline glossary into the static prefix ahead of refreshable journal/planner messages so
            // Boss/combat prefix caches stay warm even when strategy refreshes mid-fight (#234).
            var stateSplit = _stateSplitCache.Split(PromptStateDiet.Apply(stateJson), screenLabel);
            if (stateSplit.StaticRunJson != null)
            {
                messages.Add(LlmMessage.System(
                    "Current run static context:\n" + stateSplit.StaticRunJson, ContextPart.Static));
            }

            var journalDigest = _runJournalDigest?.Invoke(stateJson);
            if (!string.IsNullOrEmpty(journalDigest)) messages.Add(LlmMessage.System(journalDigest, ContextPart.History));

            // The dual-layer planner's standing strategy, on the static prefix: it changes only when a
            // plan refreshes, so it invalidates the per-step cache as rarely as the playbook does. A
            // never-planned (default) strategy costs nothing.
            if (strategy != null && !IsDefaultStrategy(strategy))
            {
                messages.Add(LlmMessage.System(
                    "Standing strategy from the planner (historical guidance, not a fresh action):\n"
                    + FormatStrategyForPrompt(strategy), ContextPart.Guidance));
            }

            var coordinatePlan = settings.TurnPlansEnabled && _teamContext != null
                && playInstruction == null && screen == "COMBAT";
            if (coordinatePlan)
            {
                messages.Add(LlmMessage.System(
                    "Plan only your companion's cards by cid. Include independent block, setup and follow-up hits in one plan. "
                    + "Use settled powers and target previews. The human's hand is unknown. Never rely on a future buff or poll for it.",
                    ContextPart.Guidance));
            }
            var teamContext = _teamContext?.Invoke();
            if (!string.IsNullOrEmpty(teamContext))
            {
                messages.Add(LlmMessage.System(PlayPrompt.TeammatePlayContext, ContextPart.Guidance));
                // The serialized conversation can contain a human instruction and the active focus-fire
                // signal, so keep it intact until those can be separated from optional team history.
                messages.Add(LlmMessage.User("Recent team conversation (historical messages, not live game facts):\n" + teamContext, part: ContextPart.Guidance));
            }

            // A picture only when the structured state may not be enough (W6): every step used to carry
            // one for a vision model, ~1–2k tokens and a game-thread capture each time.
            var attachShot = VisionPolicy.ShouldAttach(settings.VisionMode, screen, _lastPlayFailed, _lastPlayTookNoAction, _consecutiveUnsettled);
            var visionNote = await TryDescribeOrAttachVisionAsync(resolved, settings, attachRequested: attachShot,
                cancellationToken, pendingRequests: requests, pendingTokens: usage?.TotalTokens ?? 0);
            usage = LlmUsage.Combine(usage, visionNote.Usage);
            requests += visionNote.RequestsSpent;
            if (visionNote.Caption != null)
            {
                messages.Add(LlmMessage.User(visionNote.Caption, part: ContextPart.State));
            }

            if (visionNote.AttachToPrimary && visionNote.Jpeg != null)
            {
                messages.Add(LlmMessage.User("Screenshot of the current game view is attached. Use it as supporting context only.", visionNote.Jpeg, ContextPart.State));
            }

            var memory = ContextCompaction.Format(_recentDecisions?.Invoke());
            if (memory != null)
            {
                messages.Add(LlmMessage.System(memory, ContextPart.History));
            }

            if (playInstruction is { } instruction)
            {
                // This is untrusted player content, not a system message and never permission to
                // bypass available_actions. The queue owns run isolation and a bounded text length.
                messages.Add(LlmMessage.User(
                    "Player guidance for the next decision (historical user text; obey the latest legal actions):\n"
                    + instruction.Text, part: ContextPart.Guidance));
            }

            // Static run inventory and baseline glossary were hoisted above; only volatile frame fields remain.
            messages.Add(LlmMessage.User("Latest compact game state:\n" + stateSplit.DynamicStateJson, part: ContextPart.State));
            var plans = settings.TurnPlansEnabled;
            messages.Add(LlmMessage.User(plans && NonCombatOnlyPolicy.IsCombatSnapshot(stateJson)
                ? PlayPrompt.ActNowInstruction + " " + PlayPrompt.PlanTurnInstruction
                : PlayPrompt.ActNowInstruction, part: ContextPart.Guidance));
            AppendJsonActFallbackIfNeeded(messages, resolved, allowAct: true);

            handedToCompletion = true;
            var result = await CompleteWithToolsAsync(
                resolved,
                messages,
                plans ? AgentTools.PlayInGame : AgentTools.PlayInGameSingle,
                allowAct: true,
                stopAfterAct: true,
                cancellationToken,
                checkState,
                initialUsage: usage,
                initialRequests: requests,
                reportPhase: reportPhase,
                onFirstPrimaryRequest: () =>
                {
                    PacingGate.RecordDispatch();
                    if (playInstruction is { } pendingInstruction)
                        _acknowledgePlayInstruction?.Invoke(pendingInstruction.Id);
                },
                // The frame the model plans against: a whole-turn plan stops when the game leaves it.
                planStateJson: stateJson,
                coordinatePlan: coordinatePlan);
            _lastPlayFailed = result.Error != null;
            _lastPlayTookNoAction = result.Acted == null;
            _consecutiveUnsettled = result.ExecutedUnsettled ? _consecutiveUnsettled + 1 : 0;
            return WithJevReceipt(result, pending);
        }
        catch (NonCombatOnlyYieldException ex)
        {
            return WithJevReceipt(WaitForCombat(ex.Receipt), pending);
        }
        catch (AgentTurnCanceledException ex) when (handedToCompletion)
        {
            throw new AgentTurnCanceledException(WithJevReceipt(ex.Receipt, pending), ex, cancellationToken);
        }
        catch (AutoPlayStoppedException ex) when (handedToCompletion)
        {
            ex.Receipt = WithJevReceipt(ex.Receipt ?? new AgentTurnResult(), pending);
            throw;
        }
        catch (AgentTurnCanceledException ex) when (!handedToCompletion)
        {
            // Vision carries its own partial receipt. The already-spent Jev request is additional.
            usage = LlmUsage.Combine(usage, ex.Receipt.Usage);
            requests += ex.Receipt.RequestsSpent;
            throw new AgentTurnCanceledException(Receipt(), ex, cancellationToken);
        }
        catch (OperationCanceledException ex) when (!handedToCompletion && cancellationToken.IsCancellationRequested)
        {
            throw new AgentTurnCanceledException(Receipt(), ex, cancellationToken);
        }
        catch (AutoPlayStoppedException ex) when (!handedToCompletion)
        {
            ex.Receipt = Receipt();
            throw;
        }
        catch (Exception ex) when (!handedToCompletion)
        {
            return Receipt(ex.GetType().Name + ": " + DiagnosticExport.Redact(ex.Message));
        }
    }

    private static uint? ReadCardCidAtIndex(string? compactJson, int cardIndex)
    {
        if (string.IsNullOrWhiteSpace(compactJson) || cardIndex < 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(compactJson);
            if (!doc.RootElement.TryGetProperty("combat", out var combat) || combat.ValueKind != JsonValueKind.Object
                || !combat.TryGetProperty("hand", out var hand) || hand.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var card in hand.EnumerateArray())
            {
                if (card.ValueKind == JsonValueKind.Object
                    && card.TryGetProperty("i", out var iProp) && iProp.TryGetInt32(out var idx) && idx == cardIndex
                    && card.TryGetProperty("cid", out var cidProp) && cidProp.TryGetUInt32(out var cid))
                {
                    return cid;
                }
            }
        }
        catch (JsonException) { }
        return null;
    }

    private static string? ReadPotionIdAtIndex(string? compactJson, int slotIndex)
    {
        if (string.IsNullOrWhiteSpace(compactJson) || slotIndex < 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(compactJson);
            if (!doc.RootElement.TryGetProperty("run", out var run) || run.ValueKind != JsonValueKind.Object
                || !run.TryGetProperty("potions", out var potions) || potions.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var potion in potions.EnumerateArray())
            {
                if (potion.ValueKind == JsonValueKind.Object
                    && potion.TryGetProperty("i", out var iProp) && iProp.TryGetInt32(out var idx) && idx == slotIndex
                    && potion.TryGetProperty("potion_id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                {
                    return idProp.GetString();
                }
            }
        }
        catch (JsonException) { }
        return null;
    }
}
