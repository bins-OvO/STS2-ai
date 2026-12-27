using System.Globalization;

namespace STS2AIAgent.Multiplayer;

/// <summary>One short-lived view of a confirmed team reply; never an action, queue, or chat history.</summary>
internal sealed record TeamReplyCaption(WeakReference<object> Source, string Line, long AtMs)
{
    public const long LifetimeMs = 6500;
    internal const int MaxTextElements = 64;

    public static TeamReplyCaption? Publish(TeamReplyCaption? previous, object source, string reply, long nowMs)
    {
        // Plain Label, not BBCode. Flatten long model replies to a single bounded line; the full
        // message remains unmodified in the team conversation. Don't bisect emoji or combining marks.
        var line = string.Join(" ", reply.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (line.Length == 0) return previous;
        if (line.Length > MaxTextElements)
        {
            var elements = StringInfo.ParseCombiningCharacters(line);
            if (elements.Length > MaxTextElements) line = line[..elements[MaxTextElements]] + "…";
        }
        if (previous is not null && previous.IsFresh(nowMs) && previous.ForConnection(source) != null
            && string.Equals(previous.Line, line, StringComparison.Ordinal)) return previous;
        return new TeamReplyCaption(new WeakReference<object>(source), line, nowMs);
    }

    public bool IsFresh(long nowMs) => nowMs >= AtMs && nowMs - AtMs < LifetimeMs;

    public string? ForConnection(object? connection) =>
        connection != null && Source.TryGetTarget(out var source) && ReferenceEquals(source, connection) ? Line : null;

    // Under the top game chrome, never over the bottom half where cards are selected. On wider
    // windows the local action banner and team caption fit side by side; otherwise stagger them.
    public static (float X, float Y, float Width, float Height)? Bounds(float width, float height, bool localBanner)
    {
        const float margin = 16, captionHeight = 32;
        if (width < 256 || height < 300) return null;
        var w = Math.Min(440, width - 2 * margin);
        var y = Math.Max(110, height * 0.16f);
        var bannerLeft = Math.Max(12, (width - 680) / 2);
        if (localBanner && margin + w + 8 > bannerLeft) y += 94; // local banner is 86px tall
        return y + captionHeight <= height / 2 ? (margin, y, w, captionHeight) : null;
    }
}
