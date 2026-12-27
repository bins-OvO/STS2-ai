using Godot;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Localization;
using STS2AIAgent.Multiplayer;

namespace STS2AIAgent.Ui;

internal sealed partial class AgentOverlayHost
{
    private CanvasLayer? _hudLayer;
    private AgentHud? _hud;
    private Label? _teamCaption;
    private Label? _teamHudStatus;
    private string? _drawnTeamReply;
    private ulong _lastCaptionTick;
    private bool _capturePanelWasVisible;
    private bool _captureEdgeWasVisible;

    private void InstallHud(Window root)
    {
        _hudLayer = new CanvasLayer { Name = "STS2AgentIntentLayer", Layer = 120, ProcessMode = Node.ProcessModeEnum.Always };
        _hud = new AgentHud();
        _hud.Theme = _host?.Theme;
        _hudLayer.AddChild(_hud);
        // A sibling, not a child of the local autoplay HUD: the most common co-op host plays by hand.
        _teamCaption = UiFactory.StatusLine(UiFactory.FontBody + 2);
        _teamCaption.Name = "STS2TeamReplyCaption";
        _teamCaption.Visible = false;
        _teamCaption.MouseFilter = Control.MouseFilterEnum.Ignore;
        _teamCaption.FocusMode = Control.FocusModeEnum.None;
        _teamCaption.VerticalAlignment = VerticalAlignment.Center;
        _teamCaption.AddThemeColorOverride("font_color", new Color(0.97f, 0.98f, 1f));
        var back = new StyleBoxFlat
        {
            BgColor = new Color(0.05f, 0.07f, 0.10f, 0.85f),
            ContentMarginLeft = 10, ContentMarginRight = 10,
            CornerRadiusTopLeft = 5, CornerRadiusTopRight = 5,
            CornerRadiusBottomLeft = 5, CornerRadiusBottomRight = 5
        };
        _teamCaption.AddThemeStyleboxOverride("normal", back);
        _teamCaption.Theme = _host?.Theme;
        _hudLayer.AddChild(_teamCaption);
        _teamHudStatus = UiFactory.StatusLine(UiFactory.FontBody);
        _teamHudStatus.Name = "STS2TeamStatusChip";
        _teamHudStatus.Visible = false;
        _teamHudStatus.MouseFilter = Control.MouseFilterEnum.Ignore;
        _teamHudStatus.FocusMode = Control.FocusModeEnum.None;
        _teamHudStatus.VerticalAlignment = VerticalAlignment.Center;
        _teamHudStatus.AddThemeColorOverride("font_color", new Color(0.77f, 0.91f, 1f));
        _teamHudStatus.AddThemeStyleboxOverride("normal", back);
        _teamHudStatus.Theme = _host?.Theme;
        _hudLayer.AddChild(_teamHudStatus);
        root.CallDeferred(Node.MethodName.AddChild, _hudLayer);
    }

    private void RefreshHud()
    {
        if (_hud != null && GodotObject.IsInstanceValid(_hud) && _hud.IsInsideTree())
            _hud.Refresh(AgentRuntime.Instance, _captureHidden);
        RefreshTeamCaption();
    }

    private void RefreshTeamCaption()
    {
        var label = _teamCaption;
        if (label == null || !GodotObject.IsInstanceValid(label) || !label.IsInsideTree()) return;
        if (_captureHidden || _panel?.Visible == true)
        {
            label.Visible = false;
            if (_teamHudStatus != null) _teamHudStatus.Visible = false;
            return;
        }

        var now = Time.GetTicksMsec();
        if (now - _lastCaptionTick < 100) return;
        _lastCaptionTick = now;
        var runtime = AgentRuntime.Instance;
        var settings = runtime.Settings;
        var line = settings.ShowTeamReplyCaptions && settings.HudMode != AgentSettings.HudOff
            ? runtime.CurrentTeamReplyCaption : null;
        var viewport = label.GetViewportRect().Size;
        var layout = TeamReplyCaption.Bounds(viewport.X, viewport.Y, _hud?.Visible == true);
        if (layout is not { } bounds)
        {
            label.Visible = false;
            if (_teamHudStatus != null) _teamHudStatus.Visible = false;
            return;
        }

        var statusY = bounds.Y;
        var statusShown = false;
        if (_teamHudStatus is { } status && GodotObject.IsInstanceValid(status) && status.IsInsideTree())
        {
            // Same existing panel refresh and per-connection cache. The panel itself polls only
            // when open, so this extends that one poll to a closed panel while the status HUD is on.
            var connection = settings.ShowTeammateStatusHud && settings.HudMode != AgentSettings.HudOff
                ? LocalDualInstanceLauncher.Connection : null;
            if (connection != null)
            {
                runtime.RequestTeammateStatusRefresh();
                var snapshot = connection.CurrentHudStatus(System.Environment.TickCount64);
                var summary = Loc.T("AI 队友") + " · " +
                    (snapshot?.Describe(runtime.CompanionAutoPlay) ?? Loc.T("状态未确认"));
                statusShown = line == null || CompanionHudStatus.FitBoth(bounds.Y, viewport.Y);
                if (statusShown)
                {
                    if (status.Text != summary) status.Text = summary;
                    status.Position = new Vector2(bounds.X, statusY);
                    status.Size = new Vector2(Math.Min(300, bounds.Width), 28);
                }
            }

            status.Visible = statusShown;
        }

        if (line == null) { label.Visible = false; return; }
        if (_drawnTeamReply != line)
        {
            label.Text = Loc.T("AI 队友") + " · " + line;
            _drawnTeamReply = line;
        }
        label.Position = new Vector2(bounds.X, bounds.Y + (statusShown ? 32 : 0));
        label.Size = new Vector2(bounds.Width, bounds.Height);
        label.Visible = true;
    }

    private void RemoveHud()
    {
        _hudLayer?.QueueFree();
        _hudLayer = null;
        _hud = null;
        _teamCaption = null;
        _teamHudStatus = null;
        _drawnTeamReply = null;
        _lastCaptionTick = 0;
    }
}
