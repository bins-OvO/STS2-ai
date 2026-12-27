using System.Net;
using System.Text;
using STS2AIAgent.Config;
using STS2AIAgent.Multiplayer;

namespace STS2AIAgent.Tests;

internal static class CompanionHudStatusTests
{
    private const string Health = """{"ok":true,"data":{"service":"sts2-ai-agent","status":"ready","instance_role":"companion","api_port":8081,"process_id":123,"play_phase":"running"}}""";
    private static string Combat(string readiness) => """{"ok":true,"data":{"screen":"COMBAT","combat":{"action_readiness":""" + readiness + "}}}";
    private static CompanionHudStatus Read(string readiness, string health = Health) =>
        CompanionHudStatus.Parse(health, Combat(readiness), 10)!;

    public static void ReadsOnlyObservedCombatState()
    {
        Assert.Equal("已结束回合 · 等队友", Read("""{"local_ready_to_end_turn":true,"all_players_ready_to_end_turn":false}""").Describe(true));
        Assert.Equal("已结束回合", Read("""{"local_ready_to_end_turn":true}""").Describe(true));
        Assert.Equal("全员已结束回合", Read("""{"local_ready_to_end_turn":true,"all_players_ready_to_end_turn":true}""").Describe(true));
        Assert.Equal("回合结算中", Read("""{"ending_turn_phase_two":true,"local_ready_to_end_turn":true}""").Describe(true));
        Assert.Equal("出牌动画中", Read("""{"hand_in_card_play":true}""").Describe(true));
        Assert.Equal("正在选牌", Read("""{"hand_in_card_selection":true}""").Describe(true));
        Assert.Equal("游戏动作待处理", Read("""{"reason":"game_action_queued"}""").Describe(true));
        Assert.Equal("游戏动作执行中", Read("""{"reason":"game_action_running"}""").Describe(true));
        Assert.Equal("可行动", Read("""{"can_use_combat_actions":true,"reason":"ready"}""").Describe(true));
        Assert.Equal("等待行动阶段", Read("""{"reason":"not_player_action_phase"}""").Describe(true));
        Assert.Equal("等待游戏状态稳定", Read("""{"reason":"snapshot_stabilizing"}""").Describe(true));
        Assert.Equal("游戏已暂停", Read("""{"is_paused":true,"local_ready_to_end_turn":true}""").Describe(true));
        Assert.Equal("战斗收尾中", Read("""{"combat_over_or_ending":true,"all_players_ready_to_end_turn":true}""").Describe(true));
    }

    public static void UnknownAndPauseStayHonest()
    {
        Assert.Equal("自动游玩中", Read("{}").Describe(true));
        Assert.Equal("自动游玩中", Read("""{"reason":"asking_model"}""").Describe(true));
        Assert.Equal("自动游玩中", Read("""{"combat_in_progress":false,"local_ready_to_end_turn":true}""").Describe(true));
        Assert.Equal("自动游玩已暂停", Read("""{"local_ready_to_end_turn":true}""", """{"play_phase":"paused"}""").Describe(true));
        Assert.Equal("外部控制模式 · 可行动", Read("""{"reason":"ready","can_use_combat_actions":true}""", """{"play_phase":"paused"}""").Describe(false));
        Assert.Equal("自动游玩正在暂停", Read("{}", """{"play_phase":"stopping"}""").Describe(true));
        Assert.Equal("状态未确认", Read("{}", """{"play_phase":"other"}""").Describe(true));
        Assert.Equal("自动游玩中", CompanionHudStatus.Parse(Health, """{"screen":"MAP","combat":{"action_readiness":{"local_ready_to_end_turn":true}}}""", 0)!.Describe(true));
        Assert.Null(CompanionHudStatus.Parse(Health, """{"ok":false,"data":{"screen":"COMBAT"}}""", 0));
        Assert.Null(CompanionHudStatus.Parse(Health, """{"ok":true,"data":{}}""", 0));
        Assert.Null(CompanionHudStatus.Parse("{invalid", "{}", 0));
        Assert.Null(CompanionHudStatus.Parse(Health, null, 0));
    }

    public static async Task ExistingVerifiedReadPopulatesAndInvalidatesTheCache()
    {
        using var handler = new FakeRead();
        using var http = new HttpClient(handler);
        var connection = new CompanionConnection(8081, 123, CompanionConnection.CreateToken(), http);
        Assert.Null(connection.CurrentHudStatus(System.Environment.TickCount64));
        Assert.True(await connection.TryReadStateAsync(CancellationToken.None) != null);
        var snapshot = connection.CurrentHudStatus(System.Environment.TickCount64)!;
        Assert.Equal("已结束回合 · 等队友", snapshot.Describe(true));
        Assert.Null(connection.CurrentHudStatus(snapshot.AtMs - 1));
        Assert.Null(connection.CurrentHudStatus(snapshot.AtMs + CompanionHudStatus.LifetimeMs));
        var replacement = new CompanionConnection(8081, 456, CompanionConnection.CreateToken(), http);
        Assert.Null(replacement.CurrentHudStatus(System.Environment.TickCount64));
        Assert.Equal(2, handler.Reads);
        handler.ReplaceProcess = true;
        Assert.Null(await connection.TryReadStateAsync(CancellationToken.None));
        Assert.Null(connection.CurrentHudStatus(System.Environment.TickCount64));
        Assert.Equal(3, handler.Reads); // no /state from wrong PID
        handler.ReplaceProcess = false;
        _ = await connection.TryReadStateAsync(CancellationToken.None);
        Assert.True(connection.CurrentHudStatus(System.Environment.TickCount64) != null);
        handler.FailState = true;
        Assert.Null(await connection.TryReadStateAsync(CancellationToken.None));
        Assert.Null(connection.CurrentHudStatus(System.Environment.TickCount64));
        Assert.Equal(7, handler.Reads);
    }

    public static void SharesLayoutAndKeepsExistingHudControls()
    {
        // Narrow 480px high window, local autoplay banner underneath existing game chrome.
        Assert.True(CompanionHudStatus.FitBoth(115.2f, 720));
        Assert.False(CompanionHudStatus.FitBoth(204, 480));
        var settings = AgentSettings.CreateDefault();
        Assert.True(settings.ShowTeammateStatusHud);
        settings.ShowTeammateStatusHud = false;
        Assert.False(SettingsClone.Clone(settings).ShowTeammateStatusHud);
        var hud = AgentSourceFixture.Read("STS2AIAgent/Ui/AgentOverlayHost.Hud.cs");
        Assert.Contains("runtime.RequestTeammateStatusRefresh()", hud);
        Assert.Contains("connection.CurrentHudStatus(System.Environment.TickCount64)", hud);
        Assert.Contains("settings.ShowTeammateStatusHud && settings.HudMode != AgentSettings.HudOff", hud);
        Assert.Contains("_teamHudStatus.MouseFilter = Control.MouseFilterEnum.Ignore", hud);
        Assert.Contains("_teamHudStatus.FocusMode = Control.FocusModeEnum.None", hud);
        Assert.Contains("CompanionHudStatus.FitBoth", hud);
        var source = AgentSourceFixture.Read("STS2AIAgent/Ui/AgentOverlayHost.cs");
        Assert.Contains("_instance?._teamHudStatus?.Visible == true", source);
        Assert.Contains("_instance._teamHudStatus.Visible = false", source);
    }

    private sealed class FakeRead : HttpMessageHandler
    {
        public bool ReplaceProcess { get; set; }
        public bool FailState { get; set; }
        public int Reads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Reads++;
            string body;
            if (request.RequestUri?.AbsolutePath == "/health") body = ReplaceProcess
                ? Health.Replace("123", "456", StringComparison.Ordinal) : Health;
            else
            {
                Assert.Equal("/state", request.RequestUri?.AbsolutePath);
                if (FailState) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                body = Combat("""{"local_ready_to_end_turn":true,"all_players_ready_to_end_turn":false}""");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
