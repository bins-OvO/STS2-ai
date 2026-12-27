using System.Runtime.CompilerServices;

namespace STS2AIAgent.Game;

/// <summary>
/// Opaque, process-local IDs for the live creature references in a companion's combat snapshots.
/// Neither species nor a mutable list position identifies a creature. A weak key lets a retired
/// creature be collected without ever assigning its number to a newly spawned twin.
/// </summary>
internal sealed class CombatInstanceIds
{
    private sealed record Entry(long Id);
    private readonly ConditionalWeakTable<object, Entry> _ids = new();
    private long _next;

    public long For(object creature) =>
        _ids.GetValue(creature, _ => new Entry(Interlocked.Increment(ref _next))).Id;
}
