#!/usr/bin/env python3
"""Offline evaluator for one Amber.Collector run directory (standard library).

Reads observations.jsonl, fixture/truth.jsonl and referenced frames only inside
--run-dir. Optional --ocr-jsonl is also relative to that directory. No network,
Windows API, image capture, OCR engine or discovery model is invoked here.
"""
import argparse
from collections import Counter, defaultdict
from datetime import datetime, timezone
import hashlib
import json
import math
from pathlib import Path, PureWindowsPath
import re
import statistics
import struct
import zlib

TOKEN = re.compile(r"(?<![A-Z0-9_-])SIM-TOKEN-\d{3,}(?![A-Z0-9_-])")
MAX_FILE = 128 * 1024 * 1024
MAX_PIXELS = 4096 * 4096
SCORER_VERSION = "1.0"


def integer(value):
    return isinstance(value, int) and not isinstance(value, bool)


def qpc_value(value):
    return integer(value) and 0 <= value <= (1 << 63) - 1


def reject_constant(value):
    raise ValueError("non-finite JSON value is not allowed: " + value)


def finite_float(value):
    parsed = float(value)
    if not math.isfinite(parsed):
        raise ValueError("JSON number is outside finite numeric range")
    return parsed


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate JSON key: " + key)
        result[key] = value
    return result


def inside(root, relative):
    """Reject drive paths, UNC, traversal and symlinks escaping the run."""
    if not isinstance(relative, str) or not relative or "\x00" in relative:
        raise ValueError("invalid relative path")
    relative = relative.replace("\\", "/")
    if relative.startswith("/") or PureWindowsPath(relative).drive or ".." in relative.split("/"):
        raise ValueError("path must stay inside the selected run directory")
    path = (root / relative).resolve()
    try:
        path.relative_to(root)
    except ValueError:
        raise ValueError("path or symlink escapes selected run directory")
    return path


def read_bytes(root, relative):
    path = inside(root, relative)
    if not path.is_file():
        raise FileNotFoundError(relative)
    if path.stat().st_size > MAX_FILE:
        raise ValueError("file exceeds offline evaluator size limit")
    return path.read_bytes()


def utc_seconds(value):
    if not isinstance(value, str):
        raise ValueError("timestamp must be a string")
    value = value.replace("Z", "+00:00")
    # .NET round-trip timestamps may have seven fractional digits.
    value = re.sub(r"(\.\d{6})\d+", r"\1", value)
    parsed = datetime.fromisoformat(value)
    if parsed.tzinfo is None:
        raise ValueError("timestamp must include a timezone")
    return parsed.timestamp()


def png_diagnostic(data):
    """CRC/structure + exact non-uniform test for non-interlaced 8-bit PNG.

    Supported pixel formats: grayscale, RGB, grayscale-alpha, RGBA. Palette
    and interlaced PNG remain explicitly unassessed rather than guessed.
    Alpha is composited over white solely for this diagnostic.
    """
    info = {"png_structurally_valid": False, "pixel_decode_supported": False,
            "non_uniform_over_white": None, "width": None, "height": None}
    try:
        if not data.startswith(b"\x89PNG\r\n\x1a\n"):
            raise ValueError("PNG signature missing")
        pos, chunks, idat, ihdr, ended = 8, 0, bytearray(), None, False
        while pos < len(data):
            if pos + 12 > len(data):
                raise ValueError("truncated PNG chunk")
            size = struct.unpack(">I", data[pos:pos + 4])[0]
            kind = data[pos + 4:pos + 8]
            if size > MAX_FILE or pos + 12 + size > len(data):
                raise ValueError("invalid PNG chunk length")
            body = data[pos + 8:pos + 8 + size]
            crc = struct.unpack(">I", data[pos + 8 + size:pos + 12 + size])[0]
            if zlib.crc32(kind + body) & 0xffffffff != crc:
                raise ValueError("PNG CRC mismatch")
            if chunks == 0 and kind != b"IHDR":
                raise ValueError("IHDR must be first")
            if kind == b"IHDR":
                if ihdr is not None or size != 13:
                    raise ValueError("invalid IHDR")
                ihdr = struct.unpack(">IIBBBBB", body)
            elif kind == b"IDAT":
                idat.extend(body)
            elif kind == b"IEND":
                if size != 0:
                    raise ValueError("invalid IEND")
                ended = True
            pos += size + 12
            chunks += 1
            if ended:
                break
        if not ended or pos != len(data) or ihdr is None or not idat:
            raise ValueError("incomplete PNG")
        width, height, depth, color, compression, filtering, interlace = ihdr
        info.update(width=width, height=height)
        if width <= 0 or height <= 0 or width * height > MAX_PIXELS:
            raise ValueError("PNG dimensions out of evaluator limits")
        if compression != 0 or filtering != 0:
            raise ValueError("unsupported PNG compression/filter method")
        channels = {0: 1, 2: 3, 4: 2, 6: 4}.get(color)
        if depth != 8 or channels is None or interlace != 0:
            info.update(png_structurally_valid=True, note="pixel format not decoded; non-uniformity unknown")
            return info
        stride = width * channels
        expected = (stride + 1) * height
        decoder = zlib.decompressobj()
        raw = decoder.decompress(bytes(idat), expected + 1)
        if len(raw) != expected or not decoder.eof or decoder.unused_data or decoder.unconsumed_tail:
            raise ValueError("PNG decoded length/stream mismatch")
        previous = bytearray(stride)
        first_color, non_uniform = None, False
        for y in range(height):
            offset = y * (stride + 1)
            mode = raw[offset]
            row = bytearray(raw[offset + 1:offset + 1 + stride])
            if mode > 4:
                raise ValueError("invalid PNG row filter")
            for x in range(stride):
                left = row[x - channels] if x >= channels else 0
                above = previous[x]
                upper_left = previous[x - channels] if x >= channels else 0
                if mode == 1:
                    predictor = left
                elif mode == 2:
                    predictor = above
                elif mode == 3:
                    predictor = (left + above) // 2
                elif mode == 4:
                    p = left + above - upper_left
                    distances = (abs(p - left), abs(p - above), abs(p - upper_left))
                    predictor = (left, above, upper_left)[distances.index(min(distances))]
                else:
                    predictor = 0
                row[x] = (row[x] + predictor) & 255
            for x in range(0, stride, channels):
                pixel = row[x:x + channels]
                rgb = tuple(pixel[:3]) if color in (2, 6) else (pixel[0],) * 3
                alpha = pixel[-1] if color in (4, 6) else 255
                rendered = tuple((c * alpha + 255 * (255 - alpha) + 127) // 255 for c in rgb)
                if first_color is None:
                    first_color = rendered
                elif rendered != first_color:
                    non_uniform = True
            previous = row
        info.update(png_structurally_valid=True, pixel_decode_supported=True, non_uniform_over_white=non_uniform)
    except (ValueError, struct.error, zlib.error) as error:
        info["error"] = str(error)
    return info


class Evaluation:
    def __init__(self, run_dir, clock_tolerance_ms=250):
        raw_path = str(run_dir)
        if raw_path.startswith(("\\\\", "//")) or re.match(r"^[A-Za-z][A-Za-z0-9+.-]*://", raw_path):
            raise ValueError("run directory must be local; UNC and URL roots are refused before filesystem access")
        if isinstance(clock_tolerance_ms, bool) or not isinstance(clock_tolerance_ms, (int, float)) or not math.isfinite(clock_tolerance_ms) or not 0 <= clock_tolerance_ms <= 10000:
            raise ValueError("clock tolerance must be finite and within 0..10000 ms")
        self.root = Path(run_dir).resolve()
        if not self.root.is_dir():
            raise ValueError("run directory does not exist")
        self.tolerance = clock_tolerance_ms / 1000
        self.issues = []

    def issue(self, code, detail, scope="timing", severity="error"):
        self.issues.append({"code": code, "detail": detail, "scope": scope, "severity": severity})

    def rows(self, relative, scope):
        try:
            raw = read_bytes(self.root, relative).decode("utf-8-sig")
        except (OSError, ValueError, UnicodeError) as error:
            self.issue("input_unreadable", "%s: %s" % (relative, error), scope)
            return []
        rows = []
        for line_number, line in enumerate(raw.splitlines(), 1):
            if not line.strip():
                self.issue("blank_jsonl_line", "%s:%d" % (relative, line_number), scope, "warning")
                continue
            try:
                row = json.loads(line, object_pairs_hook=unique_object, parse_constant=reject_constant, parse_float=finite_float)
                if not isinstance(row, dict):
                    raise ValueError("row must be an object")
                rows.append(row)
            except (ValueError, json.JSONDecodeError) as error:
                self.issue("invalid_jsonl", "%s:%d: %s" % (relative, line_number, error), scope)
        return rows

    def validate_stream(self, rows, source, name, body_key, utc_key):
        previous_seq, previous_ticks = 0, None
        sessions, frequencies, origins = set(), set(), []
        good = []
        if not rows:
            self.issue("empty_stream", name)
        for line, row in enumerate(rows, 1):
            where = "%s row %d" % (name, line)
            valid = True
            if not integer(row.get("schema_version")) or row.get("schema_version") != 1 or row.get("source") != source:
                self.issue("schema_or_source_mismatch", where)
                valid = False
            session = row.get("session")
            if not isinstance(session, str) or not re.fullmatch(r"[a-fA-F0-9]{32}", session):
                self.issue("invalid_session", where)
                valid = False
            else:
                sessions.add(session)
            frequency, ticks, seq = row.get("mono_frequency"), row.get("mono_ticks"), row.get("seq")
            if not qpc_value(frequency) or frequency == 0 or not qpc_value(ticks):
                self.issue("invalid_qpc", where)
                valid = False
            else:
                frequencies.add(frequency)
                if previous_ticks is not None and ticks < previous_ticks:
                    self.issue("qpc_goes_backwards", where)
                previous_ticks = ticks
                if "mono_ns" in row and (not integer(row["mono_ns"]) or abs(row["mono_ns"] - ticks * 1e9 / frequency) > 1e6):
                    self.issue("redundant_mono_ns_conflict", where)
                try:
                    origins.append(utc_seconds(row.get(utc_key)) - ticks / frequency)
                except (ValueError, OverflowError) as error:
                    self.issue("invalid_utc", where + ": " + str(error))
            if not integer(seq) or seq != previous_seq + 1:
                self.issue("sequence_gap_duplicate_or_reorder", where)
            if not integer(seq):
                valid = False
            if integer(seq):
                previous_seq = seq
            if not isinstance(row.get("kind"), str) or not isinstance(row.get(body_key), dict):
                self.issue("invalid_record_body", where)
                valid = False
            if valid:
                good.append(row)
        if len(sessions) != 1 or len(frequencies) != 1:
            self.issue("mixed_session_or_frequency", name)
        if origins and max(origins) - min(origins) > self.tolerance:
            self.issue("wall_qpc_clock_discontinuity", name)
        return good, sessions, frequencies, origins

    def intervals(self, truth, frequency):
        opened, counts, occurrences = {}, Counter(), []
        for row in truth:
            if row["kind"] not in ("token_shown", "token_hidden"):
                continue
            body, ticks = row["data"], row["mono_ticks"]
            token = body.get("state_token")
            if not isinstance(token, str) or TOKEN.fullmatch(token) is None:
                self.issue("invalid_truth_token", "truth seq %s" % row["seq"])
                continue
            if row["kind"] == "token_shown":
                if token in opened:
                    self.issue("overlapping_same_token_occurrence", token)
                    continue
                counts[token] += 1
                occurrence = {"token": token, "occurrence": counts[token], "shown_seq": row["seq"],
                              "shown_ticks": ticks, "hidden_ticks": None, "actual_logged_duration_ms": None,
                              "requested_duration_ms_metadata_only": body.get("requested_duration_ms"),
                              "uia_strict_snapshot_seqs": [], "uia_ambiguous_snapshot_seqs": [],
                              "ocr_strict_snapshot_seqs": [], "ocr_ambiguous_snapshot_seqs": []}
                occurrences.append(occurrence)
                opened[token] = occurrence
            else:
                occurrence = opened.pop(token, None)
                if occurrence is None:
                    self.issue("hidden_without_shown", "%s seq %s" % (token, row["seq"]))
                    continue
                if ticks <= occurrence["shown_ticks"]:
                    self.issue("nonpositive_truth_interval", token)
                occurrence["hidden_ticks"] = ticks
                occurrence["hidden_seq"] = row["seq"]
                occurrence["actual_logged_duration_ms"] = (ticks - occurrence["shown_ticks"]) * 1000 / frequency if frequency else None
        for token in opened:
            self.issue("unclosed_truth_window", token + ": no duration inferred from requested metadata", "truth_completeness", "warning")
        return occurrences

    def check_frame(self, row, referenced):
        payload = row["payload"]
        relative = payload.get("relative_frame_path")
        item = {"snapshot_seq": row["seq"], "relative_path": relative, "exists": False,
                "sha256_matches_journal": False, "ocr_result_supplied": False,
                "png_structurally_valid": False, "non_uniform_over_white": None, "dimensions_match_journal": False}
        try:
            path = inside(self.root, relative)
            if not str(relative).replace("\\", "/").startswith("frames/"):
                raise ValueError("snapshot must reference frames/ inside selected run")
            key = path.relative_to(self.root).as_posix()
            if key in referenced:
                self.issue("duplicate_frame_reference", key, "frames")
            referenced.add(key)
            item["relative_path"] = key
            item["exists"] = path.is_file()
            data = read_bytes(self.root, key)
            digest = hashlib.sha256(data).hexdigest()
            item["actual_sha256"] = digest
            item["sha256_matches_journal"] = payload.get("sha256") == digest
            if not item["sha256_matches_journal"]:
                self.issue("frame_sha256_mismatch", key, "frames")
            item.update(png_diagnostic(data))
            if not item["png_structurally_valid"]:
                self.issue("invalid_png", key + ": " + item.get("error", "unknown error"), "frames")
            item["dimensions_match_journal"] = all(integer(payload.get(key)) and 0 < payload[key] <= 4096 and item[key] == payload[key] for key in ("width", "height"))
            if not item["dimensions_match_journal"]:
                self.issue("frame_dimensions_mismatch", key, "frames")
            if item["non_uniform_over_white"] is False:
                self.issue("uniform_png", key + ": not evidence of a valid scene", "frames", "warning")
        except FileNotFoundError:
            self.issue("missing_frame_reference", str(relative), "frames")
        except (OSError, ValueError, TypeError) as error:
            self.issue("unsafe_or_unreadable_frame_reference", "%s: %s" % (relative, error), "frames")
        return item

    def match(self, occurrences, token, start, end, seq, channel):
        matched = False
        for occurrence in occurrences:
            if occurrence["token"] != token or occurrence["hidden_ticks"] is None:
                continue
            shown, hidden = occurrence["shown_ticks"], occurrence["hidden_ticks"]
            # Visibility is [shown, hidden). A sampling interval ending exactly
            # at hidden is a boundary ambiguity, never a strict contained hit.
            if shown <= start <= end < hidden:
                occurrence[channel + "_strict_snapshot_seqs"].append(seq)
                matched = True
            elif start <= hidden and end >= shown:
                occurrence[channel + "_ambiguous_snapshot_seqs"].append(seq)
                matched = True
        return matched

    def run(self, ocr_relative=None):
        observations = self.rows("observations.jsonl", "timing")
        truth = self.rows("fixture/truth.jsonl", "timing")
        observations, obs_sessions, obs_freqs, obs_origins = self.validate_stream(observations, "windows_uia_printwindow", "observations", "payload", "utc")
        truth, truth_sessions, truth_freqs, truth_origins = self.validate_stream(truth, "synthetic_fixture_truth", "truth", "data", "wall_utc")
        if obs_sessions != truth_sessions or len(obs_sessions) != 1:
            self.issue("cross_stream_session_mismatch", "observations and truth must be from the same collector-launched session")
        if obs_freqs != truth_freqs or len(obs_freqs) != 1:
            self.issue("cross_stream_frequency_mismatch", "no conversion or guessed clock offset applied")
        if obs_origins and truth_origins and abs(statistics.median(obs_origins) - statistics.median(truth_origins)) > self.tolerance:
            self.issue("cross_stream_clock_origin_mismatch", "same frequency alone does not establish aligned QPC clocks")
        frequency = next(iter(obs_freqs)) if len(obs_freqs) == 1 and obs_freqs == truth_freqs else None
        session = next(iter(obs_sessions)) if len(obs_sessions) == 1 else None
        occurrences = self.intervals(truth, frequency)
        frames, referenced, snapshots, sightings = [], set(), {}, []
        ignored_hidden, ignored_unknown_visibility = 0, 0
        for row in observations:
            if row["kind"] != "snapshot":
                continue
            payload, seq = row["payload"], row["seq"]
            fields = [payload.get(k) for k in ("uia_start_ticks", "uia_end_ticks", "capture_start_ticks", "capture_end_ticks")]
            if not all(qpc_value(x) for x in fields) or fields != sorted(fields) or fields[-1] > row["mono_ticks"]:
                self.issue("snapshot_interval_order_invalid", "snapshot seq %s" % seq)
                continue
            uia_start, uia_end, capture_start, capture_end = fields
            callback = payload.get("trigger_callback_ticks")
            if not qpc_value(callback) or callback > uia_start:
                self.issue("callback_clock_invalid", "snapshot seq %s" % seq)
            if payload.get("uia_and_frame_atomic") is not False:
                self.issue("atomic_snapshot_contract_invalid", "snapshot seq %s" % seq)
            if payload.get("backend") != "PrintWindow_PW_CLIENTONLY":
                self.issue("snapshot_backend_mismatch", "snapshot seq %s" % seq)
            try:
                capture_origin = utc_seconds(payload.get("capture_start_utc")) - capture_start / frequency if frequency else None
                if capture_origin is not None and obs_origins and abs(capture_origin - statistics.median(obs_origins)) > self.tolerance:
                    self.issue("capture_utc_qpc_mismatch", "snapshot seq %s" % seq)
            except (ValueError, OverflowError) as error:
                self.issue("invalid_capture_utc", "snapshot seq %s: %s" % (seq, error))
            if not integer(payload.get("control_epoch")) or payload["control_epoch"] < 0:
                self.issue("invalid_control_epoch", "snapshot seq %s" % seq)
            elements = payload.get("elements")
            if not isinstance(elements, list):
                self.issue("invalid_elements", "snapshot seq %s" % seq)
                elements = []
            tokens = set()
            for element in elements:
                if not isinstance(element, dict):
                    self.issue("invalid_element", "snapshot seq %s" % seq)
                    continue
                visibility = element.get("is_offscreen")
                if visibility is True:
                    ignored_hidden += 1
                    continue
                if visibility is not False:
                    ignored_unknown_visibility += 1
                    self.issue("missing_or_invalid_visibility", "snapshot seq %s: ignored element" % seq, "uia", "warning")
                    continue
                for key in ("name", "value"):
                    text = element.get(key)
                    if isinstance(text, str):
                        tokens.update(TOKEN.findall(text))
            for token in sorted(tokens):
                if not self.match(occurrences, token, uia_start, uia_end, seq, "uia"):
                    sightings.append({"channel": "uia", "token": token, "snapshot_seq": seq, "reason": "outside every closed truth window or no matching truth token"})
            frame = self.check_frame(row, referenced)
            frames.append(frame)
            if isinstance(frame["relative_path"], str):
                snapshots[frame["relative_path"]] = (row, frame)
        orphan_frames = []
        try:
            frames_dir = inside(self.root, "frames")
        except ValueError as error:
            self.issue("escaped_frames_directory", str(error), "frames")
            frames_dir = None
        if frames_dir is not None and frames_dir.is_dir():
            for candidate in frames_dir.iterdir():
                if candidate.suffix.lower() not in (".png", ".partial"):
                    continue
                relative = "frames/" + candidate.name
                try:
                    canonical_relative = inside(self.root, relative).relative_to(self.root).as_posix()
                except ValueError:
                    self.issue("escaped_frame_symlink", relative, "frames")
                    continue
                if canonical_relative not in referenced:
                    orphan_frames.append(relative)
                    self.issue("orphan_frame", relative, "frames", "warning")
        ocr_records = 0
        if ocr_relative:
            for record in self.rows(ocr_relative, "ocr"):
                ocr_records += 1
                if not integer(record.get("schema_version")) or record.get("schema_version") != 1 or record.get("source") != "offline_frame_ocr" or record.get("session") != session or not isinstance(record.get("engine"), str) or not record["engine"] or not isinstance(record.get("text"), str):
                    self.issue("invalid_ocr_contract", "OCR record %d" % ocr_records, "ocr")
                    continue
                relative = record.get("relative_frame_path")
                try:
                    relative = inside(self.root, relative).relative_to(self.root).as_posix()
                except (ValueError, TypeError) as error:
                    self.issue("unsafe_ocr_reference", str(error), "ocr")
                    continue
                if relative not in snapshots:
                    self.issue("missing_ocr_snapshot_reference", relative, "ocr")
                    continue
                row, frame = snapshots[relative]
                if record.get("frame_sha256") != frame.get("actual_sha256") or not frame.get("sha256_matches_journal") or not frame.get("png_structurally_valid") or not frame.get("dimensions_match_journal"):
                    self.issue("ocr_frame_integrity_mismatch", relative, "ocr")
                    continue
                frame["ocr_result_supplied"] = True
                frame["ocr_engine"] = record["engine"]
                if frame.get("non_uniform_over_white") is not True:
                    self.issue("ocr_on_uniform_or_unassessed_frame", relative + ": token evidence not counted", "ocr")
                    continue
                payload = row["payload"]
                for token in set(TOKEN.findall(record["text"])):
                    if not self.match(occurrences, token, payload["capture_start_ticks"], payload["capture_end_ticks"], row["seq"], "ocr"):
                        sightings.append({"channel": "ocr", "token": token, "snapshot_seq": row["seq"], "reason": "outside every closed truth window or no matching truth token"})
        timing_valid = not any(x["scope"] == "timing" and x["severity"] == "error" for x in self.issues)
        ocr_valid = ocr_relative is not None and not any(x["scope"] == "ocr" and x["severity"] == "error" for x in self.issues)
        closed = [x for x in occurrences if x["hidden_ticks"] is not None]
        channel_metrics = {}
        for channel in ("uia", "ocr"):
            for occurrence in occurrences:
                for category in ("strict", "ambiguous"):
                    key = channel + "_" + category + "_snapshot_seqs"
                    occurrence[key] = sorted(set(occurrence[key]))
            strict = sum(bool(x[channel + "_strict_snapshot_seqs"]) for x in closed)
            ambiguous_only = sum(not x[channel + "_strict_snapshot_seqs"] and bool(x[channel + "_ambiguous_snapshot_seqs"]) for x in closed)
            measured = timing_valid and (channel == "uia" or ocr_valid)
            channel_metrics[channel] = {"evaluated": measured, "strict_occurrences": strict if measured else None,
                                        "boundary_ambiguous_only_occurrences": ambiguous_only if measured else None,
                                        "no_in_window_evidence_occurrences": len(closed) - strict - ambiguous_only if measured else None,
                                        "strict_rate_among_closed_windows": strict / len(closed) if measured and closed else None}
        if not timing_valid:
            for occurrence in occurrences:
                occurrence["temporal_match_status"] = "invalid_clock_or_stream_contract_do_not_interpret_as_hits"
                for channel in ("uia", "ocr"):
                    for category in ("strict", "ambiguous"):
                        key = channel + "_" + category + "_snapshot_seqs"
                        occurrence["unvalidated_" + key] = occurrence[key]
                        occurrence[key] = []
        return {"scorer_version": SCORER_VERSION, "evidence_level": "Offline scoring of supplied run files; scorer self-tests are synthetic fixtures, not Windows runtime measurements.",
                "run_directory": str(self.root), "session": session, "mono_frequency": frequency,
                "valid_for_temporal_scoring": timing_valid, "validation_passed": not any(x["severity"] == "error" for x in self.issues),
                "clock_tolerance_ms": self.tolerance * 1000, "issues": self.issues,
                "truth": {"shown_occurrences": len(occurrences), "closed_windows": len(closed), "unclosed_windows": len(occurrences) - len(closed),
                          "duration_source": "(token_hidden.mono_ticks - token_shown.mono_ticks) / mono_frequency; requested/planned duration never substituted",
                          "timestamp_limit": "Fixture logs occur after control Refresh; these are logged visibility windows, not measured physical display scanout or atomic UIA state."},
                "capture_metrics": channel_metrics, "occurrences": occurrences,
                "uia": {"ignored_offscreen_elements": ignored_hidden, "ignored_unknown_visibility_elements": ignored_unknown_visibility,
                        "snapshot_count": len(frames), "out_of_window_token_sightings": sightings},
                "screenshots": {"referenced": len(frames), "files_present": sum(x["exists"] for x in frames),
                                "structurally_valid_png": sum(x.get("png_structurally_valid", False) for x in frames),
                                "hash_matched": sum(x["sha256_matches_journal"] for x in frames),
                                "decoded_non_uniform": sum(x.get("non_uniform_over_white") is True for x in frames),
                                "ocr_results_supplied_and_hash_linked": sum(x["ocr_result_supplied"] for x in frames),
                                "orphans": orphan_frames, "frames": frames,
                                "limit": "File presence, valid PNG, hash agreement and non-uniform pixels do not prove correct scene content. Optional OCR text is externally supplied, not rerun or independently verified by this scorer."},
                "not_established": ["Windows capture performance or API compatibility by evaluator self-tests", "Exact physical screen visibility or capture instant", "An is_offscreen=false UIA name/value being visibly rendered in the screenshot", "Business/task completion or 95% RPA success", "Correctness of an externally supplied OCR engine"]}


def chinese_summary(report):
    def metric(channel):
        item = report["capture_metrics"][channel]
        if not item["evaluated"]:
            return "未评分（缺少对应证据或时钟/日志校验失败）"
        return "严格命中 %s；仅边界不确定 %s；无窗口内证据 %s" % (item["strict_occurrences"], item["boundary_ambiguous_only_occurrences"], item["no_in_window_evidence_occurrences"])
    images = report["screenshots"]
    lines = ["# 合成工作台离线评分", "", "本工具的回归测试是离线合成夹具，不能当作 Windows 实测结果。当前报告只评价所提供运行目录中的证据。", "",
             "- 时间校验：" + ("通过" if report["valid_for_temporal_scoring"] else "失败，禁止解释为捕获率"),
             "- 真值：%d 次显示，%d 个闭合时间窗，%d 个未闭合时间窗。" % (report["truth"]["shown_occurrences"], report["truth"]["closed_windows"], report["truth"]["unclosed_windows"]),
             "- UIA：" + metric("uia"), "- 截图 OCR：" + metric("ocr"),
             "- 截图：文件存在 %d，PNG结构有效 %d，哈希一致 %d，解码后非单色 %d，附有哈希关联OCR结果 %d。" % (images["files_present"], images["structurally_valid_png"], images["hash_matched"], images["decoded_non_uniform"], images["ocr_results_supplied_and_hash_linked"]),
             "", "严格 UIA 命中要求控件 is_offscreen=false，且完整 UIA 采集区间落在同一 token 的 [shown, hidden) 日志窗口内。接触或跨越边界单列不确定，外层写日志时间不用作采集时刻。重复 token 按每次 shown/hidden 分别计算。", "",
             "实际持续时间来自 shown/hidden 的 QPC 差值；计划的100/300/1200毫秒仅是元数据。未闭合窗口不补造结束时刻，不进入闭合窗口分母。", "",
             "真值时刻是控件 Refresh 后写日志的时刻，不是显示器真实显像时刻；UIA和PNG也不是原子快照。有PNG或图像非单色均不证明内容正确。OCR指标依赖外部提供、与PNG哈希关联的OCR结果，评分器本身未重跑OCR。", "", "## 校验发现", ""]
    lines.extend(["- %s / %s：%s" % (x["severity"], x["code"], x["detail"]) for x in report["issues"]] or ["- 未发现所实现校验范围内的错误。"])
    return "\n".join(lines) + "\n"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run-dir", required=True)
    parser.add_argument("--ocr-jsonl", help="optional path relative to run directory")
    parser.add_argument("--output-prefix", default="evaluation", help="relative output basename inside run directory")
    parser.add_argument("--clock-tolerance-ms", type=float, default=250)
    args = parser.parse_args()
    if not 0 <= args.clock_tolerance_ms <= 10000:
        parser.error("clock tolerance must be 0..10000 ms")
    if re.fullmatch(r"[A-Za-z0-9_-]+", args.output_prefix) is None:
        parser.error("output prefix must be a simple basename containing letters, digits, underscore or dash")
    evaluation = Evaluation(args.run_dir, args.clock_tolerance_ms)
    report = evaluation.run(args.ocr_jsonl)
    if any(inside(evaluation.root, args.output_prefix + suffix).exists() for suffix in (".json", ".md")):
        parser.error("output already exists; choose a new --output-prefix to preserve run evidence")
    for suffix, body in [(".json", json.dumps(report, ensure_ascii=False, indent=2) + "\n"), (".md", chinese_summary(report))]:
        path = inside(evaluation.root, args.output_prefix + suffix)
        if path.name in ("observations.jsonl", "truth.jsonl"):
            parser.error("output must not overwrite input")
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(body, encoding="utf-8")
    print(json.dumps({"output": args.output_prefix, "valid_for_temporal_scoring": report["valid_for_temporal_scoring"],
                      "validation_passed": report["validation_passed"], "capture_metrics": report["capture_metrics"]}, ensure_ascii=False, indent=2))
    return 0 if report["validation_passed"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
