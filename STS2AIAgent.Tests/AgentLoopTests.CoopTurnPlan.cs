using System.Diagnostics;
using System.Text.Json;
using STS2AIAgent.Agent;
using STS2AIAgent.Config;
using STS2AIAgent.Llm;
using STS2AIAgent.Multiplayer;

namespace STS2AIAgent.Tests;

internal static partial class AgentLoopTests
{
    private const string Hit = """{"action":"play_card","card_cid":11,"target_index":0}""";
    private const string TwoHits = """{"action":"play_card","card_cid":11,"target_index":0,"then":[{"action":"play_card","card_cid":15,"target_index":0}]}""";

    // Compact public facts only. Enemy 1 and enemy 0 deliberately share a model id.
    private static string CoopFrame(int[] hand, bool ended = false, int? vulnerable = null, bool strength = false,
        int? dead = null, int? kill = null, int turn = 1, bool connected = true, bool settled = true,
        bool reserve = false, bool unknown = false, int energy = 3, bool ally = false)
    {
        var enemies = new[] { 0, 1 };
        return JsonSerializer.Serialize(new
        {
            screen = "COMBAT", in_combat = true, turn, available_actions = new[] { "play_card", "end_turn" },
            combat = new
            {
                action_readiness = new { can_use_combat_actions = settled, actions_settled = settled, local_ready_to_end_turn = false },
                player = new { hp = "40/80", energy, powers = strength ? new[] { "STRENGTH_POWER 2: 力量" } : [] },
                players = new[]
                {
                    new { player_id = "me", slot_index = 0, is_local = true, is_alive = true, is_connected = true, energy, ready_to_end_turn = false },
                    new { player_id = "peer", slot_index = 1, is_local = false, is_alive = true, is_connected = connected, energy = 2, ready_to_end_turn = ended }
                },
                hand = hand.Select((cid, i) => new
                {
                    i, cid, playable = true, energy_cost = cid == 13 ? 2 : 1, star_cost = 0, mods = Array.Empty<string>(),
                    card_id = cid switch { 12 => "DEFEND_IRONCLAD", 13 => "BASH", 14 => "INFLAME", _ => "STRIKE_IRONCLAD" },
                    target = cid is 12 or 14 ? null : ally ? "player" : "enemies",
                    targets = cid is 12 or 14 ? [] : enemies.Where(e => e != dead).ToArray(),
                    vs = enemies.Where(e => e != dead).Select(enemy => new
                    {
                        enemy, after_block = vulnerable == enemy ? 9 : strength ? 8 : 6,
                        kills = unknown ? (bool?)null : enemy == kill
                    })
                }),
                enemies = enemies.Select(i => new
                {
                    i, enemy_id = "TWIN", instance_id = 101 + i, alive = i != dead, hittable = i != dead,
                    powers = i == vulnerable ? new[] { "VULNERABLE_POWER 2 [debuff]: 易伤" } : []
                }),
                threat = new { lethal = false, kill_options = new[] { new { enemy = 0, killable = reserve, cids = new[] { 11, 15 } } } }
            }
        });
    }

    private static async Task<AgentTurnResult> PlayCoop(FakeBridge bridge, string args, string scenario,
        bool companion = true, bool replyJson = false, bool autopilot = false, Func<string, TeamIntent?>? focus = null)
    {
        var settings = AgentSettings.CreateDefault();
        settings.AutopilotEnabled = autopilot;
        settings.SpectatorHighlightMs = 0;
        var model = replyJson ? new ScriptedClientFactory([new LlmCompletion { Content = args }]) : PlanModel(args);
        var clock = new Stopwatch();
        var dispatchMs = new List<double>();
        model.OnRequest = clock.Restart;
        bridge.OnDispatch = () => dispatchMs.Add(clock.Elapsed.TotalMilliseconds);
        var loop = new AgentLoop(bridge, model, () => settings, teamContext: companion ? () => null : null) { TeamFocus = focus };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = await loop.PlayOnceAsync(timeout.Token);
        Assert.Equal(1, model.Requests.Count, scenario);
        Assert.Equal(1, result.RequestsSpent, scenario);
        Console.WriteLine($"  {scenario} requests={result.RequestsSpent} dispatch_ms=[{string.Join(",", dispatchMs.Select(ms => ms.ToString("F1")))}] waits={bridge.WaitCalls}");
        return result;
    }

    public static async Task Coop_SetupBeforeStrike()
    {
        foreach (var setup in new[] { 14, 13 })
        {
            var afterSetup = CoopFrame([11], strength: setup == 14, vulnerable: setup == 13 ? 0 : null);
            var bridge = PlanBridge(afterSetup, CoopFrame([]));
            bridge.CompactStateJson = CoopFrame([11, setup]);
            var args = setup == 14
                ? """{"action":"play_card","card_index":0,"target_index":0,"then":[{"action":"play_card","card_cid":14}]}"""
                : """{"action":"play_card","card_cid":11,"target_index":0,"then":[{"action":"play_card","card_cid":13,"target_index":0}]}""";
            var result = await PlayCoop(bridge, args, setup == 14 ? "self-strength" : "bash", replyJson: setup == 13);
            Assert.Equal(TurnPlanStopReasons.Completed, result.PlanStopReason);
            Assert.Equal(2, bridge.ActCalls);
            Assert.Equal(1, bridge.ActLog[0].Card);
            Assert.Equal(("play_card", (int?)0, (int?)0), bridge.ActLog[1]);
            Assert.Equal(3, bridge.WaitCalls, "Setup and the buffed hit have no speculative hold.");
        }
    }

    public static async Task Coop_HumanBuffAndIndependentBlock()
    {
        var bridge = PlanBridge(CoopFrame([11]), CoopFrame([]));
        bridge.CompactStateJson = CoopFrame([11, 12]);
        bridge.OnWait = n =>
        {
            if (n == 3) Assert.Equal(1, bridge.ActCalls, "Block must not wait for the human.");
            if (n == 4) bridge.CompactStateJson = CoopFrame([11], vulnerable: 1);
        };
        var result = await PlayCoop(bridge,
            """{"action":"play_card","card_cid":11,"target_index":0,"then":[{"action":"play_card","card_cid":12}]}""",
            "block-then-human-vulnerable");
        Assert.Equal(TurnPlanStopReasons.Completed, result.PlanStopReason);
        Assert.Equal(2, bridge.ActCalls);
        Assert.Equal(("play_card", (int?)1, (int?)null), bridge.ActLog[0]);
        Assert.Equal(("play_card", (int?)0, (int?)1), bridge.ActLog[1]);
        Assert.Equal(4, bridge.WaitCalls);

        var buff = PlanBridge();
        buff.CompactStateJson = CoopFrame([11]);
        buff.OnWait = n => { if (n == 3) buff.CompactStateJson = CoopFrame([11], strength: true); };
        await PlayCoop(buff, Hit, "human-strength");
        Assert.Equal(1, buff.ActCalls);
        Assert.Equal(3, buff.WaitCalls);
    }

    public static async Task Coop_HoldBoundAndEarlyRelease()
    {
        var timeout = PlanBridge(CoopFrame([15]), CoopFrame([]));
        timeout.CompactStateJson = CoopFrame([11, 15]);
        await PlayCoop(timeout, TwoHits, "no-buff-two-strikes");
        Assert.Equal(2, timeout.ActCalls);
        Assert.True(timeout.WaitCalls > 3 && timeout.WaitCalls <= 3 + CoopTurnPlan.MaxPolls, "One budget for the plan.");

        var ended = PlanBridge();
        ended.CompactStateJson = CoopFrame([11]);
        ended.OnWait = n => { if (n == 3) ended.CompactStateJson = CoopFrame([11], ended: true); };
        await PlayCoop(ended, Hit, "human-ended");
        Assert.Equal(3, ended.WaitCalls);
        Assert.Equal(1, ended.ActCalls);

        var offline = PlanBridge();
        offline.CompactStateJson = CoopFrame([11], connected: false);
        await PlayCoop(offline, Hit, "disconnected");
        Assert.Equal(2, offline.WaitCalls);
        Assert.Equal(1, offline.ActCalls);
    }

    public static async Task Coop_LethalAndFocus()
    {
        foreach (var (frame, target, label) in new[]
        {
            (CoopFrame([11], kill: 1, vulnerable: 0), 1, "lethal"),
            (CoopFrame([11], kill: 0, vulnerable: 1), 0, "stay-lethal"),
            (CoopFrame([11], vulnerable: 1, unknown: true), 0, "unknown-preview"),
            (CoopFrame([11, 15], vulnerable: 1, reserve: true), 0, "reserved-kill")
        })
        {
            var bridge = PlanBridge();
            bridge.CompactStateJson = frame;
            await PlayCoop(bridge, Hit, label);
            Assert.Equal(target, bridge.ActLog.Single().Target);
            Assert.Equal(2, bridge.WaitCalls);
        }
    }

    public static async Task Coop_RedirectEvidence()
    {
        var better = CoopFrame([11], ended: true, vulnerable: 1);
        var lethal = CoopFrame([11], ended: true, kill: 1);
        foreach (var (start, latest, scenario) in new[]
        {
            (better, better.Replace("VULNERABLE_POWER", "REMOVED"), "changed-power"),
            (better, better.Replace("\"after_block\":9", "\"after_block\":4"), "changed-block"),
            (better, better.Replace("101", "103"), "changed-original-id"),
            (lethal, CoopFrame([11], ended: true), "changed-lethal"),
            (lethal, lethal.Replace("\"kills\":true", "\"kills\":null"), "changed-unknown"),
            (lethal, better, "changed-reason")
        })
        {
            var bridge = PlanBridge();
            bridge.CompactStateJson = start;
            bridge.AtDispatchStateJson = latest;
            var result = await PlayCoop(bridge, Hit, scenario);
            Assert.Equal(TurnPlanStopReasons.TacticalChanged, result.PlanStopReason, scenario);
            Assert.Equal(0, bridge.ActCalls, scenario);
        }

        foreach (var signal in new[] { TeamIntent.ForFocusFire(1), TeamIntent.ForTargetAnnounce(0) })
        {
            var team = new TeamConversation();
            var scope = TeamConversation.CombatScopeFromStateJson(lethal);
            team.Receive(team.Version, scope, "assignment", signal, lethal);
            var early = PlanBridge();
            early.CompactStateJson = lethal;
            await PlayCoop(early, Hit, "priority-" + signal.type, focus: team.FocusForFrame);
            Assert.Equal(0, early.ActLog.Single().Target);

            var late = PlanBridge();
            late.CompactStateJson = better;
            late.AtDispatchStateJson = better + " ";
            var result = await PlayCoop(late, Hit, "changed-" + signal.type,
                focus: state => state == late.AtDispatchStateJson ? team.FocusForFrame(state) : null);
            Assert.Equal(TurnPlanStopReasons.TacticalChanged, result.PlanStopReason);
            Assert.Equal(0, late.ActCalls);
            team.ObserveCombatScope("next");
            Assert.Null(team.FocusForFrame(lethal));
        }
    }

    public static async Task Coop_RecheckAtWaitAndDispatch()
    {
        var dead = PlanBridge();
        dead.CompactStateJson = CoopFrame([11]);
        dead.OnWait = n => { if (n == 3) dead.CompactStateJson = CoopFrame([11], dead: 0, kill: 1); };
        Assert.Equal(TurnPlanStopReasons.TargetGone, (await PlayCoop(dead, Hit, "died-during-hold")).PlanStopReason);
        Assert.Equal(0, dead.ActCalls);

        foreach (var (frame, reason) in new[]
        {
            (CoopFrame([11], dead: 1), TurnPlanStopReasons.TargetGone),
            (CoopFrame([11], turn: 2), TurnPlanStopReasons.TurnChanged),
            (CoopFrame([11], settled: false), TurnPlanStopReasons.Unsettled)
        })
        {
            var race = PlanBridge();
            race.CompactStateJson = CoopFrame([11], vulnerable: 1);
            race.AtDispatchStateJson = frame;
            Assert.Equal(reason, (await PlayCoop(race, Hit, "dispatch-" + reason)).PlanStopReason);
            Assert.Equal(0, race.ActCalls);
        }

        var tail = PlanBridge(CoopFrame([], turn: 2));
        tail.CompactStateJson = CoopFrame([11], ended: true);
        Assert.Equal(TurnPlanStopReasons.TurnChanged, (await PlayCoop(tail, Hit, "stale-tail", autopilot: true)).PlanStopReason);
        Assert.Equal(1, tail.ActCalls);
    }

    public static async Task Coop_BindLiveTargets()
    {
        var ids = new Game.CombatInstanceIds();
        var creature = new string('a', 3);
        var twin = new string('a', 3);
        Assert.Equal(ids.For(creature), ids.For(creature));
        Assert.True(ids.For(creature) != ids.For(twin), "Even value-equal creatures need distinct IDs.");

        const string allyHit = """{"action":"play_card","card_cid":11,"target_index":1}""";
        const string implicitHit = """{"action":"play_card","card_cid":11}""";
        var original = CoopFrame([11], ended: true);
        var ally = CoopFrame([11], ended: true, ally: true, unknown: true);
        var swapped = original.Replace("101", "103").Replace("102", "101").Replace("103", "102");
        foreach (var (start, latest, args, scenario) in new[]
        {
            (original, swapped, Hit, "twin-swapped"),
            (original.Replace("instance_id", "missing"), original, Hit, "missing-at-planning"),
            (CoopFrame([11], ended: true, dead: 1), CoopFrame([11], ended: true, dead: 1).Replace("101", "999"),
                implicitHit, "implicit-twin-replaced"),
            (original, original.Replace("101", "999"), Hit, "twin-respawned"),
            (original, original.Replace("instance_id", "missing"), Hit, "missing-instance-id"),
            (original, original.Replace("101", "102"), Hit, "ambiguous-instance-id"),
            (ally, ally.Replace("peer", "different"), allyHit, "ally-replaced"),
            (ally, ally.Replace("player_id", "unknown"), allyHit, "ally-id-missing"),
            (CoopFrame([11], kill: 1), original.Replace("102", "199"), Hit, "promoted-lethal-replaced")
        })
        {
            var bridge = PlanBridge();
            bridge.CompactStateJson = start;
            bridge.AtDispatchStateJson = latest;
            var result = await PlayCoop(bridge, args, scenario);
            Assert.Equal(TurnPlanStopReasons.TargetGone, result.PlanStopReason, scenario);
            Assert.Equal(0, bridge.ActCalls, scenario);
        }

        var survivor = PlanBridge();
        survivor.CompactStateJson = original;
        survivor.OnWait = n => { if (n == 2) survivor.CompactStateJson = CoopFrame([11], ended: true, dead: 1); };
        Assert.Equal(TurnPlanStopReasons.TargetGone, (await PlayCoop(survivor, implicitHit, "newly-unique-survivor")).PlanStopReason);
        Assert.Equal(0, survivor.ActCalls);
        var hold = PlanBridge();
        hold.CompactStateJson = CoopFrame([11]);
        hold.OnWait = n => { if (n == 3) hold.CompactStateJson = swapped; };
        Assert.Equal(TurnPlanStopReasons.TargetGone, (await PlayCoop(hold, Hit, "twin-moved-during-hold")).PlanStopReason);
        Assert.Equal(0, hold.ActCalls);
        var tail = PlanBridge(CoopFrame([15], ended: true).Replace("101", "199"));
        tail.CompactStateJson = CoopFrame([11, 15], ended: true);
        Assert.Equal(TurnPlanStopReasons.TargetGone, (await PlayCoop(tail, TwoHits, "twin-moved-between-cards")).PlanStopReason);
        Assert.Equal(1, tail.ActCalls);

        var unchanged = PlanBridge();
        unchanged.CompactStateJson = ally;
        await PlayCoop(unchanged, allyHit, "same-ally");
        Assert.Equal(1, unchanged.ActLog.Single().Target);
    }

    public static async Task Coop_NoReplay()
    {
        var repeat = PlanBridge();
        repeat.CompactStateJson = CoopFrame([11], strength: true);
        var result = await PlayCoop(repeat, TwoHits.Replace("15", "11"), "duplicate-after-stale-frame");
        Assert.Equal(1, repeat.ActCalls, "A repeated cid in an unchanged, late frame must not replay.");
        Assert.Equal(TurnPlanStopReasons.CardGone, result.PlanStopReason);

        foreach (var (receipt, reason) in new[]
        {
            ("""{"action":"play_card","status":"pending","stable":false}""", TurnPlanStopReasons.Unsettled),
            ("""{"action":"play_card","status":"unknown"}""", TurnPlanStopReasons.OutcomeUnknown)
        })
        {
            var pending = PlanBridge(CoopFrame([15], strength: true));
            pending.CompactStateJson = CoopFrame([11, 15], strength: true);
            pending.ActResultJson = receipt;
            var stopped = await PlayCoop(pending, TwoHits, "stop-" + reason);
            Assert.Equal(1, pending.ActCalls);
            Assert.Equal(reason, stopped.PlanStopReason);
            Assert.True(stopped.ExecutedUnsettled);
        }
    }

    public static async Task Coop_ReplansRememberUnconfirmedCards()
    {
        var bridge = PlanBridge();
        bridge.CompactStateJson = CoopFrame([11], ended: true);
        bridge.ActResultJson = """{"action":"play_card","status":"pending","stable":false}""";
        var model = new ScriptedClientFactory(Enumerable.Repeat(new LlmCompletion { Content = Hit }, 3));
        var settings = AgentSettings.CreateDefault();
        settings.AutopilotEnabled = false;
        var loop = new AgentLoop(bridge, model, () => settings, teamContext: () => null);
        var accepted = await loop.PlayOnceAsync(CancellationToken.None);
        Assert.True(accepted.ExecutedUnsettled);
        Assert.Equal(1, bridge.ActCalls);

        // An unchanged hand and a late duplicate decision do not prove that the game rejected the first card.
        bridge.ActResultJson = """{"action":"play_card","status":"completed","stable":true}""";
        var duplicate = await loop.PlayOnceAsync(CancellationToken.None);
        Assert.Equal(TurnPlanStopReasons.OutcomeUnknown, duplicate.PlanStopReason);
        Assert.Equal(1, bridge.ActCalls);

        bridge.CompactStateJson = CoopFrame([11], ended: true, turn: 2);
        var next = await loop.PlayOnceAsync(CancellationToken.None);
        Assert.Equal(TurnPlanStopReasons.Completed, next.PlanStopReason);
        Assert.Equal(2, bridge.ActCalls, "A genuine next turn can play the same card again.");
    }

    public static async Task Coop_InterruptsAndCostBoundaries()
    {
        var bridge = PlanBridge();
        bridge.CompactStateJson = CoopFrame([11]);
        var model = PlanModel(Hit);
        var guidance = false;
        bridge.OnWait = n => guidance = n >= 3;
        var loop = new AgentLoop(bridge, model, AgentSettings.CreateDefault, teamContext: () => null,
            peekPlayInstruction: _ => guidance ? ("stop", "defend instead") : null);
        var stop = await loop.PlayOnceAsync(CancellationToken.None);
        Assert.Equal(TurnPlanStopReasons.PlayerInstruction, stop.PlanStopReason);
        Assert.Equal(0, bridge.ActCalls);
        Assert.Equal(1, model.Requests.Count);

        var costly = PlanBridge(CoopFrame([], ended: true, energy: 0));
        costly.CompactStateJson = CoopFrame([11, 14], ended: true, energy: 1);
        var result = await PlayCoop(costly,
            """{"action":"play_card","card_cid":11,"target_index":0,"then":[{"action":"play_card","card_cid":14}]}""",
            "no-energy-for-setup");
        Assert.Equal(0, costly.ActLog.Single().Card);
        Assert.Equal(TurnPlanStopReasons.CardGone, result.PlanStopReason);

        var canceled = PlanBridge();
        canceled.CompactStateJson = CoopFrame([11]);
        using var source = new CancellationTokenSource();
        var one = PlanModel(Hit);
        try
        {
            await new AgentLoop(canceled, one, AgentSettings.CreateDefault, teamContext: () => null)
                .PlayOnceAsync(source.Token, reportPhase: phase =>
                {
                    if (phase == PlayPhases.WaitingForGame && one.Requests.Count != 0) source.Cancel();
                });
            throw new Exception("The support wait ignored cancellation.");
        }
        catch (AgentTurnCanceledException ex)
        {
            Assert.Equal(1, ex.Receipt.RequestsSpent);
            Assert.Equal(TurnPlanStopReasons.Canceled, ex.Receipt.PlanStopReason);
            Assert.Equal(0, canceled.ActCalls);
        }
    }

    public static async Task Coop_OriginalPathUnaffected()
    {
        var ordinary = PlanBridge(CoopFrame([15], vulnerable: 1), CoopFrame([]));
        ordinary.CompactStateJson = CoopFrame([11, 15], vulnerable: 1);
        var result = await PlayCoop(ordinary, TwoHits, "uncoordinated-baseline", companion: false);
        Assert.Equal(TurnPlanStopReasons.Completed, result.PlanStopReason);
        Assert.Equal(2, ordinary.WaitCalls);
        Assert.True(ordinary.ActLog.All(a => a.Target == 0));

        var solo = PlanBridge();
        await PlayCoop(solo, Hit, "solo-no-party");
        Assert.Equal(1, solo.ActCalls);
        Assert.Equal(1, solo.WaitCalls);
    }
}
