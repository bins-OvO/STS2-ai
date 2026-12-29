using System.Diagnostics;
using System.Text.Json;
using STS2AIAgent.Server;
using STS2AIAgent.Multiplayer;

namespace STS2AIAgent.Agent;

/// <summary>
/// One companion plan. Only the executor consumes steps. Fresh public observations can release a
/// hold, never enqueue an action. No peer hand, draw order, chat prediction or damage multiplier.
/// </summary>
internal sealed class CoopTurnPlan(string baseline, CoopTurnPlan.Round round, TurnPlan plan, Func<string, TeamIntent?>? teamFocus = null)
{
    // An agent can ask for another plan before the round changes. Never renew a speculative
    // wait or replay an unconfirmed cid in that case. The agent owns this memory, never a server.
    internal sealed record RoundKey(string? Run, string? Act, int? Floor, int Turn);
    internal sealed class Round(RoundKey key)
    {
        public RoundKey Key => key;
        public HashSet<uint> Unconfirmed { get; } = new();
        public bool WaitUsed { get; set; }
    }

    internal TurnPlan Plan => plan;
    internal string? DispatchStop { get; private set; }

    // One opportunity per round, including failed predictions. The normal settle gate still applies
    // if a real game action starts during this interval.
    internal const int MaxPolls = 4;
    internal const int PollMs = 100;
    private long? _firstPoll;
    private int _polls;
    private readonly HashSet<uint> _sent = new();

    private static RoundKey? Scope(JsonElement root)
    {
        var run = Field(root, "run");
        return Number(root, "turn") is { } turn
            ? new RoundKey(Text(root, "run_id"), Text(run, "act_id"), Number(run, "floor"), turn)
            : null;
    }

    public static CoopTurnPlan? Create(string baseline, string argumentsJson, ref Round? current, Func<string, TeamIntent?>? teamFocus = null)
    {
        using var doc = JsonDocument.Parse(baseline);
        var root = doc.RootElement;
        var combat = Field(root, "combat");
        if (Text(root, "screen") != "COMBAT" || Scope(root) is not { } scope
            || !Items(combat, "players").Any(p => Flag(p, "is_local") == false))
            return null;

        var plan = TurnPlanPolicy.Parse(argumentsJson);
        if (plan.First is not { Action: "play_card" or "end_turn" or "use_potion" or "discard_potion" } first)
            return null;

        // An index is fresh only in the model's frame. Pin it before waiting or rearranging.
        if (first.Action == "play_card" && first.CardCid == null)
        {
            var index = first.CardIndex ?? ActIndexValidator.ResolveUniqueIndex(first.Action, baseline);
            var card = Items(combat, "hand").FirstOrDefault(c => index != null && Number(c, "i") == index);
            if (Cid(card) is { } id)
                plan = plan with { First = first with { CardCid = id } };
        }
        if (current?.Key != scope) current = new Round(scope);
        return new CoopTurnPlan(baseline, current, plan, teamFocus);
    }

    public string? CheckFrame(string json)
    {
        if (TurnPlanPolicy.Diverged(baseline, json) is { } reason) return reason;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var combat = Field(root, "combat");
        var gate = Field(combat, "action_readiness");
        if (Scope(root) != round.Key || Flag(gate, "local_ready_to_end_turn") == true)
            return TurnPlanStopReasons.TurnChanged;
        if (Flag(gate, "can_use_combat_actions") != true || Flag(gate, "actions_settled") != true)
            return TurnPlanStopReasons.Unsettled;
        return null;
    }

    // Also runs inside the action lease. A legal hand slot alone says nothing about its target.
    public Action<string> Guard(PlanStep step) => latest =>
    {
        var stop = CheckFrame(latest);
        if (stop == null)
        {
            var resolved = TurnPlanPolicy.Resolve(step, latest, requireCid: true);
            stop = resolved.StopReason;
            if (stop == null && (resolved.TargetIndex != step.TargetIndex || !SameTarget(step, resolved, latest)))
                stop = TurnPlanStopReasons.TargetGone;
            if (stop == null && _redirect is { } expected && step.Action == "play_card")
            {
                // Recompute only the evidence. Never choose a different action inside the lease.
                using var doc = JsonDocument.Parse(latest);
                var combat = Field(doc.RootElement, "combat");
                var card = Items(combat, "hand").FirstOrDefault(c => Cid(c) == step.CardCid);
                if (expected.To != step.TargetIndex || expected != ChooseRedirect(combat, card, expected.From,
                    teamFocus?.Invoke(latest), out _, out _))
                    stop = TurnPlanStopReasons.TacticalChanged;
            }
        }
        if (stop == null) return;
        DispatchStop = stop;
        throw new ApiException(409, "invalid_target", $"Companion plan stopped ({stop}).");
    };

    internal static bool Confirmed(string? action, string? result)
    {
        if (string.IsNullOrWhiteSpace(result)) return false;
        try
        {
            using var doc = JsonDocument.Parse(result);
            var receipt = doc.RootElement;
            return Text(receipt, "status") == "completed" && Flag(receipt, "stable") == true
                && Text(receipt, "action") == action;
        }
        catch (JsonException) { return false; }
    }

    // Mark at acceptance, before any awaited observation that may fail or be cancelled.
    public void Accepted(PlanStep step)
    {
        if (step.Action == "play_card" && step.CardCid is { } cid) round.Unconfirmed.Add(cid);
    }

    public void Settled(PlanStep step)
    {
        if (step.Action == "play_card" && step.CardCid is { } cid)
        {
            round.Unconfirmed.Remove(cid);
            _sent.Add(cid);
        }
    }

    // The immutable planning frame is our binding table, including for a deliberately promoted
    // lethal/Vulnerable target. Never bind an omitted index to a newly unique survivor.
    private bool SameTarget(PlanStep step, StepResolution resolved, string latest)
    {
        if (step.Action is not ("play_card" or "use_potion")) return true;
        if (resolved.TargetIndex is not { } target) return step.TargetIndex == null;
        if (target < 0) return false;
        if (step.TargetIndex == null && TurnPlanPolicy.Resolve(step, baseline, requireCid: true).TargetIndex != target)
            return false;
        using var before = JsonDocument.Parse(baseline);
        using var after = JsonDocument.Parse(latest);
        var expected = Identity(before.RootElement);
        return expected != null && expected == Identity(after.RootElement);

        string? Identity(JsonElement root)
        {
            var combat = Field(root, "combat");
            var item = step.Action == "play_card"
                ? Items(combat, "hand").FirstOrDefault(c => Cid(c) == step.CardCid)
                : Items(Field(root, "run"), "potions").FirstOrDefault(p => Number(p, "i") == step.OptionIndex);
            if (!Items(item, "targets").Any(t => t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var i) && i == target))
                return null;
            var kind = (Text(item, "target") ?? Text(item, "target_index_space") ?? Text(item, "target_type"))?.ToLowerInvariant();
            if (kind is "player" or "players" or "ally" or "anyally" or "anyplayer")
            {
                // ResolvePlayerTarget addresses the ordered array, not the run's slot number.
                var players = Items(combat, "players").ToArray();
                if (target >= players.Length || Flag(players[target], "is_alive") != true) return null;
                var id = Text(players[target], "player_id");
                return !string.IsNullOrWhiteSpace(id) && players.Count(p => Text(p, "player_id") == id) == 1
                    ? "player:" + id : null;
            }
            if (kind is not ("enemy" or "enemies" or "anyenemy")) return null;
            return LiveEnemyId(combat, target) is { } instance ? "enemy:" + instance : null;
        }
    }

    internal static long? LiveEnemyId(string state, int target)
    {
        try
        {
            using var doc = JsonDocument.Parse(state);
            return LiveEnemyId(Field(doc.RootElement, "combat"), target);
        }
        catch (JsonException) { return null; }
    }

    private static long? LiveEnemyId(JsonElement combat, int target)
    {
        var enemies = Items(combat, "enemies").ToArray();
        if (target < 0 || target >= enemies.Length) return null;
        var enemy = enemies[target];
        if (Number(enemy, "i") != target || Flag(enemy, "alive") != true || Flag(enemy, "hittable") != true)
            return null;
        static long? Instance(JsonElement e) => Field(e, "instance_id") is { ValueKind: JsonValueKind.Number } key
            && key.TryGetInt64(out var id) && id > 0 ? id : null;
        return Instance(enemy) is { } instance && enemies.Count(e => Instance(e) == instance) == 1
            ? instance : null;
    }

    public string? Blocked(PlanStep step, StepResolution resolved, string latest)
    {
        if (!resolved.Ok) return resolved.StopReason;
        if (!SameTarget(step, resolved, latest)) return TurnPlanStopReasons.TargetGone;
        if (step.Action != "play_card" || step.CardCid is not { } cid) return null;
        if (round.Unconfirmed.Contains(cid))
        {
            CoopDiagnostics.Current?.Emit("dedup", action: step.Action, cid: cid, target: resolved.TargetIndex,
                outcome: "outcome_unknown");
            return TurnPlanStopReasons.OutcomeUnknown;
        }
        return _sent.Contains(cid) ? TurnPlanStopReasons.CardGone : null;
    }

    /// <summary>
    /// Only a known basic Strike is movable. Never cross a draw, choice, potion, unknown effect or
    /// end-turn boundary, and never promote a card the model did not already budget for this turn.
    /// Updates the head of the queue, or returns true to read another settled frame before deciding.
    /// </summary>
    public bool PrepareOrWait(List<PlanStep> remaining, string json, StepResolution resolved, int maxPolls = MaxPolls)
    {
        _redirect = null;
        var step = remaining[0];
        if (step.Action != "play_card" || resolved.TargetIndex is not { } target) return false;
        using var doc = JsonDocument.Parse(json);
        var combat = Field(doc.RootElement, "combat");
        var player = Field(combat, "player");
        var hand = Items(combat, "hand").ToArray();
        var card = hand.FirstOrDefault(c => Cid(c) == step.CardCid);
        var signal = teamFocus?.Invoke(json);
        if (signal?.type is TeamIntent.FocusFire or TeamIntent.TargetAnnounce)
            CoopDiagnostics.Current?.Emit("assignment", target: signal.enemy_index, outcome: signal.type);
        var choice = ChooseRedirect(combat, card, target, signal, out var eligible, out var committed);
        if (!eligible) return false;
        if (choice is { Kind: RedirectKind.Lethal })
        {
            _redirect = choice;
            remaining[0] = step with { TargetIndex = choice.To, Reason = "Finish a live target with one Strike." };
            return false;
        }

        var threat = Field(combat, "threat");
        var active = Items(combat, "players").Any(p => Flag(p, "is_local") == false
            && Flag(p, "is_connected") == true && Flag(p, "is_alive") == true
            && Flag(p, "ready_to_end_turn") == false && Number(p, "energy") > 0);
        var canWait = active && (!round.WaitUsed || _firstPoll != null) && !committed && !HasPower(player, "STRENGTH_POWER") && !Vulnerable(combat, target)
            && Flag(threat, "lethal") != true && Flag(combat, "end_turn_will_kill_player") != true;

        if (PromoteSetup(remaining, hand, player, target, canWait)) return false;
        if (committed) return false;
        if (choice != null)
        {
            _redirect = choice;
            remaining[0] = step with { TargetIndex = choice.To, Reason = "Focus the Vulnerable target for more damage." };
            return false;
        }
        if (!canWait || _polls >= maxPolls) return false;
        round.WaitUsed = true;
        _firstPoll ??= Stopwatch.GetTimestamp();
        if (Stopwatch.GetElapsedTime(_firstPoll.Value).TotalMilliseconds >= maxPolls * PollMs) return false;
        _polls++;
        return true;
    }

    private enum RedirectKind { Lethal, Vulnerable }
    private sealed record Redirect(int From, long FromId, int To, long ToId, RedirectKind Kind);
    private Redirect? _redirect;
    internal string Adjustment => _redirect?.Kind switch
    {
        RedirectKind.Lethal => "lethal", RedirectKind.Vulnerable => "vulnerable", _ => "setup"
    };

    private static bool Vulnerable(JsonElement combat, int index) =>
        HasPower(Items(combat, "enemies").FirstOrDefault(e => Number(e, "i") == index), "VULNERABLE_POWER");

    // Both planning and dispatch use the same settled previews and live human assignment.
    private static Redirect? ChooseRedirect(JsonElement combat, JsonElement card, int target, TeamIntent? signal,
        out bool eligible, out bool committed)
    {
        eligible = committed = false;
        if (!BasicStrike(card) || Items(card, "mods").Any() || LiveEnemyId(combat, target) is not { } fromId)
            return null;
        var cells = Items(card, "vs").Where(cell => Flag(cell, "kills") != null
            && Number(cell, "after_block") >= 0 && Number(cell, "enemy") is { } i
            && Items(card, "targets").Any(t => t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var n) && n == i))
            .ToArray();
        var original = cells.FirstOrDefault(cell => Number(cell, "enemy") == target);
        if (Flag(original, "kills") != false) return null;
        eligible = true;
        var threat = Field(combat, "threat");
        committed = Items(threat, "kill_options").Any(option =>
            Number(option, "enemy") == target && Flag(option, "killable") == true
            && Items(option, "cids").Any(id => id.ValueKind == JsonValueKind.Number && id.TryGetUInt32(out var n) && n == Cid(card)));
        if (committed) return null;
        bool Allowed(int i) => signal?.type switch
        {
            TeamIntent.TargetAnnounce => signal.enemy_index == i,
            TeamIntent.FocusFire => signal.enemy_index != i,
            _ => true
        };
        var alternatives = cells.Where(cell => Number(cell, "enemy") is { } i && i != target && Allowed(i)).ToArray();
        var kill = alternatives.Where(cell => Flag(cell, "kills") == true && Number(cell, "after_block") > 0)
            .OrderByDescending(cell => Number(Items(threat, "per_enemy")
                .FirstOrDefault(e => Number(e, "i") == Number(cell, "enemy")), "incoming") ?? 0)
            .FirstOrDefault();
        if (Number(kill, "enemy") is { } lethal && LiveEnemyId(combat, lethal) is { } killId)
            return new Redirect(target, fromId, lethal, killId, RedirectKind.Lethal);
        var focus = alternatives.Where(cell => Number(cell, "enemy") is { } i && Vulnerable(combat, i)
                && Number(cell, "after_block") > Number(original, "after_block"))
            .OrderByDescending(cell => Number(cell, "after_block")).FirstOrDefault();
        return Number(focus, "enemy") is { } better && LiveEnemyId(combat, better) is { } focusId
            ? new Redirect(target, fromId, better, focusId, RedirectKind.Vulnerable) : null;
    }

    private static bool PromoteSetup(List<PlanStep> remaining, JsonElement[] hand, JsonElement player, int target, bool canWait)
    {
        var energy = Number(player, "energy");
        for (var i = 0; i < remaining.Count; i++)
        {
            var next = remaining[i];
            if (next.Action != "play_card" || next.CardCid == null) break;
            var card = hand.FirstOrDefault(c => Cid(c) == next.CardCid);
            if (Flag(card, "playable") != true || Number(card, "star_cost") != 0
                || Number(card, "energy_cost") is not (>= 0 and var cost) || Items(card, "mods").Any()) break;
            energy -= cost;
            if (energy is not >= 0) break;
            if (BasicStrike(card)) continue;
            var id = Text(card, "card_id");
            if (id == "INFLAME" || (id == "BASH" && next.TargetIndex == target)
                || (canWait && id is "DEFEND_IRONCLAD" or "DEFEND_SILENT" or "DEFEND_DEFECT" or "DEFEND_REGENT" or "DEFEND_NECROBINDER"))
            {
                remaining.RemoveAt(i);
                remaining.Insert(0, next);
                return true;
            }
            break;
        }
        return false;
    }

    private static bool BasicStrike(JsonElement card) => Text(card, "card_id") is
        "STRIKE_IRONCLAD" or "STRIKE_SILENT" or "STRIKE_DEFECT" or "STRIKE_REGENT" or "STRIKE_NECROBINDER" or "STRIKE_FOOL";

    // FormatPowerLine begins with a stable id and stack count, followed by optional localized text.
    private static bool HasPower(JsonElement owner, string id) => Items(owner, "powers").Any(power =>
    {
        if (power.ValueKind != JsonValueKind.String) return false;
        var fields = power.GetString()!.Split([' ', ':'], 3);
        return fields.Length >= 2 && fields[0] == id && int.TryParse(fields[1], out var amount) && amount > 0;
    });

    private static uint? Cid(JsonElement card) =>
        Field(card, "cid") is { ValueKind: JsonValueKind.Number } id && id.TryGetUInt32(out var cid) ? cid : null;
    private static JsonElement Field(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;
    private static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
        Field(parent, name) is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray() : [];
    private static string? Text(JsonElement parent, string name) =>
        Field(parent, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static int? Number(JsonElement parent, string name) =>
        Field(parent, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) ? n : null;
    private static bool? Flag(JsonElement parent, string name) => Field(parent, name).ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False => false, _ => null
    };
}
