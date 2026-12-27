using STS2AIAgent.Config;
using STS2AIAgent.Llm;
using STS2AIAgent.Localization;
using STS2AIAgent.Multiplayer;

namespace STS2AIAgent.Agent;

/// <summary>
/// An optional reply is one read-only request. Never queue it behind play, or hold the play
/// semaphore over a game read or provider wait. A typed signal needs no provider at all.
/// </summary>
internal sealed class TeamReplyCoordinator
{
    private readonly SemaphoreSlim _chat = new(1, 1);

    public async Task<string> ReplyAsync(string text, TeamIntent? intent, TeamConversation conversation,
        IGameBridge bridge, ILlmClientFactory factory, AgentSettings settings, SemaphoreSlim turnGate,
        SessionBudgetGuard budget, Func<AgentTurnResult, bool> account, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var ordinary = intent == null;
        if (ordinary && !_chat.Wait(0, token))
            throw new InvalidOperationException(Loc.T("上一条队伍消息仍在处理中。"));
        try
        {
            var version = conversation.CaptureReadStamp();
            var state = await bridge.GetCompactStateJsonAsync(token);
            token.ThrowIfCancellationRequested();
            var scope = TeamConversation.CombatScopeFromStateJson(state);
            var incoming = conversation.Receive(version, scope, text, intent, state);
            if (incoming == null) return Loc.T("局面已变，未采用这条消息。");
            if (intent != null)
                return intent.type switch
                {
                    TeamIntent.FocusFire => Loc.T("收到，你负责 {0} 号。", intent.enemy_index),
                    TeamIntent.TargetAnnounce => Loc.T("收到，一起集火 {0} 号。", intent.enemy_index),
                    _ => Loc.T("已记下药水分配。")
                };

            var acknowledgment = Loc.T("已记下你的消息，优先出牌。");
            // A token ceiling has no safe concurrent allowance before provider usage arrives.
            // Keep the final request for gameplay. A fresh check at dispatch closes the race
            // with a turn that started during request construction.
            bool CanSpend() => budget.MaxTokens == null && budget.CheckBudget(extraRequests: 1) == null;
            if (turnGate.CurrentCount == 0 || !CanSpend()) return acknowledgment;

            var skipped = false;
            void BeginRequest()
            {
                token.ThrowIfCancellationRequested();
                if (turnGate.Wait(0, token))
                {
                    try
                    {
                        if (conversation.Version == incoming.Version && CanSpend()
                            && account(new AgentTurnResult { RequestsSpent = 1 })) return;
                    }
                    finally { turnGate.Release(); }
                }
                skipped = true;
                throw new InvalidOperationException(acknowledgment);
            }

            // No gameplay callbacks, mutable turn memory, streaming thoughts or retry budget
            // are shared with the active loop. The session already paid at HTTP submission.
            var one = new SessionBudgetGuard(maxRequests: 1);
            var loop = new AgentLoop(bridge, factory, () => settings, budgetGuard: () => one);
            AgentTurnResult result;
            try
            {
                result = await loop.ChatAsync(text, incoming.History, new ChatOptions
                {
                    TeammateConversation = true, TeamSnapshot = state, BeginTeamRequest = BeginRequest
                }, token);
            }
            catch (AgentTurnCanceledException ex)
            {
                account(new AgentTurnResult { Usage = ex.Receipt.Usage });
                throw;
            }

            var current = account(new AgentTurnResult { Usage = result.Usage });
            token.ThrowIfCancellationRequested();
            if (skipped || !current || conversation.Version != incoming.Version) return acknowledgment;
            if (result.Error != null) throw new InvalidOperationException(result.Error);
            var reply = result.AssistantText?.Trim();
            if (string.IsNullOrEmpty(reply))
                throw new InvalidOperationException(Loc.T("队友未返回文本回复；建议已记录供后续决策参考。"));
            if (reply.Length > TeamConversation.MaxMessageLength) reply = reply[..TeamConversation.MaxMessageLength];
            return conversation.Complete(incoming.Version, reply) ? reply : acknowledgment;
        }
        finally
        {
            if (ordinary) _chat.Release();
        }
    }
}
