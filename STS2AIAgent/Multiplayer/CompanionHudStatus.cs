using System.Text.Json;
using STS2AIAgent.Localization;

namespace STS2AIAgent.Multiplayer;

/// <summary>Facts from the existing, process-verified /health and /state read. Never guesses that the model is thinking.</summary>
internal sealed record CompanionHudStatus(string? Phase, string? CombatCue, long AtMs)
{
    // Existing panel poll: 2s with a 2s total deadline. A late, failed, or abandoned read cannot
    // keep a "ready" / "waiting" badge alive indefinitely.
    public const long LifetimeMs = 5000;
    public bool IsFresh(long nowMs) => nowMs >= AtMs && nowMs - AtMs < LifetimeMs;

    public string Describe(bool automaticRoute)
    {
        var combat = CombatCue switch
        {
            "game_paused" => Loc.T("游戏已暂停"),
            "combat_ending" => Loc.T("战斗收尾中"),
            "turn_ending" => Loc.T("回合结算中"),
            "party_ended" => Loc.T("全员已结束回合"),
            "ended_waiting" => Loc.T("已结束回合 · 等队友"),
            "ended" => Loc.T("已结束回合"),
            "playing_card" => Loc.T("出牌动画中"),
            "selecting_card" => Loc.T("正在选牌"),
            "game_action" => Loc.T("游戏动作执行中"),
            "game_queued" => Loc.T("游戏动作待处理"),
            "waiting_phase" => Loc.T("等待行动阶段"),
            "waiting_stable" => Loc.T("等待游戏状态稳定"),
            "ready" => Loc.T("可行动"),
            _ => null
        };

        // Explicit gameplay animation/settlement can continue after pausing autoplay; say only
        // what we can substantiate, rather than equating a ready hand with a model request.
        if (Phase == "stopping") return Loc.T("自动游玩正在暂停");
        if (Phase == "paused") return automaticRoute
            ? Loc.T("自动游玩已暂停")
            : Loc.T("外部控制模式") + (combat == null ? "" : " · " + combat);
        if (Phase == "running") return combat ?? Loc.T("自动游玩中");
        return combat ?? Loc.T("状态未确认");
    }

    public static CompanionHudStatus? Parse(string? healthJson, string? stateJson, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(healthJson) || string.IsNullOrWhiteSpace(stateJson)) return null;
        try
        {
            using var health = JsonDocument.Parse(healthJson);
            using var state = JsonDocument.Parse(stateJson);
            var h = Payload(health.RootElement);
            var s = Payload(state.RootElement);
            if (h == null || s == null || Text(s.Value, "screen") == null) return null;
            var phase = Text(h.Value, "play_phase");
            if (phase is not ("running" or "paused" or "stopping")) phase = null;
            string? cue = null;
            if (Text(s.Value, "screen") == "COMBAT" && Object(s.Value, "combat") is { } combat
                && Object(combat, "action_readiness") is { } readiness)
            {
                cue = CombatState(readiness);
            }
            return new CompanionHudStatus(phase, cue, nowMs);
        }
        catch (JsonException) { return null; }
    }

    private static string? CombatState(JsonElement state)
    {
        if (True(state, "is_paused")) return "game_paused";
        if (True(state, "combat_over_or_ending")) return "combat_ending";
        if (False(state, "combat_in_progress")) return null;
        if (True(state, "ending_turn_phase_one") || True(state, "ending_turn_phase_two")) return "turn_ending";
        if (True(state, "all_players_ready_to_end_turn")) return "party_ended";
        if (True(state, "local_ready_to_end_turn")) return False(state, "all_players_ready_to_end_turn")
            ? "ended_waiting" : "ended";
        if (True(state, "hand_in_card_play")) return "playing_card";
        if (True(state, "hand_in_card_selection")) return "selecting_card";
        // The allowlist distinguishes running from queued actions; neither is necessarily the
        // AI's card. These reasons come from the same readiness gate as the game state.
        switch (Text(state, "reason"))
        {
            case "game_action_running": return "game_action";
            case "game_action_queued":
            case "action_queue_unsettled": return "game_queued";
            case "not_player_action_phase": return "waiting_phase";
            case "snapshot_stabilizing": return "waiting_stable";
        }
        return True(state, "can_use_combat_actions") && Text(state, "reason") == "ready" ? "ready" : null;
    }

    private static JsonElement? Payload(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        if (!value.TryGetProperty("ok", out _)) return value;
        return True(value, "ok") ? Object(value, "data") : null;
    }

    private static JsonElement? Object(JsonElement value, string key) =>
        value.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;
    private static string? Text(JsonElement value, string key) =>
        value.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool True(JsonElement value, string key) =>
        value.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
    private static bool False(JsonElement value, string key) =>
        value.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.False;

    // Status and reply share one compact placement. If both cannot fit, keep the transient reply
    // visible rather than letting either enter the hand area.
    public static bool FitBoth(float y, float viewportHeight) => y + 32 + 4 + 28 <= viewportHeight / 2;
}
