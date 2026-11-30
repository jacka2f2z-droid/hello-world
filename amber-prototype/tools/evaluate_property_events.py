#!/usr/bin/env python3
"""Evaluate synthetic provider-value receipts independently of UIA/PNG coverage.

No capture, model, network, or Windows API is used. The caller declares input
provenance; this script cannot authenticate that a journal came from Windows.
Requires the frozen evaluate_run.py beside this file (publication layout), or
at windows-prototype/tools/evaluate_run.py (local experimental layout).
"""
import argparse
from collections import defaultdict
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import statistics
import sys


def _load_base():
    here = Path(__file__).resolve()
    candidates = [here.with_name("evaluate_run.py")]
    if len(here.parents) > 3:
        candidates.append(here.parents[3] / "tools" / "evaluate_run.py")
    for candidate in candidates:
        if candidate.is_file():
            spec = importlib.util.spec_from_file_location("amber_property_base", candidate)
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            return module, candidate
    raise ImportError("frozen evaluate_run.py is required")


base, BASE_PATH = _load_base()
MAX_INPUT_BYTES = 8 * 1024 * 1024
MAX_LINE_BYTES = 64 * 1024
MAX_VALUE_UTF16 = 512
SOURCE = "windows_uia_property_event"
PROPERTY = "AutomationElementIdentifiers.NameProperty"
TIME_SEMANTICS = "callback_arrival_and_validation_only_not_provider_change_time"
COMMIT_SEMANTICS = "reservation_before_stop_may_finish_existing_write_after_stop_request"
ENVELOPE_KEYS = {"schema_version", "source", "session", "seq", "kind", "utc",
                 "mono_ticks", "mono_frequency", "trigger", "fixture_pid", "window_handle", "payload"}
PAYLOAD_KEYS = {"event_receipt_id", "subscription_generation", "callback_arrival_ticks",
                "callback_arrival_utc", "validation_start_ticks", "validation_end_ticks",
                "enqueued_ticks", "commit_reservation_ticks", "mono_frequency",
                "validated_control_epoch", "automation_id", "runtime_id", "property", "new_value",
                "evidence_type", "provider_change_ticks", "provider_origin_epoch",
                "pixel_visibility_verified", "business_completion_verified", "timestamp_semantics",
                "commit_semantics"}
TICK_FIELDS = ["callback_arrival_ticks", "validation_start_ticks", "validation_end_ticks",
               "enqueued_ticks", "commit_reservation_ticks"]


class PropertyEvaluation(base.Evaluation):
    def __init__(self, run_dir, evidence_origin="synthetic_simulation_only"):
        if evidence_origin not in ("synthetic_simulation_only", "actual_windows_runtime"):
            raise ValueError("unrecognized evidence origin")
        super().__init__(run_dir)
        self.evidence_origin = evidence_origin
        self.input_files = {}

    def rows(self, relative, scope):
        """Bound all input before parsing; do not follow a leaf input symlink."""
        try:
            lexical = self.root / relative
            if lexical.is_symlink():
                raise ValueError("leaf input symlink refused")
            path = base.inside(self.root, relative)
            if not path.is_file():
                raise FileNotFoundError(relative)
            if path.stat().st_size > MAX_INPUT_BYTES:
                raise ValueError("input exceeds 8 MiB limit")
            raw = path.read_bytes()
            if len(raw) > MAX_INPUT_BYTES:
                raise ValueError("input grew beyond 8 MiB limit")
            self.input_files[relative] = {"bytes": len(raw), "sha256": hashlib.sha256(raw).hexdigest()}
            lines = raw.decode("utf-8-sig").splitlines()
        except (OSError, ValueError, UnicodeError) as error:
            self.issue("input_unreadable", relative + ": " + type(error).__name__, scope)
            return []
        result = []
        for number, line in enumerate(lines, 1):
            if not line.strip():
                self.issue("blank_jsonl_line", relative + ":" + str(number), scope, "warning")
                continue
            try:
                line_limit = MAX_LINE_BYTES if relative == "property-events.jsonl" else 1024 * 1024
                if len(line.encode("utf-8")) > line_limit:
                    raise ValueError("line too large")
                item = json.loads(line, object_pairs_hook=base.unique_object,
                                  parse_constant=base.reject_constant, parse_float=base.finite_float)
                if not isinstance(item, dict):
                    raise ValueError("nonobject row")
                result.append(item)
            except (ValueError, UnicodeError, RecursionError):
                self.issue("invalid_jsonl", relative + ":" + str(number), scope)
        return result

    def _payload(self, row, previous_receipt, expected_identity):
        where = "property seq " + str(row.get("seq"))
        p = row["payload"]
        before = len(self.issues)
        def fail(code):
            self.issue(code, where, "property_contract")
        if set(row) != ENVELOPE_KEYS or set(p) != PAYLOAD_KEYS:
            fail("unexpected_or_missing_fields")
        if row.get("kind") != "property_change" or row.get("trigger") != "uia_notice_name":
            fail("invalid_property_kind_or_trigger")
        if not base.integer(row.get("fixture_pid")) or not 0 < row["fixture_pid"] <= (1 << 31) - 1:
            fail("invalid_fixture_pid")
        hwnd = row.get("window_handle")
        if not isinstance(hwnd, str) or re.fullmatch(r"[1-9][0-9]{0,18}", hwnd) is None or int(hwnd) > (1 << 63) - 1:
            fail("invalid_window_handle")
        runtime = p.get("runtime_id")
        if not isinstance(runtime, str) or not 1 <= len(runtime) <= 256 or re.fullmatch(r"-?[0-9]+(?:\.-?[0-9]+)*", runtime) is None:
            fail("invalid_runtime_id")
        elif any(not -(1 << 31) <= int(x) <= (1 << 31) - 1 for x in runtime.split(".")):
            fail("invalid_runtime_id")
        identity = (row.get("fixture_pid"), hwnd, runtime)
        if expected_identity is not None and identity != expected_identity:
            fail("changed_bound_identity")
        receipt = p.get("event_receipt_id")
        if not base.qpc_value(receipt) or receipt <= previous_receipt:
            fail("nonincreasing_event_receipt_id")
        if not base.integer(p.get("subscription_generation")) or p.get("subscription_generation") != 1:
            fail("invalid_subscription_generation")
        if not base.qpc_value(p.get("validated_control_epoch")):
            fail("invalid_validation_epoch")
        if p.get("automation_id") != "notice_text" or p.get("property") != PROPERTY:
            fail("property_not_allowlisted")
        value = p.get("new_value")
        if not isinstance(value, str):
            fail("new_value_must_be_string")
        else:
            try:
                if len(value.encode("utf-16-le")) // 2 > MAX_VALUE_UTF16:
                    fail("new_value_too_long")
            except UnicodeError:
                fail("invalid_value_unicode")
        if p.get("evidence_type") != "provider_reported_property_value":
            fail("invalid_evidence_type")
        if p.get("provider_change_ticks") is not None or p.get("provider_origin_epoch") is not None:
            fail("provider_origin_must_remain_unknown")
        if p.get("pixel_visibility_verified") is not False or p.get("business_completion_verified") is not False:
            fail("unsupported_pixel_or_business_claim")
        if p.get("timestamp_semantics") != TIME_SEMANTICS or p.get("commit_semantics") != COMMIT_SEMANTICS:
            fail("invalid_evidence_semantics")
        freq = row["mono_frequency"]
        if not base.integer(p.get("mono_frequency")) or p.get("mono_frequency") != freq:
            fail("payload_frequency_mismatch")
        ticks = [p.get(key) for key in TICK_FIELDS] + [row["mono_ticks"]]
        if not all(base.qpc_value(t) for t in ticks) or ticks[0] == 0 or ticks != sorted(ticks):
            fail("invalid_callback_validation_commit_order")
        else:
            if (p["enqueued_ticks"] - ticks[0]) * 1000 > freq * 250:
                fail("validation_budget_exceeded")
            if (p["commit_reservation_ticks"] - ticks[0]) * 1000 > freq * 1000:
                fail("commit_age_budget_exceeded")
            try:
                a = base.utc_seconds(p.get("callback_arrival_utc")) - ticks[0] / freq
                b = base.utc_seconds(row.get("utc")) - row["mono_ticks"] / freq
                if abs(a - b) > self.tolerance:
                    fail("callback_wall_qpc_mismatch")
            except (ValueError, OverflowError):
                fail("invalid_callback_utc")
        valid = len(self.issues) == before
        return valid, receipt if base.integer(receipt) else previous_receipt, identity

    def run(self):
        event_rows = self.rows("property-events.jsonl", "property_contract")
        truth_rows = self.rows("fixture/truth.jsonl", "truth")
        observation_rows = self.rows("observations.jsonl", "owned_scope")
        # An enabled channel may legitimately produce an empty journal. Its
        # session cannot then be independently established from event records.
        if event_rows:
            events, event_sessions, event_freqs, event_origins = self.validate_stream(
                event_rows, SOURCE, "property-events", "payload", "utc")
        else:
            events, event_sessions, event_freqs, event_origins = [], set(), set(), []
        truth, truth_sessions, truth_freqs, truth_origins = self.validate_stream(
            truth_rows, "synthetic_fixture_truth", "truth", "data", "wall_utc")
        observations, obs_sessions, obs_freqs, obs_origins = self.validate_stream(
            observation_rows, "windows_uia_printwindow", "observations", "payload", "utc")
        if obs_sessions != truth_sessions or len(obs_sessions) != 1:
            self.issue("observer_truth_session_mismatch", "observations and truth", "owned_scope")
        if obs_freqs != truth_freqs or len(obs_freqs) != 1:
            self.issue("observer_truth_frequency_mismatch", "observations and truth", "owned_scope")
        if obs_origins and truth_origins and abs(statistics.median(obs_origins) - statistics.median(truth_origins)) > self.tolerance:
            self.issue("observer_truth_clock_origin_mismatch", "observations and truth", "owned_scope")
        if event_rows and (event_sessions != truth_sessions or len(event_sessions) != 1):
            self.issue("cross_stream_session_mismatch", "events and truth")
        if event_rows and (event_freqs != truth_freqs or len(event_freqs) != 1):
            self.issue("cross_stream_frequency_mismatch", "events and truth")
        if event_origins and truth_origins and abs(statistics.median(event_origins) - statistics.median(truth_origins)) > self.tolerance:
            self.issue("cross_stream_clock_origin_mismatch", "events and truth")
        starts = [r for r in observations if r["kind"] == "run_start"]
        ready = [r for r in observations if r["kind"] == "observer_ready"]
        ends = [r for r in observations if r["kind"] == "run_end"]
        end = ends[0] if len(ends) == 1 else None
        if len(ends) > 1 or (end is not None and end is not observations[-1]):
            self.issue("duplicate_or_nonterminal_run_end", "observations", "owned_scope")
        start = starts[0] if len(starts) == 1 else None
        if start is None or start["seq"] != 1:
            self.issue("missing_or_duplicate_run_start", "observations", "owned_scope")
        if start is not None:
            p = start["payload"]
            if (p.get("notice_events_enabled") is not True
                or p.get("scope") != "newly_launched_synthetic_fixture_only"
                or p.get("mode") not in ("event", "hybrid")
                or p.get("input_hook") != "none" or p.get("reads_truth") is not False
                or p.get("reads_instrumented_input") is not False):
                self.issue("notice_event_run_scope_not_enabled", "run_start", "owned_scope")
        if len(ready) != 1:
            self.issue("missing_or_duplicate_observer_ready", "observations", "owned_scope")
        elif (ready[0]["payload"].get("property_event_journal") != "property-events.jsonl"
              or ready[0]["payload"].get("property_event_scope") != "owned_notice_text_NameProperty_only"):
            self.issue("observer_property_scope_mismatch", "observer_ready", "owned_scope")
        owned_identities = set()
        for r in observations:
            pid, window = r.get("fixture_pid"), r.get("window_handle")
            if not base.integer(pid) or not 0 < pid <= (1 << 31) - 1:
                self.issue("invalid_observer_pid", "observation seq " + str(r["seq"]), "owned_scope")
                continue
            if not isinstance(window, str) or re.fullmatch(r"0|[1-9][0-9]{0,18}", window) is None or int(window) > (1 << 63) - 1:
                self.issue("invalid_observer_window", "observation seq " + str(r["seq"]), "owned_scope")
                continue
            if window != "0":
                owned_identities.add((pid, window))
            if start is not None and pid != start.get("fixture_pid"):
                self.issue("observer_pid_changed", "observation seq " + str(r["seq"]), "owned_scope")
        owner = next(iter(owned_identities)) if len(owned_identities) == 1 else None
        if owner is None or not any(r["kind"] in ("observer_ready", "snapshot") and
                                    (r.get("fixture_pid"), r.get("window_handle")) == owner for r in observations):
            self.issue("owned_window_not_uniquely_established", "observations", "owned_scope")
        freq = next(iter(truth_freqs)) if len(truth_freqs) == 1 else None
        occurrences = self.intervals(truth, freq)
        by_token = defaultdict(list)
        for item in occurrences:
            by_token[item["token"]].append({key: item.get(key) for key in (
                "occurrence", "shown_seq", "hidden_seq", "shown_ticks", "hidden_ticks", "actual_logged_duration_ms")})
        valid_events, previous_receipt, identity = [], 0, None
        for row in events:
            valid, previous_receipt, this_identity = self._payload(row, previous_receipt, identity)
            if owner is None or this_identity[:2] != owner:
                self.issue("event_owned_window_mismatch", "property seq " + str(row["seq"]), "owned_scope")
                valid = False
            callback = row["payload"].get("callback_arrival_ticks")
            if start is not None and base.qpc_value(callback) and callback < start["mono_ticks"]:
                self.issue("callback_precedes_collector_start", "property seq " + str(row["seq"]), "owned_scope")
                valid = False
            if end is not None and (row["mono_ticks"] > end["mono_ticks"] or
                                    (base.qpc_value(callback) and callback > end["mono_ticks"])):
                self.issue("property_record_after_collector_end", "property seq " + str(row["seq"]), "owned_scope")
                valid = False
            if valid:
                if identity is None:
                    identity = this_identity
                valid_events.append(row)
        contract_valid = not any(x["severity"] == "error" for x in self.issues)
        receipts = defaultdict(list)
        # Refuse to score any partly invalid or clock-misaligned input. Raw row
        # counts remain diagnostic, but malformed input cannot yield good hits.
        if contract_valid:
            for row in valid_events:
                p = row["payload"]
                for token in sorted(set(base.TOKEN.findall(p["new_value"]))):
                    intervals = by_token.get(token, [])
                    tick = p["callback_arrival_ticks"]
                    if len(intervals) > 1:
                        relation = "ambiguous_repeated_truth_token"
                    elif not intervals:
                        relation = "no_truth_token"
                    elif intervals[0]["hidden_ticks"] is None:
                        relation = "unclosed_truth_window"
                    elif tick < intervals[0]["shown_ticks"]:
                        relation = "before_logged_shown"
                    elif tick < intervals[0]["hidden_ticks"]:
                        relation = "within_logged_window"
                    else:
                        relation = "at_or_after_logged_hidden"
                    receipts[token].append({"journal_seq": row["seq"], "event_receipt_id": p["event_receipt_id"],
                        "callback_arrival_ticks": tick, "callback_relation": relation,
                        "validated_control_epoch": p["validated_control_epoch"], "provider_origin_epoch": None,
                        "provider_change_ticks": None})
        per_token = []
        for token in sorted(set(by_token) | set(receipts)):
            known = by_token.get(token, [])
            retained = receipts.get(token, [])
            per_token.append({"token": token, "truth_occurrences": known,
                "unique_token_value_retained": bool(retained) if contract_valid else None,
                "occurrence_attribution": "ambiguous" if len(known) > 1 else ("single_truth_occurrence" if known else "unknown"),
                "receipts": retained, "additional_receipts_not_additional_tasks": max(0, len(retained) - 1)})
        count = sum(bool(receipts.get(t)) for t in by_token) if contract_valid else None
        return {"schema_version": 1, "scorer": "amber_property_event_v1", "validation_passed": contract_valid,
            "evidence_origin": self.evidence_origin, "evidence_origin_is_caller_declared": True,
            "windows_capture_executed_by_evaluator": False, "input_files": self.input_files,
            "base_evaluator_sha256": hashlib.sha256(BASE_PATH.read_bytes()).hexdigest(),
            "session": next(iter(truth_sessions)) if len(truth_sessions) == 1 else None,
            "mono_frequency": freq, "event_stream_identity_available": bool(event_rows),
            "observer_owned_identity": {"fixture_pid": owner[0], "window_handle": owner[1]} if owner else None,
            "collector_lifecycle_end_seen": any(r["kind"] == "run_end" for r in observations),
            "event_rows_read": len(event_rows), "valid_event_rows": len(valid_events),
            "coverage_assessed": contract_valid,
            "unique_truth_tokens": len(by_token), "truth_occurrences": len(occurrences),
            "unique_truth_token_values_retained": count,
            "unique_truth_token_values_missing": len(by_token) - count if count is not None else None,
            "unique_token_value_retention_fraction": count / len(by_token) if count is not None and by_token else None,
            "tokens_with_ambiguous_occurrence_attribution": sum(len(v) > 1 for v in by_token.values()),
            "provider_origin_time_known": False, "provider_origin_epoch_known": False,
            "pixel_visibility_verified": False, "business_completion_verified": False,
            "per_token": per_token, "issues": self.issues,
            "limitations": [
                "Token-value retention is not strict UIA snapshot coverage, pixel visibility, task count, or business success.",
                "Callback time is arrival time. Before-shown callbacks may precede the fixture's post-Refresh log and are not automatically errors.",
                "A repeated truth token remains occurrence-ambiguous even if a callback falls inside one window.",
                "Validated control epoch is a scope check at validation; the provider's originating epoch is unknown.",
                "A structurally valid empty event file shows zero retained values, not verified event delivery completeness.",
                "A valid prefix without run_end can be scored; end_seen only reports a lifecycle marker, not normal completion or overall run success.",
                "This evaluator does not inspect the global OS, callback drops, queue counters, PNGs or business outputs.",
                "Path confinement rejects direct UNC/URL roots, escaping symlinks, and leaf input symlinks; parent mount provenance is not authenticated."]}


def markdown(report):
    lines = ["# Synthetic property-event evaluation", "",
        "Declared origin: " + report["evidence_origin"] + " (caller declaration, not authenticated by this evaluator).",
        "", "Contract valid: " + str(report["validation_passed"]),
        "Unique truth-token values retained: " + str(report["unique_truth_token_values_retained"]) + " / " + str(report["unique_truth_tokens"]),
        "", "Callback arrival is not provider occurrence time, visible pixels, or business success.", "",
        "| Token | Truth occurrences | Value retained | Callback relations |", "| --- | ---: | --- | --- |"]
    for item in report["per_token"]:
        relations = ", ".join(r["callback_relation"] for r in item["receipts"]) or "none"
        lines.append("| %s | %d | %s | %s |" % (item["token"], len(item["truth_occurrences"]), item["unique_token_value_retained"], relations))
    lines += ["", "## Limits", ""] + ["- " + x for x in report["limitations"]]
    lines += ["", "## Validation issues", ""] + ["- " + x["code"] + ": " + x["detail"] for x in report["issues"]]
    return "\n".join(lines) + "\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-dir", required=True)
    parser.add_argument("--evidence-origin", choices=("synthetic_simulation_only", "actual_windows_runtime"),
                        default="synthetic_simulation_only")
    args = parser.parse_args()
    try:
        evaluator = PropertyEvaluation(args.run_dir, args.evidence_origin)
        report = evaluator.run()
        targets = [evaluator.root / "property-event-evaluation.json", evaluator.root / "property-event-evaluation.md"]
        if any(p.exists() or p.is_symlink() for p in targets):
            raise ValueError("refusing to overwrite existing property-event evaluation")
        for path, content in zip(targets, (json.dumps(report, ensure_ascii=False, indent=2) + "\n", markdown(report))):
            with path.open("x", encoding="utf-8") as handle:
                handle.write(content)
        print(json.dumps({"validation_passed": report["validation_passed"], "coverage_assessed": report["coverage_assessed"],
                          "unique_token_values_retained": report["unique_truth_token_values_retained"],
                          "unique_truth_tokens": report["unique_truth_tokens"], "evidence_origin": report["evidence_origin"]}))
        return 0 if report["validation_passed"] else 1
    except (OSError, ValueError) as error:
        print(type(error).__name__ + ": " + str(error), file=sys.stderr)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
