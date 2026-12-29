using System.Text.Json;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;

namespace STS2AIAgent.Tests;

internal static partial class AgentLoopTests
{
    private static JsonElement[] TraceRows(CoopDiagnostics trace) =>
        JsonSerializer.Deserialize<JsonElement>(trace.Export()).GetProperty("events").EnumerateArray().ToArray();
    private static string? EventKind(JsonElement row) => row.GetProperty("kind").GetString();

    public static async Task Trace_JevWaitAndTarget()
    {
        var trace = new CoopDiagnostics();
        var bridge = PlanBridge();
        bridge.Scope = CoopDiagnostics.Identify(new object(), new object());
        bridge.CompactStateJson = CoopFrame([11]);
        var jev = new CoopJevClient();
        var model = PlanModel(Hit);
        var loop = FastLoop(bridge, jev, model, diagnostics: trace);
        await loop.PlayOnceAsync(CancellationToken.None, reportPhase: phase =>
        {
            if (phase == PlayPhases.WaitingForGame && jev.Calls == 1)
                bridge.CompactStateJson = CoopFrame([11], vulnerable: 1);
        });
        Assert.Equal(1, jev.Calls);
        Assert.Equal(0, model.Requests.Count);
        Assert.Equal(3, bridge.ActionSnapshotReads);
        var rows = TraceRows(trace);
        JsonElement One(string kind) => rows.Single(r => EventKind(r) == kind);
        Assert.Equal("jev", One("request").GetProperty("source").GetString());
        Assert.Equal(One("request").GetProperty("op").GetInt32(), One("response").GetProperty("op").GetInt32());
        Assert.True(One("resume").GetProperty("us").GetInt64() > One("wait").GetProperty("us").GetInt64());
        Assert.Equal("vulnerable", One("adjust").GetProperty("outcome").GetString());
        var sent = One("dispatch");
        Assert.Equal(11, sent.GetProperty("cid").GetInt32());
        Assert.Equal(1, sent.GetProperty("target").GetInt32());
        Assert.Equal(102, sent.GetProperty("view").GetProperty("enemy").GetInt32());
        Assert.Equal(2, sent.GetProperty("view").GetProperty("vulnerable").GetInt32());
        Assert.Equal(9, sent.GetProperty("view").GetProperty("after_block").GetInt32());
        Assert.Equal(sent.GetProperty("op").GetInt32(), One("receipt").GetProperty("op").GetInt32());
        Assert.Equal(1, One("finish").GetProperty("requests").GetInt32());
        Assert.Null(CoopDiagnostics.Current);
        // This synthetic fixture is also replayable by the offline CLI.
        Console.WriteLine(CoopDiagnostics.Marker + trace.Export());
    }

    public static async Task Trace_ModelAndLocal()
    {
        var trace = new CoopDiagnostics();
        var bridge = PlanBridge(CoopFrame([11], strength: true), CoopFrame([]));
        bridge.Scope = new(10, 20);
        bridge.CompactStateJson = CoopFrame([11, 14]).Replace("peer", "private-player");
        var model = PlanModel("""{"action":"play_card","card_cid":11,"target_index":0,"reason":"Bearer private-secret","then":[{"action":"play_card","card_cid":14}]}""");
        var settings = AgentSettings.CreateDefault();
        settings.AutopilotEnabled = false;
        var loop = new AgentLoop(bridge, model, () => settings, teamContext: () => "private-chat") { Diagnostics = trace };
        await loop.PlayOnceAsync(CancellationToken.None);
        var rows = TraceRows(trace);
        Assert.False(trace.Export().Contains("private-"));
        Assert.Equal(2, rows.Where(r => EventKind(r) == "dispatch").Select(r => r.GetProperty("op").GetInt32()).Distinct().Count());
        Assert.Equal(1, rows.Count(r => EventKind(r) == "request"));
        Assert.Equal(2, rows.Count(r => EventKind(r) == "wait" && r.GetProperty("outcome").GetString() == "settle"));
        Assert.Equal(2, rows.Last(r => EventKind(r) == "receipt").GetProperty("step").GetInt32());
        Assert.Equal("model", rows.Single(r => EventKind(r) == "request").GetProperty("source").GetString());
        Assert.Equal(2, rows.Last(r => EventKind(r) == "dispatch").GetProperty("view").GetProperty("strength").GetInt32());
        settings.AutopilotEnabled = true;
        bridge.ActResultJson = """{"action":"end_turn","status":"completed","stable":true}""";
        await loop.PlayOnceAsync(CancellationToken.None);
        Assert.Equal("local", TraceRows(trace).Last(r => EventKind(r) == "dispatch").GetProperty("source").GetString());
        Assert.Equal(0, TraceRows(trace).Last().GetProperty("requests").GetInt32());
    }

    public static async Task Trace_GuardAndDedup()
    {
        var trace = new CoopDiagnostics();
        var bridge = PlanBridge();
        bridge.Scope = new(1, 1);
        bridge.CompactStateJson = CoopFrame([11], ended: true);
        bridge.AtDispatchStateJson = bridge.CompactStateJson.Replace("101", "999");
        var loop = FastLoop(bridge, new CoopJevClient(), PlanModel(Hit), diagnostics: trace);
        await loop.PlayOnceAsync(CancellationToken.None);
        Assert.False(TraceRows(trace).Any(r => EventKind(r) == "dispatch"));
        Assert.Equal("target_gone", TraceRows(trace).Last().GetProperty("outcome").GetString());
        Assert.Equal(999, TraceRows(trace).Single(r => EventKind(r) == "guard").GetProperty("view").GetProperty("enemy").GetInt32());
        bridge.AtDispatchStateJson = null;
        bridge.ActResultJson = """{"action":"play_card","status":"pending","stable":false,"message":"private-detail"}""";
        await loop.PlayOnceAsync(CancellationToken.None);
        await loop.PlayOnceAsync(CancellationToken.None);
        Assert.Equal(1, bridge.ActCalls);
        Assert.Equal(1, TraceRows(trace).Count(r => EventKind(r) == "dedup"));
        Assert.Equal(1, TraceRows(trace).Count(r => EventKind(r) == "dispatch"));
        Assert.False(trace.Export().Contains("private-detail"));
    }

    public static async Task Trace_ConcurrentScopes()
    {
        var trace = new CoopDiagnostics();
        var run = new object();
        var fight = new object();
        var scope = CoopDiagnostics.Identify(run, fight)!;
        Assert.Equal(scope, CoopDiagnostics.Identify(run, fight));
        Assert.True(scope.Run != CoopDiagnostics.Identify(new object(), fight)!.Run);
        Assert.True(scope.Battle != CoopDiagnostics.Identify(run, new object())!.Battle);
        Assert.Null(CoopDiagnostics.Identify(null, fight));
        var frame = CoopFrame([11], settled: false);
        await Task.WhenAll(Enumerable.Range(1, 8).Select(async n =>
        {
            using var d = trace.Begin(new(true, frame, new(n, n)))!;
            await Task.Yield();
            Assert.True(ReferenceEquals(d, CoopDiagnostics.Current));
            d.Emit("instruction");
            d.Finish(new AgentTurnResult { Error = "private-err", PlanStopReason = "private-text" });
        }));
        var rows = TraceRows(trace);
        Assert.Equal(8, rows.GroupBy(r => r.GetProperty("decision").GetInt64())
            .Count(g => g.Select(r => r.GetProperty("run").GetInt32()).Distinct().Count() == 1));
        Assert.False(trace.Export().Contains("private-"));
        Assert.False(trace.Export().Contains("strength"));
        using var fill = trace.Begin(new(true, frame, scope))!;
        for (var i = 0; i < CoopDiagnostics.Capacity; i++) fill.Emit("instruction");
        Assert.Equal(CoopDiagnostics.Capacity, TraceRows(trace).Length);
        var clipped = JsonSerializer.Deserialize<JsonElement>(trace.Export(128));
        Assert.Equal(128, clipped.GetProperty("events").GetArrayLength());
        Assert.Equal(clipped.GetProperty("last").GetInt64() - 128, clipped.GetProperty("dropped").GetInt64());
    }
}
