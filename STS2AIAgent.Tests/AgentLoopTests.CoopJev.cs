using System.Diagnostics;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Llm;
using STS2AIAgent.Multiplayer;

namespace STS2AIAgent.Tests;

internal static partial class AgentLoopTests
{
    // Jev answers in indices. Let the human change the board between the exact frame
    // handed to the decider and the fresh frame the executor reads.
    private sealed class CoopJevClient(Action? onDecision = null) : IJevClient
    {
        public int Calls { get; private set; }
        public double Confidence { get; init; } = 0.99;
        public string Choice { get; init; } = "play_card:0->0";
        public Task<string> PingAsync(CancellationToken token) => throw new NotSupportedException();

        public Task<JevResponse> SystemOneAsync(JevRequest request, CancellationToken token)
        {
            Calls++;
            onDecision?.Invoke();
            return Task.FromResult(new JevResponse
            {
                Usage = new JevUsage { InputTokens = 6, OutputTokens = 1 },
                Answers = new()
                {
                    ["action"] = new JevAnswer { Type = "choice", Choice = Choice, Confidence = Confidence,
                        Probabilities = new() { [Choice] = Confidence } },
                    ["danger"] = new JevAnswer { Type = "score", Score = 2 }
                }
            });
        }
    }

    private static AgentLoop FastLoop(FakeBridge bridge, CoopJevClient jev, ScriptedClientFactory llm,
        bool plans = true, Func<string, TeamIntent?>? focus = null, CoopDiagnostics? diagnostics = null)
    {
        var settings = AgentSettings.CreateDefault();
        settings.DualLayerCoopEnabled = true;
        settings.AutopilotEnabled = false;
        settings.TurnPlansEnabled = plans;
        settings.SpectatorHighlightMs = 0;
        return new AgentLoop(bridge, llm, () => settings, teamContext: () => null, decider: new JevExecutionDecider(jev, "offline"),
            strategyStore: new StrategyStore()) { TeamFocus = focus, Diagnostics = diagnostics };
    }

    public static async Task Coop_JevPinsTheDecisionCard()
    {
        var bridge = PlanBridge();
        bridge.CompactStateJson = CoopFrame([11, 15], ended: true);
        var jev = new CoopJevClient(() => bridge.CompactStateJson = CoopFrame([15, 11], ended: true));
        var llm = PlanModel(Hit);
        var result = await FastLoop(bridge, jev, llm).PlayOnceAsync(CancellationToken.None);
        Assert.Equal(1, bridge.ActLog.Single().Card, "Jev must play cid 11 in its new slot, not cid 15.");
        Assert.Equal(0, llm.Requests.Count);
        Assert.Equal(1, jev.Calls);
        Assert.Equal(1, result.RequestsSpent);
        Assert.Equal(7, result.Usage!.TotalTokens);
        Assert.Equal(0.99, result.Confidence);
        Assert.NotNull(result.JevElapsedMilliseconds);
        Assert.Equal(2.0, result.DangerScore);
        Assert.True(result.OfferedOptionIds!.Contains(jev.Choice));
        Assert.Equal(0.99, result.Probabilities![jev.Choice]);
    }

    public static async Task Coop_JevTargetRace()
    {
        var frame = CoopFrame([11], ended: true);
        var bridge = PlanBridge();
        bridge.CompactStateJson = frame;
        bridge.AtDispatchStateJson = frame.Replace("101", "999");
        var llm = PlanModel(Hit);
        var result = await FastLoop(bridge, new CoopJevClient(), llm).PlayOnceAsync(CancellationToken.None);
        Assert.Equal(0, bridge.ActCalls, "A twin took the same target slot inside the lease.");
        Assert.Equal(TurnPlanStopReasons.TargetGone, result.PlanStopReason);
        Assert.Equal(0, llm.Requests.Count);
    }

    public static async Task Coop_JevObservedSupport()
    {
        var bridge = PlanBridge();
        bridge.CompactStateJson = CoopFrame([11]);
        var jev = new CoopJevClient(() => bridge.CompactStateJson = CoopFrame([11], vulnerable: 1));
        var llm = PlanModel(Hit);
        var result = await FastLoop(bridge, jev, llm).PlayOnceAsync(CancellationToken.None);
        Assert.Equal(1, bridge.ActLog.Single().Target, "A settled Vulnerable preview is already better.");
        Assert.Equal(0, llm.Requests.Count);
        Assert.Equal(1, result.RequestsSpent);
    }

    public static async Task Coop_JevFreshGateAndSignals()
    {
        var normal = CoopFrame([11], ended: true);
        var lethal = CoopFrame([11], kill: 1, ended: true);
        var team = new TeamConversation();
        var scope = TeamConversation.CombatScopeFromStateJson(normal);
        foreach (var signal in new[] { TeamIntent.ForFocusFire(1), TeamIntent.ForTargetAnnounce(0) })
        {
            Assert.NotNull(team.Receive(team.Version, scope, "assignment", signal, normal));
            var bridge = PlanBridge();
            bridge.CompactStateJson = lethal;
            var llm = PlanModel(Hit);
            var loop = FastLoop(bridge, new CoopJevClient(), llm, focus: team.FocusForFrame);
            await loop.PlayOnceAsync(CancellationToken.None);
            Assert.Equal(0, bridge.ActLog.Single().Target);
            bridge.CompactStateJson = CoopFrame([11], kill: 1, ended: true, turn: 2);
            await loop.PlayOnceAsync(CancellationToken.None);
            Assert.Equal(1, bridge.ActLog.Last().Target, "The previous turn cannot suppress a live lethal.");
            Assert.Equal(0, llm.Requests.Count);
        }

        foreach (var (frame, stop) in new[]
        {
            (CoopFrame([11], settled: false), TurnPlanStopReasons.Unsettled),
            (CoopFrame([11], turn: 2), TurnPlanStopReasons.TurnChanged),
            (CoopFrame([11], dead: 0), TurnPlanStopReasons.TargetGone),
            (CoopFrame([]), TurnPlanStopReasons.CardGone)
        })
        {
            var bridge = PlanBridge();
            bridge.CompactStateJson = normal;
            var llm = PlanModel(Hit);
            var jev = new CoopJevClient(() => bridge.CompactStateJson = frame);
            var result = await FastLoop(bridge, jev, llm).PlayOnceAsync(CancellationToken.None);
            Assert.Equal(stop, result.PlanStopReason);
            Assert.Equal(1, result.RequestsSpent);
            Assert.Null(result.Confidence);
            Assert.Equal(0, bridge.ActCalls);
            Assert.Equal(0, llm.Requests.Count);
        }

        var race = PlanBridge();
        race.CompactStateJson = lethal;
        race.AtDispatchStateJson = normal;
        var model = PlanModel(Hit);
        var stopped = await FastLoop(race, new CoopJevClient(), model).PlayOnceAsync(CancellationToken.None);
        Assert.Equal(TurnPlanStopReasons.TacticalChanged, stopped.PlanStopReason);
        Assert.Equal(0, race.ActCalls);
        Assert.Equal(0, model.Requests.Count);
    }

    public static async Task Coop_JevBoundedWaitAndCost()
    {
        foreach (var mode in new[] { "block", "strength", "lethal", "ended", "off", "hold", "late-buff" })
        {
            var bridge = PlanBridge();
            var block = mode == "block";
            bridge.CompactStateJson = CoopFrame([block ? 12 : 11], ended: mode == "ended",
                strength: mode == "strength", kill: mode == "lethal" ? 1 : null);
            var jev = new CoopJevClient { Choice = block ? "play_card:0" : "play_card:0->0" };
            var llm = PlanModel(Hit);
            var loop = FastLoop(bridge, jev, llm, plans: mode != "off");
            var clock = Stopwatch.StartNew();
            double dispatch = -1;
            bridge.OnDispatch = () => dispatch = clock.Elapsed.TotalMilliseconds;
            var result = await loop.PlayOnceAsync(CancellationToken.None, reportPhase: phase =>
            {
                if (mode == "late-buff" && phase == PlayPhases.WaitingForGame && jev.Calls == 1)
                    bridge.CompactStateJson = CoopFrame([11], vulnerable: 1);
            });
            Assert.Equal("play_card", result.Acted, mode);
            Assert.Equal(1, jev.Calls);
            Assert.Equal(0, llm.Requests.Count);
            Assert.Equal(1, bridge.WaitCalls, mode);
            Assert.Equal(mode is "hold" or "late-buff" ? 3 : 2, bridge.ActionSnapshotReads, mode);
            Assert.Equal(block ? null : mode is "lethal" or "late-buff" ? 1 : 0, bridge.ActLog.Single().Target, mode);
            Console.WriteLine($"  jev-coop-{mode} jev={jev.Calls} llm={llm.Requests.Count} snapshots={bridge.ActionSnapshotReads} dispatch_ms={dispatch:F1}");
            if (mode != "hold") continue;
            bridge.CompactStateJson = CoopFrame([15]);
            await loop.PlayOnceAsync(CancellationToken.None);
            Assert.Equal(5, bridge.ActionSnapshotReads, "Another card cannot reopen the support wait.");
            Assert.Equal(2, bridge.ActCalls);
        }
    }

    public static async Task Coop_JevNoReplayAndFallback()
    {
        foreach (var status in new[] { "pending", "unknown" })
        {
            var bridge = PlanBridge();
            bridge.CompactStateJson = CoopFrame([11], ended: true);
            bridge.ActResultJson = $$"""{"action":"play_card","status":"{{status}}","stable":false}""";
            var llm = PlanModel(Hit);
            var loop = FastLoop(bridge, new CoopJevClient(), llm);
            var pending = await loop.PlayOnceAsync(CancellationToken.None);
            Assert.True(pending.ExecutedUnsettled);
            bridge.ActResultJson = """{"action":"play_card","status":"completed","stable":true}""";
            var repeated = await loop.PlayOnceAsync(CancellationToken.None);
            Assert.Equal(TurnPlanStopReasons.OutcomeUnknown, repeated.PlanStopReason);
            Assert.Equal(1, bridge.ActCalls);
            Assert.Equal(0, llm.Requests.Count);
            bridge.CompactStateJson = CoopFrame([11], ended: true, turn: 2);
            await loop.PlayOnceAsync(CancellationToken.None);
            Assert.Equal(2, bridge.ActCalls);
        }

        // Cancellation after acceptance must keep the receipt and the pending cid.
        using var source = new CancellationTokenSource();
        var canceled = PlanBridge();
        canceled.CompactStateJson = CoopFrame([11], ended: true);
        var noRetry = PlanModel(Hit);
        var interrupted = FastLoop(canceled, new CoopJevClient(), noRetry);
        canceled.OnReadState = (_, token) =>
        {
            if (canceled.ActCalls > 0) source.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(canceled.CompactStateJson);
        };
        try
        {
            await interrupted.PlayOnceAsync(source.Token);
            throw new Exception("Cancellation after dispatch was swallowed.");
        }
        catch (AgentTurnCanceledException ex)
        {
            Assert.Equal("play_card", ex.Receipt.Acted);
            Assert.True(ex.Receipt.ExecutedUnsettled);
            Assert.Equal(1, ex.Receipt.RequestsSpent);
            Assert.Equal(TurnPlanStopReasons.Canceled, ex.Receipt.PlanStopReason);
        }
        canceled.OnReadState = null;
        var retry = await interrupted.PlayOnceAsync(CancellationToken.None);
        Assert.Equal(TurnPlanStopReasons.OutcomeUnknown, retry.PlanStopReason);
        Assert.Equal(1, canceled.ActCalls);
        Assert.Equal(0, noRetry.Requests.Count);

        var unsure = PlanBridge();
        unsure.CompactStateJson = CoopFrame([11], ended: true);
        var model = PlanModel(Hit);
        var fallback = await FastLoop(unsure, new CoopJevClient { Confidence = 0.1 }, model).PlayOnceAsync(CancellationToken.None);
        Assert.Equal(1, model.Requests.Count);
        Assert.Equal(2, fallback.RequestsSpent);
        Assert.Equal(1, unsure.ActCalls);
        Assert.Null(fallback.Confidence);
    }
}
