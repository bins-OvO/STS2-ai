"""Offline tests for the read-only co-op observer, including fail-closed/negative cases."""
import io
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Event, Thread
import time
import unittest
from unittest.mock import patch

# Use an explicit filename, independent of the caller's working directory.
import importlib.util
P = Path(__file__).resolve().parents[2] / "scripts" / "coop_window_report.py"
spec = importlib.util.spec_from_file_location("coop_window_report", P)
observer = importlib.util.module_from_spec(spec)
spec.loader.exec_module(observer)


def start(requests=2, pid=11):
    return {"kind": "begin", "ms": 0, "schema": observer.SCHEMA,
            "health": {"process_id": pid, "session_requests": requests}}


def end(ms=900, requests=7, pid=11):
    return {"kind": "end", "ms": ms, "complete": True, "reason": "combat_ended",
            "health": {"process_id": pid, "session_requests": requests}}


def ev(ms, kind, event_id=None, **data):
    return {"ms": ms, "kind": kind, "event_id": ms if event_id is None else event_id, **data}


def opening(ms):
    return ev(ms, "player_action_window_opened", screen="COMBAT", actions=["play_card", "end_turn"])


def act(ms, id_, *, action="play_card", source="agent_loop", req=1, tokens=4, event_id=None):
    return ev(ms, "decision_made", event_id, id=id_, action=action, source=source,
              requests_spent=req, total_tokens=tokens)


class CoopWindowReportTests(unittest.TestCase):
    def test_open_then_first_success_costs_and_human_counter(self):
        rows = [start(), ev(1, "combat_started"), opening(10), act(20, 1, tokens=5),
                act(21, 2, req=0, tokens=None), opening(40), act(90, 3),
                opening(110), act(200, 4), ev(210, "combat_ended"), end()]
        r = observer.report(rows, required_commands=0)
        self.assertEqual(r["opening_to_first_success_receipt_ms"],
                         {"samples": 3, "p50": 50, "p95": 90, "observed_opens": 3, "unmatched_opens": 0})
        self.assertEqual(r["accepted_ai_actions"], 4)
        self.assertEqual(r["accepted_ai_attributed_requests"], 3)
        self.assertEqual(r["accepted_ai_total_tokens"], 13)
        self.assertEqual(r["session_requests_delta_for_whole_capture"], 5)
        self.assertEqual(r["required_human_coordination_commands_observed"], 0)
        self.assertTrue(r["full_combat_boundaries_observed"])

    def test_missing_usage_is_unknown_and_missing_observer_is_unknown(self):
        rows = [start(), ev(1, "combat_started"), act(2, 1), act(3, 2, req=2, tokens=None)]
        r = observer.report(rows)
        self.assertIsNone(r["accepted_ai_total_tokens"])
        self.assertEqual(r["accepted_ai_reported_tokens_subtotal"], 4)
        self.assertEqual(r["paid_actions_without_token_report"], 1)
        self.assertIsNone(r["required_human_coordination_commands_observed"])
        self.assertIsNone(r["session_requests_delta_for_whole_capture"])
        self.assertFalse(r["recording_finished"])

    def test_duplicate_delivery_late_open_and_duplicate_decision_id_do_not_recount(self):
        rows = [start(), ev(1, "combat_started"), opening(2), act(10, 4), act(11, 4),
                ev(12, "player_action_window_opened", 2, screen="COMBAT", actions=["play_card"]),
                act(13, 5), ev(14, "combat_ended"), end()]
        r = observer.report(rows)
        self.assertEqual(r["accepted_ai_actions"], 2)
        self.assertEqual(r["repeat_or_late_events_skipped"], 1)
        self.assertEqual(r["repeat_or_late_decisions_skipped"], 1)
        self.assertEqual(r["opening_to_first_success_receipt_ms"]["samples"], 1)

    def test_turn_reset_closed_gate_other_source_and_changed_actions_are_not_samples(self):
        for invalidation in [ev(3, "combat_turn_changed"), ev(3, "player_action_window_closed"),
                             act(3, 1, source="http_api"), ev(3, "available_actions_changed",
                                                          screen="COMBAT", actions=["end_turn"])]:
            with self.subTest(invalidation=invalidation):
                r = observer.report([start(), ev(1, "combat_started"), opening(2), invalidation,
                                     act(4, 2), ev(5, "combat_ended"), end()])
                self.assertIsNone(r["opening_to_first_success_receipt_ms"]["p95"])
                self.assertEqual(r["opening_to_first_success_receipt_ms"]["unmatched_opens"], 1)

    def test_mid_battle_attachment_does_not_fabricate_latency_or_complete_battle(self):
        rows = [start(), ev(1, "stream_ready", in_combat=True), act(100, 1),
                ev(200, "combat_ended"), end()]
        r = observer.report(rows)
        self.assertFalse(r["full_combat_boundaries_observed"])
        self.assertTrue(r["recording_finished"])
        self.assertEqual(r["accepted_ai_actions"], 1)
        self.assertIsNone(r["opening_to_first_success_receipt_ms"]["p50"])

    def test_reset_restart_and_backwards_clock(self):
        for last in [end(requests=1), end(pid=20)]:
            self.assertIsNone(observer.report([start(), last])["session_requests_delta_for_whole_capture"])
        with self.assertRaisesRegex(ValueError, "monotonic"):
            observer.report([start(), ev(3, "combat_started"), ev(2, "combat_ended")])
        with self.assertRaisesRegex(ValueError, "concatenated"):
            observer.report([start(), start()])
        with self.assertRaisesRegex(ValueError, "non-negative"):
            observer.report([start()], required_commands=-1)

    def test_multiline_sse_and_allowlist(self):
        lines = [b": heartbeat\r\n", b"\r\n", b"id: 15\n", b"event: decision_made\n",
                 b'data: {"type":"decision_made",\n', b'data: "event_id":15,\n',
                 b'data: "data":{"id":2,"source":"jev","action":"play_card","reason":"private",\n',
                 b'data: "requests_spent":1,"total_tokens":6,"state_fingerprint":"private","other":"private"}}\n',
                 b"\n"]
        item = observer.project(next(observer.read_sse(lines)))
        self.assertNotIn("private", json.dumps(item))
        self.assertEqual(set(item), {"kind", "event_id", "id", "source", "action", "requests_spent", "total_tokens"})
        with self.assertRaisesRegex(ValueError, "partial"):
            list(observer.read_sse(lines[:-1]))

    def test_late_receipts_require_reconciliation_and_never_add_latency(self):
        beginning = [start(), ev(1, "combat_started"), opening(2), act(3, 1, tokens=9),
                     opening(4), ev(5, "combat_ended")]
        late = [act(6, 2, tokens=15), act(7, 2, tokens=15),
                act(8, 3, action="use_potion", req=0, tokens=0)]
        attribution = {"kind": "drain_attribution", "ms": 9, "confirmed_decision_ids": [2],
                       "lookup_available": True, "reason": "deadline"}
        r = observer.report(beginning + late + [attribution, end()])
        self.assertEqual(r["late_receipts_observed"], 2)
        self.assertEqual(r["late_receipts_attributed"], 1)
        self.assertEqual(r["late_receipts_unattributed"], 1)
        self.assertEqual(r["repeat_or_late_decisions_skipped"], 1)
        self.assertEqual(r["accepted_ai_actions"], 2)
        self.assertEqual(r["accepted_ai_reported_tokens_subtotal"], 24)
        self.assertIsNone(r["accepted_ai_total_tokens"])
        self.assertEqual(r["opening_to_first_success_receipt_ms"]["samples"], 1)
        self.assertEqual(r["opening_to_first_success_receipt_ms"]["unmatched_opens"], 1)
        with self.assertRaisesRegex(ValueError, "second combat"):
            observer.report(beginning + [ev(9, "combat_started"), end()])
        with self.assertRaisesRegex(ValueError, "unobserved"):
            observer.report(beginning + late + [{**attribution, "confirmed_decision_ids": [99]}, end()])

    def test_late_scope_and_plan_are_required_for_ambiguous_actions(self):
        timely = [act(1, 1)]
        late = [act(2, 2), act(3, 3, action="use_potion"),
                act(4, 4, action="discard_potion"), act(5, 5), act(6, 6, action="end_turn"),
                act(7, 7, action="confirm_selection")]
        log = [{"id": e["id"], "run_id": "R", "turn_id": p,
                "source": e["source"], "action": e["action"]}
               for e, p in zip(timely + late, ["good", "good", "good", "reward", "good", "another", None])]
        log[4]["run_id"] = "different-run"
        log[5]["source"] = "native_mcp"
        self.assertEqual(observer.attribute_late(timely, late, log, "R"), [2, 3])
        self.assertEqual(observer.attribute_late(timely, late, log, "run_unknown"), [])
        self.assertEqual(observer.attribute_late(timely, late, None, "R"), [])

    def test_real_loopback_sse_connection_close_drain_has_bounded_deadline(self):
        # A real stdlib loopback fixture checks socket-timeout handling with an HTTP response
        # whose Connection: close detached HTTPConnection.sock. No game or model is contacted.
        stop = Event()
        served = []
        stream = [("stream_ready", {"in_combat": False}),
                  ("combat_started", {"run_id": "fixture"}),
                  ("player_action_window_opened", {"screen": "COMBAT", "actions": ["play_card"]}),
                  ("combat_ended", {"run_id": "fixture"}),
                  ("decision_made", {"id": 1, "source": "agent_loop", "action": "play_card",
                                     "requests_spent": 1, "total_tokens": None})]

        class Handler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"
            def do_GET(self):
                served.append(self.path)
                if self.path == "/events":
                    self.send_response(200)
                    self.send_header("Content-Type", "text/event-stream")
                    self.send_header("Connection", "close")
                    self.end_headers()
                    for i, (kind, data) in enumerate(stream, 1):
                        if i == 5:
                            time.sleep(.03)
                        envelope = json.dumps({"event_id": i, "type": kind, "data": data})
                        self.wfile.write(("data: " + envelope + "\n\n").encode())
                        self.wfile.flush()
                    stop.wait(2)
                else:
                    body = [{"id": 1, "source": "agent_loop", "action": "play_card",
                             "run_id": "fixture"}] if self.path == "/decisions?limit=200" else {
                                 "service": "sts2-ai-agent", "process_id": 4, "instance_role": "companion",
                                 "session_requests": 9}
                    raw = json.dumps({"data": body}).encode()
                    self.send_response(200)
                    self.send_header("Content-Length", str(len(raw)))
                    self.end_headers()
                    self.wfile.write(raw)
            def log_message(self, *args):
                pass

        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        thread = Thread(target=lambda: server.serve_forever(poll_interval=.01), daemon=True)
        thread.start()
        try:
            with TemporaryDirectory() as temp, patch.object(observer, "DRAIN_SECONDS", .2):
                path = Path(temp) / "receipts.jsonl"
                before = time.monotonic()
                observer.record(server.server_port, path, "companion")
                self.assertLess(time.monotonic()-before, 1.5)
                r = observer.report([json.loads(line) for line in path.read_text().splitlines()])
                self.assertEqual(r["drain_status"], "deadline")
                self.assertEqual(r["late_receipts_attributed"], 1)
                self.assertEqual(r["accepted_ai_actions"], 1)
                self.assertIsNone(r["accepted_ai_total_tokens"])
                self.assertEqual(r["paid_actions_without_token_report"], 1)
                self.assertEqual(r["opening_to_first_success_receipt_ms"]["samples"], 0)
                self.assertNotIn("fixture", path.read_text())
        finally:
            stop.set()
            server.shutdown()
            server.server_close()
        self.assertEqual(served, ["/health", "/events", "/decisions?limit=200", "/health"])

    def test_capture_stops_before_next_scope_and_recycled_port_cannot_confirm_old_receipts(self):
        sequence = [("combat_started", {"run_id": "same"}),
                    ("combat_ended", {"run_id": "same"}),
                    ("decision_made", {"id": 2, "source": "agent_loop", "action": "end_turn",
                                       "requests_spent": 1, "total_tokens": 10}),
                    ("combat_started", {"run_id": "same"}),
                    ("decision_made", {"id": 3, "source": "agent_loop", "action": "play_card",
                                       "requests_spent": 9, "total_tokens": 100})]

        class Reply(io.BytesIO):
            status = 200
            def getheader(self, name, default=""):
                return "text/event-stream"
        class Connection:
            def __init__(self, host, port, timeout):
                pass
            def request(self, method, path, headers=None):
                self.path = path
            def getresponse(self):
                content = "".join("data: " + json.dumps({"event_id": i, "type": k, "data": data}) + "\n\n"
                                  for i, (k, data) in enumerate(sequence, 1))
                return Reply(content.encode())
            def close(self):
                pass

        first = {"instance_role": "companion", "process_id": 4, "session_requests": 10}
        rows = [{"id": 2, "source": "agent_loop", "action": "end_turn", "run_id": "same"}]
        for pid, expected in [(4, 1), (5, 0)]:
            with self.subTest(pid=pid), TemporaryDirectory() as tmp, \
                 patch.object(observer, "health", side_effect=[first, {**first, "process_id": pid}]), \
                 patch.object(observer, "decisions", return_value=rows), \
                 patch.object(observer, "HTTPConnection", Connection):
                path = Path(tmp) / "one.jsonl"
                observer.record(8234, path, "companion")
                r = observer.report([json.loads(l) for l in path.read_text().splitlines()])
                self.assertEqual(r["drain_status"], "next_scope")
                self.assertEqual(r["late_receipts_observed"], 1)
                self.assertEqual(r["late_receipts_attributed"], expected)
                self.assertEqual(r["accepted_ai_actions"], expected)
                self.assertEqual(r["drain_lookup_available"], bool(expected))

    def test_v1_trace_remains_readable_without_fabricating_drain_coverage(self):
        r = observer.report([{**start(), "schema": observer.OLD_SCHEMA},
                             ev(1, "combat_started"), opening(2), act(3, 1), ev(4, "combat_ended"), end()])
        self.assertEqual(r["opening_to_first_success_receipt_ms"]["p50"], 1)
        self.assertIsNone(r["drain_status"])
        self.assertIsNone(r["drain_lookup_available"])

    def test_real_cli_io_shape_and_local_gets_only(self):
        raw = [("stream_ready", {"in_combat": False}),
               ("combat_started", {}),
               ("player_action_window_opened", {"screen": "COMBAT", "actions": ["play_card"]}),
               ("decision_made", {"id": 1, "source": "agent_loop", "action": "play_card",
                                  "requests_spent": 1, "total_tokens": 150, "reason": "private"}),
               ("combat_ended", {})]
        body = "".join("data: " + json.dumps({"event_id": n, "type": kind, "data": data}) + "\n\n"
                       for n, (kind, data) in enumerate(raw, 1)).encode()
        calls = []

        class Reply(io.BytesIO):
            status = 200
            def getheader(self, name, default=""):
                return "text/event-stream; charset=utf-8"

        class Connection:
            def __init__(self, host, port, timeout):
                assert (host, port) == ("127.0.0.1", 8234)
            def request(self, method, path, headers=None):
                self.path = path
                calls.append((method, path))
            def getresponse(self):
                if self.path == "/events":
                    return Reply(body)
                return Reply(b'{"data":{"service":"sts2-ai-agent","process_id":3,'
                             b'"instance_role":"companion","session_requests":3}}')
            def close(self):
                pass

        with TemporaryDirectory() as tmp, patch.object(observer, "HTTPConnection", Connection):
            path = Path(tmp) / "record.jsonl"
            observer.main(["record", "--port", "8234", str(path)])
            with patch("sys.stdout", new_callable=io.StringIO) as out:
                observer.main(["report", str(path)])
            self.assertTrue(json.loads(out.getvalue())["recording_finished"])
            self.assertEqual(json.loads(out.getvalue())["accepted_ai_total_tokens"], 150)
            self.assertNotIn("private", path.read_text())
            with self.assertRaises(FileExistsError):
                observer.record(8234, path, "companion")
            with self.assertRaisesRegex(ValueError, "expected 'human'"):
                observer.record(8234, Path(tmp) / "other", "human")
        self.assertEqual(calls[:3], [("GET", "/health"), ("GET", "/events"), ("GET", "/health")])
        self.assertTrue(all(v[0] == "GET" for v in calls))


class CoopTraceReplayTests(unittest.TestCase):
    """All microsecond values are synthetic. No game, provider or real timing assumptions."""
    @staticmethod
    def row(seq, kind, op=None, **extra):
        base = dict(seq=seq, us=seq * 1000, run=1, battle=2, turn=3, decision=4,
                    source="jev", kind=kind)
        if op is not None:
            base["op"] = op
        return dict(base, **extra)

    @staticmethod
    def doc(rows, dropped=0):
        return dict(schema=observer.TRACE_SCHEMA, session="a" * 32, dropped=dropped,
                    last=max((r["seq"] for r in rows), default=dropped), events=rows)

    def example(self):
        e = self.row
        return [e(1, "begin", outcome="ready"), e(2, "request", 1, outcome="jev"),
                e(3, "response", 1, outcome="returned"), e(4, "wait", 2, outcome="possible_support"),
                e(5, "resume", 2, outcome="elapsed"), e(6, "adjust", outcome="vulnerable", original=0, target=1),
                e(7, "attempt", 3, action="play_card", cid=11, target=1),
                e(8, "dispatch", 3, cid=11, target=1, outcome="validated",
                  view={"settled": True, "enemy": 104, "vulnerable": 2, "after_block": 9}),
                e(9, "returned", 3), e(10, "receipt", 3, outcome="completed"),
                e(11, "finish", outcome="completed", requests=1)]

    def test_duplicate_reordered_and_late(self):
        rows = self.example()
        rows[9], rows[10] = dict(rows[10], seq=10, us=10000), dict(rows[9], seq=11, us=11000)
        rows += [rows[7], dict(rows[10], seq=12, us=12000)]
        r = observer.replay(self.doc(rows[::-1]))
        self.assertEqual(r["counts"]["duplicate_events"], 1)
        self.assertEqual(r["counts"]["duplicate_receipts"], 1)
        self.assertEqual(r["counts"]["late_receipts"], 1)
        self.assertEqual(r["timings_ms"]["dispatch_to_receipt"], dict(samples=1, p50=1, p95=1))
        self.assertEqual(r["timings_ms"]["support_wait"]["samples"], 1)
        self.assertEqual(r["timings_ms"]["jev"]["samples"], 1)
        self.assertEqual(r["timeline"][0]["requests"], 1)
        self.assertIsNone(r["first_token_ms"])
        self.assertIsNone(r["network_only_ms"])
        self.assertIsNone(r["opening_to_first_success_receipt_ms"])
        self.assertIsNone(r["required_human_coordination_commands_observed"])

    def test_concurrent_runs_same_turn_decision_and_operation(self):
        rows = []
        for e in self.example():
            for i in (0, 1):
                rows.append(dict(e, seq=e["seq"]*2-1+i, us=e["us"]*2+i*100, run=i+1))
        r = observer.replay(self.doc(rows[::-1]), 0)
        self.assertEqual(len(r["timeline"]), 2)
        self.assertEqual(r["timings_ms"]["dispatch_to_receipt"], dict(samples=2, p50=2, p95=2))
        self.assertEqual(r["required_human_coordination_commands_observed"], 0)

    def test_never_join_another_receipt_or_unknown_scope(self):
        for key, val in (("run", 2), ("battle", 8), ("turn", 4), ("decision", 9), ("op", 99), ("source", "local")):
            with self.subTest(key=key):
                rows = self.example()
                rows[9][key] = val
                r = observer.replay(self.doc(rows))
                self.assertEqual(r["timings_ms"]["dispatch_to_receipt"]["samples"], 0)
                self.assertEqual(r["counts"]["unmatched_receipts"], 1)
        for key in ("run", "turn", "battle"):
            rows = self.example()
            for row in rows:
                del row[key]
            r = observer.replay(self.doc(rows))
            self.assertEqual(r["counts"]["unknown_scope"], 1)
            self.assertEqual(r["timings_ms"]["dispatch_to_receipt"]["samples"], 0)

    def test_snapshot_dropped_gaps_unknown_and_rejected(self):
        rows = self.example()[6:9]
        r = observer.replay(self.doc(rows, 5))
        self.assertEqual((r["dropped"], r["missing_events"]), (5, 1))
        self.assertEqual(r["counts"]["missing_receipts"], 1)
        self.assertIsNone(r["timeline"][0]["decision_ms"])
        self.assertIsNone(r["timeline"][0]["requests"])
        self.assertIsNone(r["timings_ms"]["dispatch_to_receipt"]["p50"])
        self.assertIn("未录到", observer.render_replay(observer.replay(self.doc([]))))
        rows = self.example()
        rows.pop(7)
        rows[8]["outcome"] = "rejected"
        r = observer.replay(self.doc(rows))
        self.assertEqual(r["timeline"][0]["operations"][-1]["outcome"], "rejected")
        self.assertEqual(r["timings_ms"]["dispatch_to_receipt"]["samples"], 0)

    def test_identity_conflicts_are_never_latency(self):
        for change in ({"cid": 97}, {"target": 3}, {"outcome": "scope_unknown"}):
            rows = self.example()
            rows[7].update(change)
            self.assertEqual(observer.replay(self.doc(rows))["timings_ms"]["dispatch_to_receipt"]["samples"], 0)
        rows = self.example() + [self.row(12, "receipt", 3, outcome="rejected")]
        self.assertEqual(observer.replay(self.doc(rows))["counts"]["unmatched_receipts"], 1)
        for change in ({"us": 0}, {"session": "b"*32}, {"kind": "private"}, {"op": True}):
            rows = self.example()
            rows[7].update(change)
            with self.assertRaises(ValueError):
                observer.replay(self.doc(rows))
        with self.assertRaises(ValueError):
            observer.replay(self.doc(self.example() + [self.row(1, "begin", outcome="timeout")]))

    def test_only_explicit_game_fields_survive_both_exports(self):
        rows = self.example()
        rows[0].update(chat="private", run_id="private", headers={"Authorization": "private"})
        rows[7]["view"].update(hp="private", powers=["private"], card="private")
        rows[1]["view"] = {"settled": False, "strength": 99, "vulnerable": 99}
        r = observer.clean_trace(dict(self.doc(rows), raw_request="private"))
        self.assertNotIn("private", json.dumps(r))
        self.assertEqual(r["events"][1]["view"], {"settled": False})
        with TemporaryDirectory() as tmp, patch.object(observer, "HTTPConnection", side_effect=AssertionError):
            path = Path(tmp) / "diagnostic.txt"
            path.write_text("private\n" + observer.TRACE_MARKER + json.dumps(self.doc(rows)) + "\n", encoding="utf-8-sig")
            with patch("sys.stdout", new_callable=io.StringIO) as out:
                observer.main(["replay", str(path), "--json"])
            self.assertNotIn("private", out.getvalue())
            self.assertEqual(json.loads(out.getvalue())["decisions_observed"], 1)
            path.write_text('{"schema":', encoding="utf-8")
            with self.assertRaises(ValueError):
                observer.load_trace(path)
            with patch.object(observer, "MAX_BYTES", 4), self.assertRaises(ValueError):
                observer.load_trace(path)

    def test_guard_rejection_not_a_dispatch_and_wait_types_separate(self):
        for name, key in observer.WAIT_REASONS.items():
            rows = self.example()
            rows[3]["outcome"] = name
            rows[7].update(kind="guard", outcome="rejected")
            rows[9]["outcome"] = "rejected"
            rows[10]["outcome"] = "tactical_changed"
            r = observer.replay(self.doc(rows))
            self.assertEqual(r["counts"]["guard_rejected"], 1)
            self.assertEqual(r["timings_ms"][key]["samples"], 1)
            self.assertEqual(r["timings_ms"]["support_wait"]["samples"], int(name == "possible_support"))
            self.assertEqual(r["timings_ms"]["dispatch_to_receipt"]["samples"], 0)
            self.assertEqual(r["reported_requests_subtotal"], 1)
            self.assertEqual(r["slowest_decisions"][0]["decision"], 4)
        rows = self.example()
        rows[9]["step"] = 3
        self.assertEqual(observer.replay(self.doc(rows))["counts"]["unmatched_receipts"], 1)

    def test_loopback_export_replay_entry_point(self):
        rows = self.example()
        payload = dict(self.doc(rows), credentials="private")
        calls = []

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_GET(self):
                calls.append((self.command, self.path))
                data = {"data": dict(service="sts2-ai-agent", instance_role="companion")} if self.path == "/health" else payload
                body = json.dumps(data).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

        with TemporaryDirectory() as tmp, ThreadingHTTPServer(("127.0.0.1", 0), Handler) as server:
            thread = Thread(target=server.serve_forever, daemon=True)
            thread.start()
            path = Path(tmp) / "run.json"
            try:
                with patch("sys.stdout", new_callable=io.StringIO):
                    observer.main(["export", "--port", str(server.server_port), str(path)])
                self.assertEqual(calls, [("GET", "/health"), ("GET", "/diagnostics?coop=1")])
                self.assertNotIn("private", path.read_text())
                with self.assertRaises(FileExistsError):
                    observer.export_trace(server.server_port, path)
            finally:
                server.shutdown()
                thread.join(2)
            with patch("sys.stdout", new_callable=io.StringIO) as out:
                observer.main(["replay", str(path)])
            self.assertIn("vulnerable=2", out.getvalue())
            self.assertIn("派发至返回", out.getvalue())
            with patch("sys.stdout", new_callable=io.StringIO) as out:
                observer.main(["replay", str(path), "--summary"])
            self.assertIn("最慢决策", out.getvalue())
            self.assertNotIn("cid=11", out.getvalue())
            with patch("sys.stdout", new_callable=io.StringIO) as out:
                observer.main(["replay", str(path), "--decision", "4"])
            self.assertIn("cid=11", out.getvalue())


if __name__ == "__main__":
    unittest.main()
