using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace STS2AIAgent.Agent;

/// <summary>Companion flight recorder. No file I/O, callbacks, payload strings or model text in the ring.</summary>
internal sealed class CoopDiagnostics
{
    internal const string Marker = "STS2_COOP_TRACE_V1 ";
    internal const int Capacity = 4096;
    internal static bool Enabled { get; } = Config.InstanceRole.IsCompanion
        && Environment.GetEnvironmentVariable("STS2_COOP_TRACE") != "0";
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly string _session = Guid.NewGuid().ToString("N");
    private readonly long _origin = Stopwatch.GetTimestamp();
    private readonly Queue<Row> _rows = new(Capacity);
    private long _sequence, _nextDecision;

    // Object lifetimes distinguish replays of the very same seed. Never persist the seed, player
    // IDs, or object hashes. A missing binding stays missing, never a shared "unknown" run.
    internal sealed record Scope(long Run, long Battle);
    private sealed record Serial(long Value);
    private static readonly ConditionalWeakTable<object, Serial> Ids = new();
    private static long _nextId;
    private static long Id(object key) => Ids.GetValue(key, static _ => new Serial(Interlocked.Increment(ref _nextId))).Value;
    internal static Scope? Identify(object? run, object? battle) =>
        run == null || battle == null ? null : new Scope(Id(run), Id(battle));

    internal sealed record View(bool settled, int? strength = null, long? enemy = null, int? hp = null,
        int? block = null, bool? alive = null, int? vulnerable = null, int? after_block = null,
        bool? kills = null, string? card = null);
    private sealed record Row(long seq, long us, long? run, long? battle, int? turn, long decision,
        string source, string kind, int? op, string? action, uint? cid, int? target, int? original,
        string? outcome, int? requests, View? view);

    // The clock and sequence are sampled under the same lock. Export serializes a snapshot outside it.
    private void Write(Decision d, string kind, int? op, string? action, uint? cid, int? target,
        int? original, string? outcome, int? requests, View? view)
    {
        lock (_rows)
        {
            if (_rows.Count == Capacity) _rows.Dequeue();
            _rows.Enqueue(new Row(++_sequence, Stopwatch.GetElapsedTime(_origin).Ticks / 10, d.Key?.Run,
                d.Key?.Battle, d.Turn, d.Id, d.Source, kind, op, action, cid, target, original, outcome, requests, view));
        }
    }

    internal string Export(int limit = Capacity)
    {
        Row[] events;
        long last;
        lock (_rows)
        {
            events = _rows.TakeLast(Math.Clamp(limit, 0, Capacity)).ToArray();
            last = _sequence;
        }
        return JsonSerializer.Serialize(new { schema = "sts2-coop-trace-v1", session = _session,
            dropped = last - events.Length, last, events }, Options);
    }

    // A decision is local to this asynchronous flow. Concurrent chat/strategy calls have no
    // ambient decision. The lease callback captures its operation explicitly across GameThread.
    private static readonly AsyncLocal<Decision?> Active = new();
    internal static Decision? Current => Active.Value;

    internal Decision? Begin(ActionableState ready)
    {
        try
        {
            using var doc = JsonDocument.Parse(ready.CompactJson);
            var root = doc.RootElement;
            if (Text(root, "screen") != "COMBAT" && Field(root, "in_combat").ValueKind != JsonValueKind.True)
                return null;
            var d = new Decision(this, ready.TraceScope, Number(root, "turn"), Interlocked.Increment(ref _nextDecision));
            d.Emit("begin", outcome: ready.Actionable ? "ready" : "timeout", view: Project(root, null, null));
            Active.Value = d;
            return d;
        }
        catch (JsonException) { return null; }
    }

    internal sealed class Decision(CoopDiagnostics owner, Scope? key, int? turn, long id) : IDisposable
    {
        private readonly Decision? _previous = Current;
        private int _nextOp;
        internal Scope? Key => key;
        internal int? Turn => turn;
        internal long Id => id;
        internal string Source { get; private set; } = "local";
        internal void Select(string source)
        {
            Source = source is "jev" or "model" ? source : "local";
            Emit("select");
        }
        internal void Emit(string kind, int? op = null, string? action = null, uint? cid = null,
            int? target = null, int? original = null, string? outcome = null, int? requests = null, View? view = null) =>
            owner.Write(this, kind, op, action is null or "play_card" or "end_turn" or "use_potion"
                or "discard_potion" or "confirm_selection" ? action : "other", cid, target, original, outcome, requests, view);

        internal Operation Start(string kind, string? reason = null, string? action = null, uint? cid = null, int? target = null)
        {
            var op = Interlocked.Increment(ref _nextOp);
            Emit(kind, op, action, cid, target, outcome: reason);
            return new Operation(this, op, kind);
        }

        internal void Candidate(PlanStep step, string json)
        {
            View? view = null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (Turn != null && Number(doc.RootElement, "turn") == Turn)
                    view = Project(doc.RootElement, step.CardCid, step.TargetIndex);
            }
            catch (JsonException) { }
            Emit("candidate", action: step.Action, cid: step.CardCid, target: step.TargetIndex, view: view);
        }

        internal void Finish(AgentTurnResult? result, string? interrupted = null)
        {
            // Plan reasons are internal policy codes. Never include Error, Reasoning or a tool argument.
            var stop = result?.PlanStopReason;
            Emit("finish", outcome: interrupted ?? (stop is "completed" or "card_gone" or "card_unplayable"
                or "target_gone" or "tactical_changed" or "illegal_action" or "screen_changed" or "turn_changed"
                or "new_cards" or "took_damage" or "enemies_changed" or "intent_changed" or "pending_choice"
                or "unsettled" or "rejected" or "outcome_unknown" or "canceled" or "player_instruction" or "disabled"
                ? stop : result?.Error != null ? "failed" : result?.ExecutedUnsettled == true ? "unsettled"
                : result?.Acted != null ? "completed" : "no_action"), requests: result?.RequestsSpent);
        }
        public void Dispose() => Active.Value = _previous;
    }

    internal sealed class Operation(Decision decision, int op, string kind) : IDisposable
    {
        private bool _closed, _sent;
        internal void Dispatch(string latest, Scope? scope, uint? cid, int? target)
        {
            // Called only after the final lease checks. Diagnostics must not reject an action.
            View? view = null;
            try
            {
                using var doc = JsonDocument.Parse(latest);
                if (scope != null && scope == decision.Key && decision.Turn != null && Number(doc.RootElement, "turn") == decision.Turn)
                    view = Project(doc.RootElement, cid, target);
            }
            catch (JsonException) { }
            _sent = true;
            decision.Emit("dispatch", op, cid: cid, target: target, outcome: view == null ? "scope_unknown" : "validated", view: view);
        }
        // Stamp the raw bridge return before parsing a potentially large action response.
        internal void Returned() => decision.Emit("returned", op);

        internal void End(string outcome)
        {
            if (_closed) return;
            _closed = true;
            decision.Emit(kind switch { "request" => "response", "wait" => "resume", _ => "receipt" }, op, outcome: outcome);
        }
        public void Dispose()
        {
            if (kind == "attempt" && !_closed)
            {
                // A throw is not a response. In particular do not manufacture a receipt timestamp.
                decision.Emit("aborted", op, outcome: _sent ? "outcome_unknown" : "not_dispatched");
                _closed = true;
            }
            else if (!_closed) End("interrupted");
        }
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static int? Number(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) ? n : null;
    private static bool? Flag(JsonElement obj, string key) =>
        Field(obj, key).ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null };
    private static IEnumerable<JsonElement> Items(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.Array } v ? v.EnumerateArray() : [];
    private static int? Power(JsonElement obj, string key)
    {
        if (Field(obj, "powers").ValueKind != JsonValueKind.Array) return null;
        foreach (var p in Items(obj, "powers"))
        {
            if (p.ValueKind != JsonValueKind.String || p.GetString() is not { } line || !line.StartsWith(key + " ", StringComparison.Ordinal)) continue;
            return int.TryParse(line.Split([' ', ':'], 3)[1], out var value) ? value : null;
        }
        return 0;
    }

    private static View Project(JsonElement root, uint? cid, int? target)
    {
        var combat = Field(root, "combat");
        if (Flag(Field(combat, "action_readiness"), "actions_settled") != true) return new(false);
        var card = Items(combat, "hand").FirstOrDefault(c => cid != null &&
            Field(c, "cid") is { ValueKind: JsonValueKind.Number } n && n.TryGetUInt32(out var id) && id == cid);
        var enemyTarget = target != null && Text(card, "target") is "enemy" or "enemies" or "anyenemy";
        var enemy = enemyTarget ? Items(combat, "enemies").FirstOrDefault(e => Number(e, "i") == target) : default;
        var vs = enemyTarget ? Items(card, "vs").FirstOrDefault(e => Number(e, "enemy") == target) : default;
        var name = Text(card, "card_id");
        return new(true, Power(Field(combat, "player"), "STRENGTH_POWER"),
            Field(enemy, "instance_id") is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var instance) ? instance : null,
            int.TryParse(Text(enemy, "hp")?.Split('/')[0], out var hp) ? hp : null,
            Number(enemy, "block"), Flag(enemy, "alive"), Power(enemy, "VULNERABLE_POWER"),
            Number(vs, "after_block"), Flag(vs, "kills"), name switch
            {
                "BASH" or "INFLAME" => name,
                _ when name?.StartsWith("STRIKE_", StringComparison.Ordinal) == true => "STRIKE",
                _ when name?.StartsWith("DEFEND_", StringComparison.Ordinal) == true => "DEFEND",
                _ => cid == null ? null : "other"
            });
    }
}
