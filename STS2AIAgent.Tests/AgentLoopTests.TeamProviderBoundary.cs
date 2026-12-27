using System.Net;
using System.Text;
using System.Text.Json;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Llm;
using STS2AIAgent.Multiplayer;

namespace STS2AIAgent.Tests;

internal static partial class AgentLoopTests
{
    // Exercise the production OpenAiCompatibleClient request construction, dispatch callback,
    // response parser and compatibility retry. Only its HTTP transport is substituted; no key,
    // provider, real model, game installation or network connection is used.
    private sealed class TeamWireHandler(bool reject = false) : HttpMessageHandler, ILlmClientFactory
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Action? AtSend;
        internal int Sent;
        internal string? Body;
        private const string Response =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"Hold block.\"},\"finish_reason\":\"stop\"}]}\n\n"
            + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":7,\"completion_tokens\":10,\"total_tokens\":17}}\n\n"
            + "data: [DONE]\n\n";

        public ILlmClient Create(LlmEndpoint endpoint, TimeSpan? requestTimeout = null) =>
            new OpenAiCompatibleClient(new LlmEndpoint { BaseUrl = "https://fixture.invalid/v1" }, this,
                requestTimeout: requestTimeout);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("fixture.invalid", request.RequestUri!.Host);
            Assert.Null(request.Headers.Authorization);
            Body = await request.Content!.ReadAsStringAsync(token);
            AtSend?.Invoke();
            Interlocked.Increment(ref Sent);
            Entered.TrySetResult();
            if (reject)
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"stream_options unsupported\"}}",
                        Encoding.UTF8, "application/json")
                };
            await Release.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Response, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private static Task<string> WireReply(TeamReplyCoordinator coordinator, TeamConversation history,
        FakeBridge bridge, TeamWireHandler wire, AgentSettings settings, SemaphoreSlim gate,
        SessionBudgetGuard budget, CancellationToken token = default) =>
        coordinator.ReplyAsync("Any ideas?", null, history, bridge, wire, settings, gate, budget, receipt =>
        {
            if (receipt.RequestsSpent > 0) Assert.Equal(0, gate.CurrentCount);
            budget.Observe(receipt);
            return true;
        }, token);

    public static async Task TeamReplies_ProductionTransportWhilePending()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var wire = new TeamWireHandler();
        using var gate = new SemaphoreSlim(1, 1);
        var budget = new SessionBudgetGuard(maxRequests: 2);
        var history = new TeamConversation();
        var bridge = new FakeBridge { CompactStateJson = CoopFrame([11], ended: true) };
        var settings = AgentSettings.CreateDefault();
        settings.AutopilotEnabled = false;
        settings.SpectatorHighlightMs = 0;
        wire.AtSend = () =>
        {
            Assert.Equal(1, budget.RequestCount, "HTTP send must be charged before transport.");
            Assert.Equal(1, gate.CurrentCount, "HTTP transport must not hold play gate.");
        };
        var reply = WireReply(new TeamReplyCoordinator(), history, bridge, wire, settings, gate, budget, deadline.Token);
        await wire.Entered.Task.WaitAsync(deadline.Token);
        Assert.False(reply.IsCompleted);
        using (var doc = JsonDocument.Parse(wire.Body!))
        {
            Assert.True(!doc.RootElement.TryGetProperty("tools", out var tools) || tools.GetArrayLength() == 0);
            Assert.False(doc.RootElement.TryGetProperty("tool_choice", out _));
        }

        var play = PlanModel(Hit);
        var loop = new AgentLoop(bridge, play, () => settings, teamContext: history.BuildTeamContext, budgetGuard: () => budget);
        try
        {
            await AutoPlayRecovery.RunAsync(t => loop.PlayOnceAsync(t), result => Assert.Equal("play_card", result.Acted),
                deadline.Token, budgetGuard: budget, turnGate: gate);
            throw new Exception("Expected stop on shared request budget.");
        }
        catch (AutoPlayStoppedException ex) { Assert.Equal(StopKindPolicy.Budget, ex.Kind); }
        Assert.Equal(1, bridge.ActCalls);
        Assert.Equal(1, wire.Sent);
        Assert.Equal(1, play.Requests.Count);
        Assert.Equal(2, budget.RequestCount);
        Assert.False(reply.IsCompleted, "Actual tool dispatch must finish while production HTTP chat is pending.");
        var tokensBefore = budget.ConsumedTokens;
        wire.Release.TrySetResult();
        Assert.Equal("Hold block.", await reply);
        Assert.Equal(tokensBefore + 17, budget.ConsumedTokens);
        Assert.Equal(2, budget.RequestCount, "SSE usage must not double-charge the already dispatched request.");
    }

    public static async Task TeamReplies_ProductionTransportRetryAndCancellation()
    {
        foreach (var reject in new[] { false, true })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var source = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            using var wire = new TeamWireHandler(reject);
            using var gate = new SemaphoreSlim(1, 1);
            var coordinator = new TeamReplyCoordinator();
            var budget = new SessionBudgetGuard(maxRequests: 4);
            var history = new TeamConversation();
            var bridge = new FakeBridge { CompactStateJson = CoopFrame([11], ended: true) };
            var settings = AgentSettings.CreateDefault();
            var pending = WireReply(coordinator, history, bridge, wire, settings, gate, budget, source.Token);
            await wire.Entered.Task.WaitAsync(deadline.Token);
            if (!reject) source.Cancel();
            try
            {
                await pending;
                throw new Exception("Expected cancellation or compatibility retry cap.");
            }
            catch (OperationCanceledException) when (!reject) { }
            catch (InvalidOperationException) when (reject) { }
            Assert.Equal(1, wire.Sent, "Production 400 demotion and canceled requests may not send a second request.");
            Assert.Equal(1, budget.RequestCount);
            Assert.Equal(0, budget.ConsumedTokens, "No usage was reported; not a fabricated token charge.");
            Assert.Equal(1, gate.CurrentCount);
            Assert.Equal(1, history.Snapshot().Count);
            Assert.Equal(0, bridge.ActCalls);

            using var fresh = new TeamWireHandler();
            fresh.Release.TrySetResult();
            Assert.Equal("Hold block.", await WireReply(coordinator, history, bridge, fresh, settings, gate, budget, deadline.Token));
            Assert.Equal(2, budget.RequestCount);
            Assert.Equal(17, budget.ConsumedTokens);
            Assert.Equal(3, history.Snapshot().Count);
        }
    }
}
