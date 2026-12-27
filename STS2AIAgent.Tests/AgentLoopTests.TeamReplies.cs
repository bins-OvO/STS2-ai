using System.Diagnostics;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Llm;
using STS2AIAgent.Multiplayer;

namespace STS2AIAgent.Tests;

internal static partial class AgentLoopTests
{
    // Same dispatch/retry callbacks as OpenAiCompatibleClient, without HTTP or a real clock.
    private sealed class PendingReply : ILlmClientFactory, ILlmClient, IDispatchNotifyingLlmClient
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource<string> Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Retry;
        internal Action? BeforeSend;
        internal int Sent;
        internal LlmRequest? Last;
        public ILlmClient Create(LlmEndpoint endpoint, TimeSpan? requestTimeout = null) => this;
        public Task<string> PingAsync(string model, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> ProbeToolCallingAsync(string model, LlmTool tool, string prompt, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public async Task<LlmCompletion> CompleteAsync(LlmRequest request, CancellationToken cancellationToken)
        {
            Last = request;
            BeforeSend?.Invoke();
            request.OnDispatch!.Invoke();
            Sent++;
            Entered.TrySetResult();
            if (Retry)
            {
                request.BeforeRetry!.Invoke();
                request.OnDispatch.Invoke();
                Sent++;
            }
            return new LlmCompletion
            {
                Content = await Finish.Task.WaitAsync(cancellationToken),
                Usage = new LlmUsage { TotalTokens = 17 }
            };
        }
    }

    private sealed class ReplyFixture
    {
        internal readonly TeamConversation History = new();
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly TeamReplyCoordinator Coordinator = new();
        internal readonly FakeBridge Bridge = new() { CompactStateJson = CoopFrame([11], ended: true) };
        internal SessionBudgetGuard Budget = new(maxRequests: 10);
        internal PendingReply Client = new();
        internal Task<string> Send(string message, TeamIntent? intent = null, CancellationToken token = default)
        {
            var session = Budget;
            return Coordinator.ReplyAsync(message, intent, History, Bridge, Client, AgentSettings.CreateDefault(),
                Gate, session, receipt =>
                {
                    if (session != Budget) return false;
                    if (receipt.RequestsSpent > 0) Assert.Equal(0, Gate.CurrentCount, "Dispatch must be charged under the gate.");
                    session.Observe(receipt);
                    return true;
                }, token);
        }
    }

    public static async Task TeamReplies_PlayWhileReplyPending()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var f = new ReplyFixture { Budget = new SessionBudgetGuard(maxRequests: 2) };
        var reply = f.Send("Any ideas?", token: deadline.Token);
        await f.Client.Entered.Task.WaitAsync(deadline.Token);
        Assert.Equal(1, f.Gate.CurrentCount);
        Assert.Equal(1, f.Budget.RequestCount);
        Assert.Equal(1, f.Bridge.StateReads);
        Assert.Equal(0, f.Client.Last!.Tools?.Count ?? 0);
        Assert.Null(f.Client.Last.OnReasoningDelta);
        Assert.Equal(1, f.History.Snapshot().Count);
        var model = PlanModel(Hit);
        var settings = AgentSettings.CreateDefault();
        settings.SpectatorHighlightMs = 0;
        settings.AutopilotEnabled = false;
        var loop = new AgentLoop(f.Bridge, model, () => settings, teamContext: f.History.BuildTeamContext, budgetGuard: () => f.Budget);
        var watch = Stopwatch.StartNew();
        var actMs = -1.0;
        f.Bridge.OnDispatch = () => actMs = watch.Elapsed.TotalMilliseconds;
        try
        {
            await AutoPlayRecovery.RunAsync(t => loop.PlayOnceAsync(t), result => Assert.Equal("play_card", result.Acted),
                deadline.Token, budgetGuard: f.Budget, turnGate: f.Gate);
            throw new Exception("Expected to stop on the two-request cap.");
        }
        catch (AutoPlayStoppedException ex) { Assert.Equal(StopKindPolicy.Budget, ex.Kind); }
        Assert.False(reply.IsCompleted);
        Assert.Equal(1, f.Bridge.ActCalls);
        Assert.Equal(1, model.Requests.Count);
        Assert.True(model.Requests.Single().Messages.Any(m => m.Content?.Contains("Any ideas?") == true));
        Assert.Equal(2, f.Budget.RequestCount);
        var before = f.Budget.ConsumedTokens;
        f.Client.Finish.SetResult("Defend.");
        Assert.Equal("Defend.", await reply);
        Assert.Equal(before + 17, f.Budget.ConsumedTokens);
        Assert.Equal(2, f.Budget.RequestCount);
        Assert.Equal(2, f.History.Snapshot().Count);
        Console.WriteLine($"  pending-chat play_requests={model.Requests.Count} chat_requests={f.Client.Sent} dispatch_ms={actMs:F1}");
    }

    public static async Task TeamReplies_SignalsAndEpochs()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var f = new ReplyFixture();
        var delayed = f.Send("question", token: deadline.Token);
        await f.Client.Entered.Task.WaitAsync(deadline.Token);
        await f.Gate.WaitAsync(deadline.Token);
        try
        {
            Assert.Contains("你负责", await f.Send("taking left", TeamIntent.ForFocusFire(0)));
            Assert.Contains("不要", f.History.FocusFireInstruction()!);
            Assert.Contains("一起集火", await f.Send("hit right together", TeamIntent.ForTargetAnnounce(1)));
            Assert.Contains("一起集火", f.History.FocusFireInstruction()!);
            Assert.Equal(1, f.Client.Sent);
            Assert.Equal(0, f.Gate.CurrentCount);
        }
        finally { f.Gate.Release(); }
        f.Client.Finish.SetResult("obsolete reply");
        Assert.False((await delayed).Contains("obsolete"));
        Assert.False(f.History.Snapshot().Any(t => t.Text.Contains("obsolete")));
        var old = f.History.Version;
        f.History.ObserveCombatScope("|-1|2");
        Assert.Null(f.History.Receive(old, "|-1|1", "late", TeamIntent.ForFocusFire(0), f.Bridge.CompactStateJson));
        Assert.Null(f.History.LatestFocusFire());
        Assert.Null(f.History.LatestIntent(TeamIntent.TargetAnnounce));
        Assert.False(f.History.BuildTeamContext()!.Contains("hit right"));
        Assert.True(f.History.Snapshot().Any(t => t.Text == "hit right together"));
        f.History.ObserveCombatScope("|-1|1");
        Assert.True(f.History.LatestFocusFire() == null, "Revisiting a scope must not revive a retired signal.");
        f.Bridge.CompactStateJson = """{"screen":"MAP"}""";
        Assert.Contains("未采用", await f.Send("wrong screen", TeamIntent.ForFocusFire(0)));
        Assert.Equal(1, f.Client.Sent);
        Assert.Equal(0, f.Bridge.ActCalls);
    }

    public static async Task TeamReplies_SignalCanOvertakeTranscriptOnly()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var initiallyObserved in new[] { false, true })
        {
            var f = new ReplyFixture();
            var frame = f.Bridge.CompactStateJson;
            if (initiallyObserved)
                f.History.ObserveCombatScope(TeamConversation.CombatScopeFromStateJson(frame), frame);
            var chatRead = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var signalRead = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Bridge.OnReadState = (n, token) => (n == 1 ? chatRead.Task : signalRead.Task).WaitAsync(token);
            Assert.True(f.Gate.Wait(0)); // Local acknowledgement, not a model call.
            try
            {
                var chat = f.Send("asking", token: deadline.Token);
                var signal = f.Send("taking right", TeamIntent.ForFocusFire(1), deadline.Token);
                Assert.Equal(2, f.Bridge.StateReads, "Both reads must start before either is committed.");
                chatRead.SetResult(frame);
                Assert.Contains("优先出牌", await chat);
                signalRead.SetResult(frame);
                Assert.Contains("你负责", await signal);
                Assert.Equal(1, f.History.LatestFocusFire()!.enemy_index);
                Assert.Equal(2, f.History.Snapshot().Count);
                Assert.Equal(0, f.Client.Sent);
                Assert.Equal(0, f.Budget.RequestCount);
            }
            finally { f.Gate.Release(); }
        }

        // The same relaxed transcript gate must never admit a superseded assignment or scope.
        foreach (var mode in new[] { "new-signal", "turn", "round-trip", "clear", "twin" })
        {
            var f = new ReplyFixture();
            var frame = f.Bridge.CompactStateJson;
            var scope = TeamConversation.CombatScopeFromStateJson(frame);
            await f.Send("original", TeamIntent.ForFocusFire(0), deadline.Token);
            var delayedRead = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Bridge.OnReadState = (n, token) => n == 2 ? delayedRead.Task.WaitAsync(token) : Task.FromResult(frame);
            var stale = f.Send("obsolete", TeamIntent.ForFocusFire(1), deadline.Token);
            switch (mode)
            {
                case "new-signal": await f.Send("latest", TeamIntent.ForTargetAnnounce(0), deadline.Token); break;
                case "turn": f.History.ObserveCombatScope("|-1|2"); break;
                case "round-trip": f.History.ObserveCombatScope("|-1|2"); f.History.ObserveCombatScope(scope, frame); break;
                case "clear": f.History.Clear(); break;
                case "twin": f.History.ObserveCombatScope(scope, frame.Replace("101", "901")); break;
            }
            delayedRead.SetResult(frame);
            Assert.Contains("未采用", await stale);
            Assert.False(f.History.Snapshot().Any(turn => turn.Text == "obsolete"), mode);
            if (mode == "new-signal")
                Assert.Equal(TeamIntent.TargetAnnounce, f.History.LatestFocusFire()!.type);
            else
                Assert.Null(f.History.LatestFocusFire());
            Assert.Equal(0, f.Client.Sent);
        }
    }

    public static async Task TeamReplies_ExpireWhenTwinTakesSlot()
    {
        var f = new ReplyFixture();
        await f.Send("taking left", TeamIntent.ForFocusFire(0));
        var frame = f.Bridge.CompactStateJson;
        var scope = TeamConversation.CombatScopeFromStateJson(frame);
        f.History.ObserveCombatScope(scope, frame);
        Assert.NotNull(f.History.LatestFocusFire());
        await f.Send("all hit right", TeamIntent.ForTargetAnnounce(1));
        Assert.False(f.History.BuildTeamContext()!.Contains("taking left"));
        Assert.Contains("all hit right", f.History.BuildTeamContext()!);
        f.History.ObserveCombatScope(scope, frame.Replace("102", "203"));
        Assert.Null(f.History.LatestFocusFire());
        Assert.Null(f.History.BuildDecisionContext());
        Assert.Equal(2, f.History.Snapshot().Count);
        f.Bridge.CompactStateJson = CoopFrame([11], dead: 1);
        Assert.Contains("未采用", await f.Send("already dead", TeamIntent.ForTargetAnnounce(1)));
        Assert.Equal(0, f.Client.Sent);
        Assert.Equal(0, f.Bridge.ActCalls);
    }

    public static async Task TeamReplies_BudgetAndPriority()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var mode in new[] { "last", "spent", "token", "busy", "dispatch-race", "cap-change" })
        {
            var f = new ReplyFixture();
            if (mode == "last") f.Budget = new SessionBudgetGuard(maxRequests: 1);
            if (mode == "spent") f.Budget = new SessionBudgetGuard(maxRequests: 1, initialRequests: 1);
            if (mode == "token") f.Budget = new SessionBudgetGuard(maxTokens: 1000);
            if (mode == "busy") await f.Gate.WaitAsync(deadline.Token);
            if (mode == "dispatch-race") f.Client.BeforeSend = () => Assert.True(f.Gate.Wait(0));
            if (mode == "cap-change") f.Client.BeforeSend = () => f.Budget.UpdateLimits(null, 1);
            var requests = f.Budget.RequestCount;
            var response = await f.Send("hello", token: deadline.Token);
            Assert.Contains("优先出牌", response);
            Assert.Equal(0, f.Client.Sent, mode);
            Assert.Equal(requests, f.Budget.RequestCount, mode);
            Assert.Equal(1, f.History.Snapshot().Count);
            Assert.Equal(mode is "busy" or "dispatch-race" ? 0 : 1, f.Gate.CurrentCount);
            await f.Send("mine", TeamIntent.ForFocusFire(0));
            Assert.Equal(0, f.History.LatestFocusFire()!.enemy_index);
            Assert.Equal(requests, f.Budget.RequestCount);
        }
    }

    public static async Task TeamReplies_Interruptions()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var mode in new[] { "cancel", "fault", "clear", "reset", "turn", "retry" })
        {
            using var source = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            var f = new ReplyFixture();
            var original = f.Budget;
            f.Client.Retry = mode == "retry";
            var pending = f.Send("first", token: source.Token);
            await f.Client.Entered.Task.WaitAsync(deadline.Token);
            if (mode != "retry")
            {
                try
                {
                    await f.Send("duplicate", token: deadline.Token);
                    throw new Exception("Concurrent ordinary chat was accepted.");
                }
                catch (InvalidOperationException) { }
            }
            if (mode == "turn") f.History.ObserveCombatScope("|-1|2");
            if (mode == "clear") f.History.Clear();
            if (mode == "reset") f.Budget = new SessionBudgetGuard(maxRequests: 3);
            if (mode == "cancel") source.Cancel();
            else if (mode == "fault") f.Client.Finish.SetException(new HttpRequestException("offline"));
            else f.Client.Finish.SetResult("late output");
            try
            {
                Assert.False((await pending).Contains("late output"));
                Assert.True(mode is "clear" or "reset" or "turn", mode);
            }
            catch (OperationCanceledException) when (mode == "cancel") { }
            catch (InvalidOperationException) when (mode is "fault" or "retry") { }
            Assert.Equal(1, original.RequestCount, mode);
            Assert.Equal(1, f.Client.Sent, mode);
            Assert.Equal(1, f.Gate.CurrentCount, mode);
            Assert.Equal(mode == "clear" ? 0 : 1, f.History.Snapshot().Count, mode);
            if (mode == "reset") Assert.Equal(0, f.Budget.ConsumedTokens);
            f.Client = new PendingReply();
            f.Client.Finish.SetResult("fresh output");
            Assert.Equal("fresh output", await f.Send("next", token: deadline.Token));
            Assert.Equal(mode == "reset" ? 1 : 2, f.Budget.RequestCount, mode);
        }
    }
}
