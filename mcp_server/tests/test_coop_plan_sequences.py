"""Exercise the real MCP whole-plan entry point against controlled compact frames.

The plan is given, not selected by an AI. These tests catch stale second actions and
transport regressions in external takeover; they do not prove the in-game planner
recognizes a particular buff, or that two game processes synchronize.
"""
from copy import deepcopy
import unittest
from unittest.mock import patch

from sts2_mcp.play_tools import execute_plan_act


def frame(first_card="INFLAME", party=True):
    players = [{"slot_index": 0, "is_local": True, "is_alive": True, "current_hp": 31, "max_hp": 50}]
    if party:
        players.append({"slot_index": 1, "is_local": False, "is_alive": True, "current_hp": 20, "max_hp": 50})
    return {"screen": "COMBAT", "turn": 4, "available_actions": ["play_card", "end_turn"],
            "run": {"players": players},
            "combat": {"action_readiness": {"can_use_combat_actions": True},
                       "players": players, "player": {"hp": "31/50", "powers": []},
                       "hand": [{"i": 0, "cid": 20, "card_id": first_card, "playable": True, "targets": []},
                                {"i": 1, "cid": 31, "card_id": "STRIKE", "playable": True, "target": "enemy", "targets": [0, 1]}],
                       "enemies": [{"i": i, "enemy_id": name, "alive": True, "hittable": True, "powers": []}
                                   for i, name in enumerate(("fixture-A", "fixture-B"))]}}


class FrameBridge:
    """No game, external service, network, clock waits, or model calls."""
    def __init__(self, first_card, mutate, party=True, closed_reads=1):
        self.state = frame(first_card, party)
        self.mutate, self.closed_reads = mutate, closed_reads
        self.reads_since_first = self.open_reads = 0
        self.dispatched = []

    def get_state(self):
        if len(self.dispatched) == 1:
            self.reads_since_first += 1
            if self.reads_since_first <= self.closed_reads:
                busy = deepcopy(self.state)
                busy["available_actions"] = []
                busy["combat"]["action_readiness"]["can_use_combat_actions"] = False
                return busy
            if not self.open_reads:
                self.mutate(self.state)
            self.open_reads += 1
        return deepcopy(self.state)

    def execute_action(self, action, **kwargs):
        self.dispatched.append((action, kwargs["card_cid"], kwargs["card_index"], kwargs["target_index"],
                                tuple(self.state["combat"]["player"]["powers"]),
                                tuple(self.state["combat"]["enemies"][0]["powers"])))
        if len(self.dispatched) == 1:
            self.state["combat"]["hand"].pop(0)
            self.state["combat"]["hand"][0]["i"] = 0  # index moved; cid did not
        return {"action": action, "status": "completed", "stable": True}

    def play(self, *, follow_cid=31):
        with patch("sts2_mcp.play_tools.time.sleep") as sleep:
            plan = execute_plan_act(self, "guided", "play_card", card_cid=20,
                                    then=[{"action": "play_card", "card_cid": follow_cid, "target_index": 0}])
        return plan["plan"]["stop_reason"], sleep.call_count


class CoopPlanSequenceTests(unittest.TestCase):
    def test_ai_own_buff_resolves_before_own_attack(self):
        bridge = FrameBridge("INFLAME", lambda s: s["combat"]["player"]["powers"].append("STRENGTH_POWER 2"))
        self.assertEqual(bridge.play(), ("completed", 1))
        self.assertEqual([call[1:4] for call in bridge.dispatched], [(20, 0, None), (31, 0, 0)])
        self.assertEqual(bridge.dispatched[1][4], ("STRENGTH_POWER 2",))

    def test_human_debuff_during_ai_block_then_attack(self):
        bridge = FrameBridge("DEFEND", lambda s: s["combat"]["enemies"][0]["powers"].append("VULNERABLE_POWER 2"),
                             closed_reads=2)
        self.assertEqual(bridge.play(), ("completed", 2))
        self.assertEqual(bridge.dispatched[0][5], ())
        self.assertEqual(bridge.dispatched[1][5], ("VULNERABLE_POWER 2",))

    def test_no_human_buff_does_not_create_an_extra_wait_for_an_already_legal_action(self):
        # The selection layer decides whether to wait. The external executor alone must
        # never assume a hidden card or require a forced player hint to resolve a given plan.
        bridge = FrameBridge("DEFEND", lambda s: None, closed_reads=0)
        self.assertEqual(bridge.play(), ("completed", 0))
        self.assertEqual([call[1] for call in bridge.dispatched], [20, 31])

    def test_dead_target_is_never_replaced_silently(self):
        def kill(s):
            s["combat"]["enemies"][0]["alive"] = False
            s["combat"]["enemies"][0]["hittable"] = False
            s["combat"]["hand"][0]["targets"] = [1]
        bridge = FrameBridge("DEFEND", kill)
        self.assertEqual(bridge.play()[0], "target_gone")
        self.assertEqual(len(bridge.dispatched), 1)

    def test_new_enemy_reuses_disappeared_targets_index(self):
        bridge = FrameBridge("DEFEND", lambda s: s["combat"]["enemies"][0].update(enemy_id="fixture-new"))
        self.assertEqual(bridge.play()[0], "enemies_changed")
        self.assertEqual(len(bridge.dispatched), 1)

    def test_human_ends_turn_and_engine_advances_no_old_followup(self):
        bridge = FrameBridge("DEFEND", lambda s: s.update(turn=5))
        self.assertEqual(bridge.play()[0], "turn_changed")
        self.assertEqual(len(bridge.dispatched), 1)

    def test_duplicate_cid_cannot_replay_consumed_card(self):
        bridge = FrameBridge("DEFEND", lambda s: None)
        self.assertEqual(bridge.play(follow_cid=20)[0], "card_gone")
        self.assertEqual(len(bridge.dispatched), 1)

    def test_solo_script_preserves_same_stable_id_and_sequence(self):
        coop = FrameBridge("DEFEND", lambda s: None)
        solo = FrameBridge("DEFEND", lambda s: None, party=False)
        self.assertEqual(coop.play(), solo.play())
        self.assertEqual(coop.dispatched, solo.dispatched)


if __name__ == "__main__":
    unittest.main()
