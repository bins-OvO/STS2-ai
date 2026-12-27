namespace STS2AIAgent.Multiplayer;

/// <summary>
/// One ordinary conversation and at most one urgent signal. Only the latest send may publish
/// its reply or error on the host. A slow reply cannot overwrite a newer tactical caption.
/// </summary>
internal sealed class TeamOutbox
{
    internal sealed record Ticket(long StartedAtMs);
    private readonly object _gate = new();
    private Ticket? _chat;
    private Ticket? _signal;
    private Ticket? _latest;

    public bool Pending { get { lock (_gate) return _chat != null || _signal != null; } }
    public bool SignalPending { get { lock (_gate) return _signal != null; } }
    public long? StartedAtMs { get { lock (_gate) return _latest?.StartedAtMs; } }

    public Ticket? Begin(bool signal, long now)
    {
        lock (_gate)
        {
            if (_signal != null || (!signal && _chat != null)) return null;
            var ticket = new Ticket(now);
            if (signal) _signal = ticket;
            else _chat = ticket;
            return _latest = ticket;
        }
    }

    public void Finish(Ticket ticket, Action? publish = null)
    {
        lock (_gate)
        {
            if (ReferenceEquals(ticket, _chat)) _chat = null;
            if (ReferenceEquals(ticket, _signal)) _signal = null;
            if (!ReferenceEquals(ticket, _latest)) return;
            _latest = null;
            publish?.Invoke();
        }
    }
}
