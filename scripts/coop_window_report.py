#!/usr/bin/env python3
"""Observe one local STS2 instance without making a move or calling a model.

record only performs GET /health, GET /events and optional GET /decisions on 127.0.0.1. report is fully
offline. export reads the companion ring via loopback GET /diagnostics?coop=1.
replay is offline and never sends game commands. For the original observer only, timing is measured on receipt, not a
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

SCHEMA = "sts2-coop-observer-v2"
OLD_SCHEMA = "sts2-coop-observer-v1"
DRAIN_SECONDS = 1.25
AI = {"agent_loop", "jev", "autopilot"}
# These are action names in the existing combat API, not new game events.
COMBAT = {"play_card", "use_potion", "discard_potion", "end_turn", "confirm_selection"}
# Potion and choice actions can also occur outside combat. Do not infer their scope.
COMBAT_EXCLUSIVE = {"play_card", "end_turn"}
FIELDS = {
    "stream_ready": ("in_combat",),
    "combat_started": (), "combat_ended": (), "combat_turn_changed": (),
    "player_action_window_opened": ("screen", "actions"),
    "player_action_window_closed": (),
    "available_actions_changed": ("screen", "actions"),
    "decision_made": ("id", "source", "action", "requests_spent", "total_tokens"),
}
HEALTH = ("process_id", "instance_role", "session_requests", "mod_version")


class DrainDeadline(Exception):
    pass


def read_sse(lines, before_read=None):
    """SSE multiline data and comments; never accept an unfinished event at EOF."""
    frame = []
    iterator = iter(lines)
    while True:
        if before_read:
            before_read()
        try:
            raw = next(iterator)
        except StopIteration:
            break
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


def decisions(port):
    """Read the authoritative bounded log only to reconcile accepted event IDs."""
    c = HTTPConnection("127.0.0.1", port, timeout=3)
    try:
        c.request("GET", "/decisions?limit=200")
        r = c.getresponse()
        if r.status != 200:
            return None
        rows = json.load(r)["data"]
        return rows if isinstance(rows, list) else None
    finally:
        c.close()


def attribute_late(on_time, late, rows, run_id):
    """Conservative encounter attribution; delayed SSE carries no run or encounter ID itself."""
    if not run_id or run_id == "run_unknown" or rows is None:
        return []
    log = {row.get("id"): row for row in rows if isinstance(row, dict) and uint(row.get("id"))}

    def matching(event):
        row = log.get(event.get("id"))
        if (row and row.get("run_id") == run_id and row.get("source") == event.get("source")
                and row.get("action") == event.get("action") and row.get("source") in AI):
            return row
        return None

    plan_ids = {row["turn_id"] for event in on_time + late
                if event.get("action") in COMBAT_EXCLUSIVE and (row := matching(event))
                and isinstance(row.get("turn_id"), str) and row["turn_id"]}
    return sorted({event["id"] for event in late
                   if (row := matching(event)) and
                   (event.get("action") in COMBAT_EXCLUSIVE or
                    (event.get("action") in COMBAT and row.get("turn_id") in plan_ids))})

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
            line = json.dumps(item, separators=(",", ":"))
            if out.tell() + len(line) + 1 > MAX_BYTES:
                raise ValueError("recording reached the 4 MiB limit")
            print(line, file=out, flush=True)

        emit({"kind": "begin", "schema": SCHEMA, "health": first})
        complete, in_combat, scope, combat_scope = False, False, None, None
        why, drain_reason = "stream_closed", None
        deadline = stream_socket = r = None
        on_time, late = [], []
        last_event_id = -1

        def before_read():
            if deadline is not None:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise DrainDeadline()
                if stream_socket is not None:
                    stream_socket.settimeout(max(.001, remaining))

        try:
            conn.request("GET", "/events", headers={"Accept": "text/event-stream"})
            # Keep a reference before getresponse(): Connection: close may detach conn.sock.
            stream_socket = getattr(conn, "sock", None)
            r = conn.getresponse()
            if r.status != 200 or r.getheader("Content-Type", "").split(";")[0] != "text/event-stream":
                raise ValueError(f"/events: expected SSE, HTTP {r.status}")
            for envelope in read_sse(r, before_read):
                item = project(envelope)
                if not item:
                    continue
                # Wire order is monotonic within one stream. Leave duplicates in the trace
                # for diagnostics, but never let one reopen the scope or extend the deadline.
                if item["event_id"] <= last_event_id:
                    emit(item)
                    continue
                last_event_id = item["event_id"]
                kind, body = item["kind"], envelope["data"]
                if complete and kind in {"combat_started", "stream_ready"}:
                    drain_reason = "next_scope"
                    break
                emit(item)
                if kind == "stream_ready":
                    in_combat = item.get("in_combat") is True
                    scope = body.get("run_id") if in_combat else None
                elif kind == "combat_started":
                    in_combat, scope = True, body.get("run_id")
                elif kind == "decision_made" and item.get("source") in AI:
                    if complete:
                        late.append(item)
                    elif in_combat:
                        on_time.append(item)
                elif kind == "combat_ended":
                    if not in_combat:
                        continue
                    complete, in_combat, why = True, False, "combat_ended"
                    combat_scope = scope if scope == body.get("run_id") else None
                    deadline = time.monotonic() + DRAIN_SECONDS
            if complete and drain_reason is None:
                drain_reason = "stream_closed"
        except (DrainDeadline, TimeoutError):
            if not complete:
                why = "timeout"
                raise
            drain_reason = "deadline"
        except KeyboardInterrupt:
            if complete:
                drain_reason = "interrupted"
            else:
                why = "interrupted"
        except (OSError, ValueError, KeyError) as exc:
            if complete:
                drain_reason = type(exc).__name__
            else:
                why = type(exc).__name__
                raise
        finally:
            if r is not None:
                r.close()
            conn.close()
            if complete:
                confirmed = []
                verified = None  # no lookup was necessary for an empty drain
                if late:
                    try:
                        rows = decisions(port)
                        confirmed = attribute_late(on_time, late, rows, combat_scope)
                        verified = rows is not None and bool(combat_scope) and combat_scope != "run_unknown"
                    except (OSError, ValueError, KeyError, TypeError):
                        pass
            try:
                last = health(port)
            except (OSError, KeyError, ValueError):
                last = {}
            if complete:
                if late and (first.get("process_id") is None or
                             first.get("process_id") != last.get("process_id") or
                             first.get("instance_role") != last.get("instance_role")):
                    confirmed, verified = [], False  # a recycled port cannot confirm old receipts
                emit({"kind": "drain_attribution", "confirmed_decision_ids": confirmed,
                      "lookup_available": verified, "reason": drain_reason})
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
    late = {}
    drain_info = None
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

    def account(row):
        counts["accepted_ai_actions"] += 1
        n, t = row.get("requests_spent"), row.get("total_tokens")
        if not uint(n) or (t is not None and not uint(t)):
            raise ValueError("invalid request/token count")
        counts["attributed_requests"] += n
        if t is not None:
            counts["known_tokens"] += t
        elif n > 0:
            counts["paid_actions_without_token_report"] += 1

    for row in records:
        ms, kind = row["ms"], row["kind"]
        if not uint(ms) or ms < last_ms:
            raise ValueError("ms must be monotonic within one recording")
        last_ms = ms
        if first is None and kind != "begin":
            raise ValueError("missing recording header")
        if kind == "begin":
            if first is not None or row.get("schema") not in (SCHEMA, OLD_SCHEMA):
                raise ValueError("wrong schema or concatenated recordings")
            first = row["health"]
            continue
        if last is not None:
            raise ValueError("data after end of recording")
        if kind == "end":
            last, last_reason = row["health"], row.get("reason")
            continue
        if kind == "drain_attribution":
            if drain_info is not None or not end_of_battle:
                raise ValueError("unexpected drain attribution")
            drain_info = row
            continue
        event_id = row["event_id"]
        if not uint(event_id):
            raise ValueError("invalid SSE event ID")
        if event_id <= last_event:
            counts["repeat_or_late_events_skipped"] += 1
            continue
        last_event = event_id  # gaps are normal; don't infer losses from them
        if end_of_battle and kind in {"stream_ready", "combat_started"}:
            raise ValueError("recording crossed into a second combat scope")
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
                if end_of_battle and drain_info is None and row.get("source") in AI:
                    late[decision_id] = row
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
            account(row)
            if window is not None:
                if row["action"] in actions and row["action"] in COMBAT:
                    latencies.append(ms - window)
                    window = None
                else:
                    abandon()
    abandon()
    if first is None:
        raise ValueError("empty recording")
    confirmed = set()
    if drain_info is not None:
        ids = drain_info.get("confirmed_decision_ids")
        if not isinstance(ids, list) or not all(uint(i) and i in late for i in ids):
            raise ValueError("drain confirmed unobserved decision IDs")
        confirmed = set(ids)
        for i in confirmed:
            account(late[i])
    unresolved = [row for i, row in late.items() if i not in confirmed]
    # Never attribute a receipt posted after combat to a historical action window.
    # A mixed/unknown late receipt can make combat totals incomplete.
    delta = None
    if last and first.get("process_id") is not None and first.get("process_id") == last.get("process_id"):
        a, b = first.get("session_requests"), last.get("session_requests")
        if uint(a) and uint(b) and b >= a:
            delta = b - a
    return {
        "full_combat_boundaries_observed": start_of_battle and end_of_battle,
        "recording_finished": last_reason == "combat_ended",
        "opening_to_first_success_receipt_ms": {
            "samples": len(latencies), "p50": percentile(latencies, .5), "p95": percentile(latencies, .95),
            "observed_opens": counts["observed_opens"],
            "unmatched_opens": counts["unmatched_observed_opens"]},
        "accepted_ai_actions": counts["accepted_ai_actions"],
        "accepted_ai_attributed_requests": counts["attributed_requests"],
        "accepted_ai_reported_tokens_subtotal": counts["known_tokens"],
        "accepted_ai_total_tokens": None if counts["paid_actions_without_token_report"] or unresolved else counts["known_tokens"],
        "receipt_coverage": "observed_only; delayed batches and missed windows are possible",
        "late_receipts_observed": len(late),
        "late_receipts_attributed": len(confirmed),
        "late_receipts_unattributed": len(unresolved),
        "drain_status": None if drain_info is None else drain_info.get("reason"),
        "drain_lookup_available": None if drain_info is None else drain_info.get("lookup_available"),
        "paid_actions_without_token_report": counts["paid_actions_without_token_report"],
        "session_requests_delta_for_whole_capture": delta,
        "required_human_coordination_commands_observed": required_commands,
        "non_builtin_decisions_skipped": counts["non_builtin_decisions"],
        "repeat_or_late_events_skipped": counts["repeat_or_late_events_skipped"],
        "repeat_or_late_decisions_skipped": counts["repeat_or_late_decisions_skipped"],
    }


WAIT_REASONS = {"possible_support": "support_wait", "settle": "settle", "backoff": "backoff", "pacing": "pacing"}
AI_TRACE = {"local", "model", "jev"}
TRACE_SCHEMA = "sts2-coop-trace-v1"
TRACE_MARKER = "STS2_COOP_TRACE_V1 "
MAX_BYTES = 4 * 1024 * 1024
TRACE_KINDS = set(("begin select instruction request response fallback wait resume candidate assignment "
                   "adjust attempt guard dispatch returned receipt aborted dedup finish").split())
TRACE_CODES = set(("ready timeout jev model vision returned interrupted canceled failed retry low_confidence "
                   "unavailable possible_support settle backoff pacing rate_limited elapsed focus_fire target_announce setup vulnerable lethal "
                   "scope_unknown validated not_dispatched no_action completed card_gone card_unplayable "
                   "target_gone tactical_changed illegal_action screen_changed turn_changed new_cards took_damage "
                   "enemies_changed intent_changed pending_choice unsettled rejected outcome_unknown "
                   "player_instruction disabled pending").split())
OP_KINDS = set("request response wait resume attempt guard dispatch returned receipt aborted".split())


def clean_trace(doc):
    """Allowlist at the file boundary too. An older /diagnostics returns unrelated human-readable text."""
    if not isinstance(doc, dict) or doc.get("schema") != TRACE_SCHEMA:
        raise ValueError("unsupported companion trace (need sts2-coop-trace-v1)")
    session = doc.get("session")
    if not isinstance(session, str) or len(session) != 32 or any(c not in "0123456789abcdef" for c in session):
        raise ValueError("invalid recording session")
    events = doc.get("events")
    if not isinstance(events, list) or len(events) > 4096:
        raise ValueError("missing or oversized event list")
    if not all(uint(doc.get(k)) and doc[k] < 2**63 for k in ("last", "dropped")) or doc["last"] < doc["dropped"]:
        raise ValueError("invalid ring bounds")
    safe = []
    for e in events:
        if not isinstance(e, dict) or e.get("session", session) != session:
            raise ValueError("mixed recording sessions")
        row = {k: e[k] for k in ("seq", "us", "run", "battle", "turn", "decision", "op", "step",
                                  "requests", "cid", "target", "original") if k in e}
        if (not all(uint(v) and v < 2**63 for v in row.values())
                or not doc["dropped"] < row.get("seq", 0) <= doc["last"]
                or not row.get("decision") or "us" not in row
                or any(k in row and not row[k] for k in ("run", "battle", "op", "step"))):
            raise ValueError("invalid event identity or clock")
        for k, values in (("kind", TRACE_KINDS), ("source", AI_TRACE), ("action", COMBAT | {"other"}),
                          ("outcome", TRACE_CODES)):
            if k not in e and k in ("action", "outcome"):
                continue
            if not isinstance(e.get(k), str) or e[k] not in values:
                raise ValueError("unexpected trace code")
            row[k] = e[k]
        if (row["kind"] in OP_KINDS) != ("op" in row):
            raise ValueError("missing or misplaced operation id")
        if "view" in e:
            v = e["view"]
            if not isinstance(v, dict) or type(v.get("settled")) is not bool:
                raise ValueError("invalid public view")
            view = {"settled": v["settled"]}
            if v["settled"]:
                for key in ("strength", "vulnerable", "enemy", "hp", "block", "after_block"):
                    if key in v and type(v[key]) is int and abs(v[key]) < 2**63:
                        view[key] = v[key]
                for key in ("kills", "alive"):
                    if type(v.get(key)) is bool:
                        view[key] = v[key]
                if v.get("card") in ("STRIKE", "BASH", "INFLAME", "DEFEND", "other"):
                    view["card"] = v["card"]
            row["view"] = view
        safe.append(row)
    return {"schema": TRACE_SCHEMA, "session": session, "dropped": doc["dropped"],
            "last": doc["last"], "events": safe}


def export_trace(port, path):
    """A single backfill from the companion's ring. No subscriptions, writes to the game or retries."""
    if health(port).get("instance_role") != "companion":
        raise ValueError("expected companion instance, check the port")
    c = HTTPConnection("127.0.0.1", port, timeout=5)
    try:
        c.request("GET", "/diagnostics?coop=1")
        r = c.getresponse()
        if r.status != 200 or r.getheader("Content-Type", "").split(";")[0] != "application/json":
            raise ValueError(f"companion trace unavailable (HTTP {r.status}), check mod version and STS2_COOP_TRACE")
        raw = r.read(MAX_BYTES + 1)
        if len(raw) > MAX_BYTES:
            raise ValueError("trace too large")
        data = clean_trace(json.loads(raw))
    finally:
        c.close()
    payload = json.dumps(data, separators=(",", ":")).encode("ascii")
    if len(payload) > MAX_BYTES:
        raise ValueError("trace too large")
    with path.open("xb") as out:
        out.write(payload)
    return data


def load_trace(path):
    with path.open("rb") as src:
        raw = src.read(MAX_BYTES + 1)
    if len(raw) > MAX_BYTES:
        raise ValueError("trace too large")
    text = raw.decode("utf-8-sig")
    lines = [s[len(TRACE_MARKER):] for s in text.splitlines() if s.startswith(TRACE_MARKER)]
    if len(lines) > 1:
        raise ValueError("multiple exports; replay one session at a time")
    try:
        return json.loads(lines[0] if lines else text)
    except json.JSONDecodeError:
        raise ValueError("missing or truncated trace; use export or a complete diagnostics copy") from None


def _duration(start, end):
    if start and end and start["seq"] < end["seq"] and start["us"] <= end["us"]:
        return (end["us"] - start["us"]) / 1000
    return None


def _stats(samples):
    return {"samples": len(samples), "p50": percentile(samples, .5), "p95": percentile(samples, .95)}


def _operation(rows, scoped, counts, samples, finish):
    """Match only within (session,run,battle,turn,decision,op). Never pair by proximity or action name."""
    parts = {}
    bad = False
    for row in rows:
        kind = row["kind"]
        if kind in parts:
            if kind == "receipt" and parts[kind].get("outcome") == row.get("outcome"):
                counts["duplicate_receipts"] += 1
                continue
            bad = True
        parts[kind] = row
    first = rows[0]
    line = {"op": first["op"], "source": first["source"], "kind": first["kind"]}
    line["step"] = first.get("step")
    if len({(e["source"], e.get("step")) for e in rows}) != 1:
        bad = True
    if first["kind"] in ("wait", "request"):
        is_wait = first["kind"] == "wait"
        end = parts.get("resume" if is_wait else "response")
        name = WAIT_REASONS.get(first.get("outcome")) if is_wait else first.get("outcome")
        if not name or (not is_wait and name not in ("jev", "model", "vision")):
            bad = True
        if len(parts) != 2 or not end or bad or not scoped:
            counts["incomplete_operations"] += 1
            return dict(line, ms=None, outcome="unknown")
        ms = _duration(first, end)
        if ms is not None:
            samples[name].append(ms)
        return dict(line, why=first.get("outcome"), ms=ms, outcome=end.get("outcome"))
    attempt, sent, returned, receipt, aborted = (parts.get(k) for k in
                                                 ("attempt", "dispatch", "returned", "receipt", "aborted"))
    guard = parts.get("guard")
    if guard:
        counts["guard_rejected"] += 1
    line.update(action=(attempt or {}).get("action"), cid=(sent or attempt or {}).get("cid"),
                target=(sent or attempt or {}).get("target"), view=(sent or guard or {}).get("view"),
                dispatch_to_receipt_ms=None, outcome="unknown")
    if attempt and sent and any(k in attempt and attempt[k] != sent.get(k) for k in ("cid", "target")):
        bad = True
    if receipt and finish and receipt["seq"] > finish["seq"]:
        counts["late_receipts"] += 1
        line["late"] = True
    if not bad and scoped and attempt and first == attempt:
        if aborted and list(parts) in (["attempt", "aborted"], ["attempt", "dispatch", "aborted"],
                                       ["attempt", "guard", "aborted"]):
            if sent:
                counts["missing_receipts"] += 1
            return dict(line, outcome=aborted.get("outcome"))
        if (not sent and receipt and receipt.get("outcome") == "rejected" and list(parts) in
                (["attempt", "returned", "receipt"], ["attempt", "guard", "returned", "receipt"])):
            return dict(line, outcome="rejected")
        if (list(parts) == ["attempt", "dispatch", "returned", "receipt"]
                and sent.get("outcome") == "validated" and receipt.get("outcome") in
                ("completed", "pending", "rejected", "outcome_unknown")):
            ms = _duration(sent, returned)
            samples["dispatch_to_receipt"].append(ms)
            return dict(line, dispatch_to_receipt_ms=ms, outcome=receipt["outcome"])
    if sent and not receipt:
        counts["missing_receipts"] += 1
    if receipt:
        counts["unmatched_receipts"] += 1
    counts["incomplete_operations"] += 1
    return line


def replay(doc, required_commands=None):
    """Offline only. Each recording belongs to exactly one game process and one monotonic clock."""
    if required_commands is not None and not uint(required_commands):
        raise ValueError("required command count must be non-negative")
    trace = clean_trace(doc)
    counts, by_seq, groups = Counter(), {}, {}
    samples = {k: [] for k in ("decision", "jev", "model", "vision", *WAIT_REASONS.values(), "dispatch_to_receipt")}
    for row in trace["events"]:
        seq = row["seq"]
        if seq in by_seq:
            if by_seq[seq] != row:
                raise ValueError("conflicting events have the same sequence")
            counts["duplicate_events"] += 1
        else:
            by_seq[seq] = row
    previous = -1
    for seq in sorted(by_seq):
        row = by_seq[seq]
        if row["us"] < previous:
            raise ValueError("non-monotonic process clock")
        previous = row["us"]
        identity = tuple(row.get(k) for k in ("run", "battle", "turn", "decision"))
        groups.setdefault(identity, []).append(row)
    timeline = []
    for identity, rows in groups.items():
        scoped = None not in identity
        begins = [e for e in rows if e["kind"] == "begin"]
        finishes = [e for e in rows if e["kind"] == "finish"]
        begin = begins[0] if len(begins) == 1 else None
        finish = finishes[0] if len(finishes) == 1 else None
        ms = _duration(begin, finish) if scoped else None
        if ms is None:
            counts["incomplete_decisions"] += 1
        else:
            samples["decision"].append(ms)
        if not scoped:
            counts["unknown_scope"] += 1
        ops = {}
        for e in rows:
            if "op" in e:
                ops.setdefault(e["op"], []).append(e)
            elif e["kind"] in ("adjust", "dedup", "fallback", "instruction"):
                counts[e["kind"]] += 1
        operations = [_operation(part, scoped, counts, samples, finish) for part in ops.values()]
        if any(o.get("outcome") in ("outcome_unknown", "pending", "rejected", "not_dispatched", "unknown") for o in operations):
            counts["decisions_with_unconfirmed_actions_or_gaps"] += 1
        timeline.append(dict(zip(("run", "battle", "turn", "decision"), identity),
                             decision_ms=ms, outcome=(finish or {}).get("outcome", "unknown"),
                             requests=(finish or {}).get("requests"), operations=operations, events=rows))
    ranked = sorted((d for d in timeline if d["decision_ms"] is not None), key=lambda d: -d["decision_ms"])
    return {"slowest_decisions": [{k: d[k] for k in ("run", "battle", "turn", "decision", "decision_ms")}
                                  for d in ranked[:3]],
            "reported_requests_subtotal": sum(d["requests"] for d in timeline if d["requests"] is not None),
            "decisions_without_request_count": sum(d["requests"] is None for d in timeline),
            "session": trace["session"], "clock": "game_process_monotonic_us",
            "dropped": trace["dropped"], "missing_events": trace["last"] - trace["dropped"] - len(by_seq),
            "decisions_observed": len(timeline), "counts": dict(counts),
            "timings_ms": {name: _stats(v) for name, v in samples.items()},
            "network_only_ms": None, "first_token_ms": None, "opening_to_first_success_receipt_ms": None,
            "required_human_coordination_commands_observed": required_commands, "timeline": timeline}


def render_replay(result, *, summary=False, decision=None):
    def fmt(x):
        return "?" if x is None else str(x)

    lines = [f"队友战斗回放  决策 {result['decisions_observed']}  已轮转/裁剪 {result['dropped']}  缺失 {result['missing_events']}",
             "单位 ms。问号表示未知。模型计时包含服务处理与客户端开销。纯网络、首 token 和开窗时间未知。",
             "人工确认的必需指令数 " + fmt(result["required_human_coordination_commands_observed"])]
    lines.append(f"已报告请求小计 {result['reported_requests_subtotal']}  请求数未知的决策 {result['decisions_without_request_count']}")
    if result["slowest_decisions"]:
        lines.append("最慢决策  " + "  ".join(f"#{d['decision']} {d['decision_ms']}ms" for d in result["slowest_decisions"]))
    if not result["timeline"]:
        lines.append("未录到战斗决策。请检查队友端口、自动出牌与导出时机。")
    if result["counts"]:
        lines.append("事件统计  " + "  ".join(f"{k}={v}" for k, v in result["counts"].items()))
    for name, label in (("decision", "整次决策"), ("jev", "Jev"), ("model", "主模型"),
                        ("vision", "视觉"), ("support_wait", "等待支援"), ("settle", "等游戏可操作"),
                        ("pacing", "模型请求间隔"), ("backoff", "限流退避"), ("dispatch_to_receipt", "派发至返回")):
        stats = result["timings_ms"][name]
        if stats["samples"]:
            lines.append(f"{label}  n={stats['samples']}  p50={stats['p50']}  p95={stats['p95']}")
    if summary:
        return "\n".join(lines)
    if decision is not None and not any(d["decision"] == decision for d in result["timeline"]):
        raise ValueError("decision not present in this export")
    for d in result["timeline"]:
        if decision is not None and d["decision"] != decision:
            continue
        key = "/".join(fmt(d[k]) for k in ("run", "battle", "turn", "decision"))
        lines.append(f"局/战/回合/决策 {key}  {d['outcome']}  总耗时 {fmt(d['decision_ms'])}  请求 {fmt(d['requests'])}")
        ops = {o["op"]: o for o in d["operations"]}
        for e in d["events"]:
            kind = e["kind"]
            if kind in ("request", "wait", "attempt"):
                op = ops[e["op"]]
                prefix = f"  #{op['op']} {op['source']} "
                if kind == "attempt":
                    v = op.get("view") or {}
                    facts = " ".join(f"{k}={val}" for k, val in v.items())
                    lines.append(prefix + f"{op.get('action')} cid={fmt(op.get('cid'))} 目标={fmt(op.get('target'))} "
                                 + f"{facts} → {op['outcome']} 派发至返回 {fmt(op.get('dispatch_to_receipt_ms'))}")
                else:
                    reason = "" if op.get("why") == op["source"] else fmt(op.get("why")) + " "
                    lines.append(prefix + f"{reason}{fmt(op.get('ms'))} {fmt(op.get('outcome'))}")
            elif kind in ("adjust", "dedup", "assignment", "instruction", "fallback", "candidate"):
                desc = " ".join(f"{k}={e[k]}" for k in ("cid", "original", "target", "outcome") if k in e)
                if kind == "candidate":
                    desc += " " + " ".join(f"{k}={v}" for k, v in e.get("view", {}).items())
                lines.append(f"  {kind} {desc}")
    return "\n".join(lines)


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__)
    subs = ap.add_subparsers(dest="command", required=True)
    rec = subs.add_parser("record", help="read-only; stops after first combat and a bounded receipt drain, or Ctrl+C")
    rec.add_argument("--port", type=int, required=True, help="actual local companion API port, not the host")
    rec.add_argument("--role", choices=("companion", "human"), default="companion")
    rec.add_argument("path", type=Path)
    rep = subs.add_parser("report", help="summarize a previously recorded file offline")
    rep.add_argument("path", type=Path)
    rep.add_argument("--required-commands", type=int, default=None, help="only if a human actually counted them")
    export = subs.add_parser("export", help="save recent companion decisions after play (loopback, read-only)")
    export.add_argument("--port", type=int, required=True)
    export.add_argument("path", type=Path)
    play = subs.add_parser("replay", help="offline analysis of an export or saved diagnostics text")
    play.add_argument("path", type=Path)
    view = play.add_mutually_exclusive_group()
    view.add_argument("--json", action="store_true", help="include all sanitized events, timings and operation ids")
    view.add_argument("--summary", action="store_true", help="show totals and slowest decisions only")
    view.add_argument("--decision", type=int, help="show totals and details of one decision")
    play.add_argument("--required-commands", type=int, default=None)
    args = ap.parse_args(argv)
    try:
        if args.command in ("record", "export"):
            if not 1 <= args.port <= 65535:
                raise ValueError("port outside 1..65535")
            if args.command == "record":
                record(args.port, args.path, args.role)
            else:
                data = export_trace(args.port, args.path)
                print(f"已导出 {len(data['events'])} 条事件，已轮转 {data['dropped']} 条。")
        elif args.command == "replay":
            result = replay(load_trace(args.path), args.required_commands)
            print(json.dumps(result, indent=2) if args.json else render_replay(result, summary=args.summary, decision=args.decision))
        else:
            with args.path.open(encoding="utf-8") as src:
                print(json.dumps(report((json.loads(s) for s in src if s.strip()),
                                        required_commands=args.required_commands), indent=2))
    except (ValueError, KeyError, TypeError, OSError) as exc:
        ap.exit(2, f"observer: {exc}\n")


if __name__ == "__main__":
    main()
