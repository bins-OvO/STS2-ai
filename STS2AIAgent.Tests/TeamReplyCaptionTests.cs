using System.Globalization;
using STS2AIAgent.Config;
using STS2AIAgent.Multiplayer;

namespace STS2AIAgent.Tests;

internal static class TeamReplyCaptionTests
{
    public static void OnlyTheCurrentCompanionAndOnlyWhileFresh()
    {
        var seat = new object();
        var cue = TeamReplyCaption.Publish(null, seat, "我先挂易伤", 70)!;
        Assert.Equal("我先挂易伤", cue.ForConnection(seat));
        Assert.Null(cue.ForConnection(null));
        Assert.Null(cue.ForConnection(new object()));
        Assert.False(cue.IsFresh(69));
        Assert.True(cue.IsFresh(70));
        Assert.True(cue.IsFresh(70 + TeamReplyCaption.LifetimeMs - 1));
        Assert.False(cue.IsFresh(70 + TeamReplyCaption.LifetimeMs));
    }

    public static void DuplicatesDoNotExtendAndNewRepliesReplace()
    {
        var seat = new object();
        var first = TeamReplyCaption.Publish(null, seat, "一起打右边", 100)!;
        var echo = TeamReplyCaption.Publish(first, seat, "  一起打右边  ", 200);
        Assert.True(ReferenceEquals(first, echo));
        Assert.Equal(100L, echo!.AtMs);
        Assert.True(ReferenceEquals(first, TeamReplyCaption.Publish(first, seat, "   ", 300)));
        var second = TeamReplyCaption.Publish(first, seat, "等你挂完易伤我再打。", 400)!;
        Assert.Equal("等你挂完易伤我再打。", second.Line);
        var retired = TeamReplyCaption.Publish(first, new object(), "一起打右边", 200)!;
        Assert.False(ReferenceEquals(first, retired));
        var later = TeamReplyCaption.Publish(first, seat, "一起打右边", 100 + TeamReplyCaption.LifetimeMs)!;
        Assert.False(ReferenceEquals(first, later));
    }

    public static void CompactWithoutSplittingGraphemes()
    {
        var seat = new object();
        var text = "  打完这张。\r\n \t [b]换你了[/b]！  ";
        Assert.Equal("打完这张。 [b]换你了[/b]！", TeamReplyCaption.Publish(null, seat, text, 1)!.Line);
        Assert.Null(TeamReplyCaption.Publish(null, seat, "\r\n ", 2));
        const string combined = "👩🏽‍🚀";
        var longLine = string.Concat(Enumerable.Repeat(combined, TeamReplyCaption.MaxTextElements));
        Assert.Equal(longLine, TeamReplyCaption.Publish(null, seat, longLine, 3)!.Line);
        var clipped = TeamReplyCaption.Publish(null, seat, longLine + "多一字", 4)!.Line;
        Assert.Equal(longLine + "…", clipped);
        Assert.Equal(TeamReplyCaption.MaxTextElements + 1, new StringInfo(clipped).LengthInTextElements);
    }

    public static void StaysClearOfBannerAndCards()
    {
        foreach (var (width, height) in new[] { (1920, 1080), (1280, 720), (960, 540), (640, 480) })
        {
            foreach (var local in new[] { false, true })
            {
                var rect = TeamReplyCaption.Bounds(width, height, local)!.Value;
                Assert.True(rect.X >= 0 && rect.X + rect.Width <= width);
                Assert.True(rect.Y >= 110 && rect.Y + rect.Height <= height / 2f);
                var bannerX = Math.Max(12, (width - 680) / 2f);
                var bannerY = Math.Max(110, height * 0.16f);
                Assert.True(!local || rect.X + rect.Width < bannerX || rect.Y >= bannerY + 86);
            }
        }
        Assert.Null(TeamReplyCaption.Bounds(240, 720, false));
        Assert.Null(TeamReplyCaption.Bounds(800, 450, true));
        Assert.True(TeamReplyCaption.Bounds(800, 450, false).HasValue);
    }

    public static void DrawsConfirmedReplyWithoutCapturingInput()
    {
        var hud = AgentSourceFixture.Read("STS2AIAgent/Ui/AgentOverlayHost.Hud.cs");
        Assert.Contains("_hudLayer.AddChild(_teamCaption);", hud);
        Assert.Contains("_teamCaption.MouseFilter = Control.MouseFilterEnum.Ignore", hud);
        Assert.Contains("_teamCaption.FocusMode = Control.FocusModeEnum.None", hud);
        Assert.Contains("_captureHidden || _panel?.Visible == true", hud);
        Assert.Contains("settings.ShowTeamReplyCaptions && settings.HudMode != AgentSettings.HudOff", hud);
        Assert.False(hud.Contains("TeamHistory", StringComparison.Ordinal));
        Assert.False(hud.Contains("SendMessage", StringComparison.Ordinal));
        var capture = AgentSourceFixture.Read("STS2AIAgent/Ui/AgentOverlayHost.cs");
        Assert.Contains("_instance._teamCaption.Visible = false", capture);
        Assert.Contains("_instance?._teamCaption?.Visible == true", capture);
        var host = AgentSourceFixture.Read("STS2AIAgent/Agent/AgentRuntime.Team.cs");
        Assert.True(host.IndexOf("await connection.SendMessageAsync", StringComparison.Ordinal)
            < host.IndexOf("TeamReplyCaption.Publish(", StringComparison.Ordinal));
        Assert.True(AgentSettings.CreateDefault().ShowTeamReplyCaptions);
    }
}
