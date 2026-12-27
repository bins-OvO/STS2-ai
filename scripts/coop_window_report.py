#!/usr/bin/env python3
"""Observe one local STS2 instance without making a move or calling a model.

record only performs GET /health and GET /events on 127.0.0.1. report is fully
offline.  Keep the two layers separate: timing is measured on receipt, not a
claim about internal AI inference or the exact engine frame on which a buff landed.
"""
from __future__ import annotations

import argparse
from collections import Counter
from http.client import HTTPConnection
import json
import math
from pathlib import Path
import time

SCHEMA = "sts2-coop-observer-v1"
AI = {"agent_loop", "jev", "autopilot"}
# These are action names in the existing combat API, not new game events.
COMBAT = {"play_card", "use_potion", "end_turn", "confirm_selection"}
FIELDS = {
    "stream_ready": ("in_combat",),
    "combat_started": (), "combat_ended": (), "combat_turn_changed": (),
    "player_action_window_opened": ("screen", "actions"),
    "player_action_window_closed": (),
    "available_actions_changed": ("screen", "actions"),
    "decision_made": ("id", "source", "action", "requests_spent", "total_tokens"),
}
HEALTH = ("process_id", "instance_role", "session_requests", "mod_version")


def read_sse(lines):
    """SSE multiline data and comments; never accept an unfinished event at EOF."""
    frame = []
    for raw in lines:
        line = raw.decode("utf-8").rstrip("\r\n")
        if line == "":
            if frame:
                yield json.loads("\n".join(frame))
                frame = []
        elif line.startswith("data:"):
            value = line[5:]
            frame.append(value[1:] if value.startswith(" ") else value)
    if frame:
        raise ValueError("partial SSE event; recording incomplete")


def project(envelope):
    kind = envelope["type"]
    if kind not in FIELDS:
        return None
    body = envelope["data"]
    # Do not write reasons, fingerprints, account IDs, messages or any raw payload.
    return {"kind": kind, "event_id": envelope["event_id"],
            **{k: body[k] for k in FIELDS[kind] if k in body}}


def health(port):
    c = HTTPConnection("127.0.0.1", port, timeout=5)
    try:
        c.request("GET", "/health")
        r = c.getresponse()
        if r.status != 200:
            raise ValueError(f"/health: HTTP {r.status}")
        body = json.load(r)["data"]
        if body.get("service") != "sts2-ai-agent":
            raise ValueError("not an STS2 AI Agent instance")
        return {k: body.get(k) for k in HEALTH}
    finally:
        c.close()


def record(port, path, role):
    first = health(port)
    if first["instance_role"] != role:
        raise ValueError(f"expected {role!r} instance, got {first['instance_role']!r}; check the port")
    clock = time.monotonic_ns()
    conn = HTTPConnection("127.0.0.1", port, timeout=45)
    # Exclusive creation prevents accidentally truncating a prior run.
    with path.open("x", encoding="utf-8", newline="\n") as out:
        def emit(item):
            item["ms"] = (time.monotonic_ns() - clock) // 1_000_000
            print(json.dumps(item, separators=(",", ":")), file=out, flush=True)
        emit({"kind": "begin", "schema": SCHEMA, "health": first})
        complete = False
        why = "stream_closed"
        try:
            conn.request("GET", "/events", headers={"Accept": "text/event-stream"})
            r = conn.getresponse()
            if r.status != 200 or r.getheader("Content-Type", "").split(";")[0] != "text/event-stream":
                raise ValueError(f"/events: expected SSE, HTTP {r.status}")
            for envelope in read_sse(r):
                item = project(envelope)
                if item:
                    emit(item)
                    if item["kind"] == "combat_ended":
                        complete, why = True, "combat_ended"
                        break
        except KeyboardInterrupt:
            why = "interrupted"
        except (OSError, ValueError, KeyError) as exc:
            why = type(exc).__name__
            raise
        finally:
            conn.close()
            try:
                last = health(port)
            except (OSError, KeyError, ValueError):
                last = {}
            emit({"kind": "end", "complete": complete, "reason": why, "health": last})


def uint(x):
    return type(x) is int and x >= 0


def percentile(samples, fraction):
    # Nearest rank (including n=1). Never display zero for "no samples".
    return sorted(samples)[math.ceil(len(samples) * fraction) - 1] if samples else None


def report(records, *, required_commands=None):
    """Score only observed combat edges; redispatched/late events cannot reopen a window."""
    if required_commands is not None and not uint(required_commands):
        raise ValueError("required command count must be a non-negative observed integer")
    counts = Counter()
    latencies = []
    first = last = None
    last_ms = last_event = -1
    last_decision = -1
    start_of_battle = end_of_battle = in_combat = False
    last_reason = None
    window = None
    actions = set()

    def abandon():
        nonlocal window
        if window is not None:
            counts["unmatched_observed_opens"] += 1
        window = None

    for row in records:
        ms, kind = row["ms"], row["kind"]
        if not uint(ms) or ms < last_ms:
            raise ValueError("ms must be monotonic within one recording")
        last_ms = ms
        if first is None and kind != "begin":
            raise ValueError("missing recording header")
        if kind == "begin":
            if first is not None or row.get("schema") != SCHEMA:
                raise ValueError("wrong schema or concatenated recordings")
            first = row["health"]
            continue
        if last is not None:
            raise ValueError("data after end of recording")
        if kind == "end":
            last, last_reason = row["health"], row.get("reason")
            continue
        event_id = row["event_id"]
        if not uint(event_id):
            raise ValueError("invalid SSE event ID")
        if event_id <= last_event:
            counts["repeat_or_late_events_skipped"] += 1
            continue
        last_event = event_id  # gaps are normal; don't infer losses from them
        if kind == "stream_ready":
            abandon()
            in_combat = row.get("in_combat") is True
            # Joining mid-window yields no opening timestamp.
        elif kind == "combat_started":
            abandon()
            in_combat = start_of_battle = True
        elif kind == "combat_ended":
            abandon()
            end_of_battle, in_combat = True, False
        elif kind in {"combat_turn_changed", "player_action_window_closed"}:
            abandon()
        elif kind == "player_action_window_opened" and in_combat and row.get("screen") == "COMBAT":
            abandon()
            window, actions = ms, set(row["actions"])
            counts["observed_opens"] += 1
        elif kind == "available_actions_changed" and window is not None:
            actions = set(row["actions"])
            if row.get("screen") != "COMBAT":
                abandon()
        elif kind == "decision_made":
            decision_id = row.get("id")
            if not uint(decision_id):
                raise ValueError("invalid decision ID")
            if decision_id <= last_decision:
                counts["repeat_or_late_decisions_skipped"] += 1
                continue
            last_decision = decision_id
            if not in_combat:
                continue
            if row.get("source") not in AI:
                # A manual/externally driven action may have consumed this window.
                abandon()
                counts["non_builtin_decisions"] += 1
                continue
            if row["action"] not in COMBAT:
                # Capture all accepted AI actions for spend, but never let an
                # unrelated action's latency be attributed to a later card.
                abandon()
            counts["accepted_ai_actions"] += 1
            n, t = row.get("requests_spent"), row.get("total_tokens")
            if not uint(n) or (t is not None and not uint(t)):
                raise ValueError("invalid request/token count")
            counts["attributed_requests"] += n
            if t is not None:
                counts["known_tokens"] += t
            elif n > 0:  # a zero-cost plan continuation is not a missing model report
                counts["paid_actions_without_token_report"] += 1
            if window is not None:
                if row["action"] in actions and row["action"] in COMBAT:
                    latencies.append(ms - window)
                    window = None
                else:
                    abandon()
    abandon()
    if first is None:
        raise ValueError("empty recording")
    delta = None
    if last and first.get("process_id") is not None and first.get("process_id") == last.get("process_id"):
        a, b = first.get("session_requests"), last.get("session_requests")
        if uint(a) and uint(b) and b >= a:
            delta = b - a
    return {
        "full_combat_boundaries_observed": start_of_battle and end_of_battle,
        "recording_finished": last_reason == "combat_ended",
        "opening_to_first_accepted_ai_action_ms": {
            "samples": len(latencies), "p50": percentile(latencies, .5), "p95": percentile(latencies, .95),
            "observed_opens": counts["observed_opens"],
            "unmatched_opens": counts["unmatched_observed_opens"]},
        "accepted_ai_actions": counts["accepted_ai_actions"],
        "accepted_ai_attributed_requests": counts["attributed_requests"],
        "accepted_ai_reported_tokens_subtotal": counts["known_tokens"],
        "accepted_ai_total_tokens": None if counts["paid_actions_without_token_report"] else counts["known_tokens"],
        "paid_actions_without_token_report": counts["paid_actions_without_token_report"],
        "session_requests_delta_for_whole_capture": delta,
        "required_human_coordination_commands_observed": required_commands,
        "non_builtin_decisions_skipped": counts["non_builtin_decisions"],
        "repeat_or_late_events_skipped": counts["repeat_or_late_events_skipped"],
        "repeat_or_late_decisions_skipped": counts["repeat_or_late_decisions_skipped"],
    }


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__)
    subs = ap.add_subparsers(dest="command", required=True)
    rec = subs.add_parser("record", help="read-only; stops on the first combat end or Ctrl+C")
    rec.add_argument("--port", type=int, required=True, help="actual local companion API port, not the host")
    rec.add_argument("--role", choices=("companion", "human"), default="companion")
    rec.add_argument("path", type=Path)
    rep = subs.add_parser("report", help="summarize a previously recorded file offline")
    rep.add_argument("path", type=Path)
    rep.add_argument("--required-commands", type=int, default=None, help="only if a human actually counted them")
    args = ap.parse_args(argv)
    try:
        if args.command == "record":
            if not 1 <= args.port <= 65535:
                raise ValueError("port outside 1..65535")
            record(args.port, args.path, args.role)
        else:
            with args.path.open(encoding="utf-8") as src:
                print(json.dumps(report((json.loads(s) for s in src if s.strip()),
                                        required_commands=args.required_commands), indent=2))
    except (ValueError, KeyError, TypeError, OSError) as exc:
        ap.exit(2, f"observer: {exc}\n")


if __name__ == "__main__":
    main()
