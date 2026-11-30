"""Candidate follow-up cloud experiment. NOT published; separate approval required.

Windows only; builds and runs this repository's synthetic fixtures. Exports only
synthetic evidence in a bounded log payload. No Actions artifact/cache upload.
"""
from pathlib import Path
import base64
import hashlib
import io
import json
import os
import platform
import re
import subprocess
import sys
import time
import zipfile


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def write_json(path, value):
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def main():
    if platform.system() != "Windows":
        print("Windows only; no build or capture performed.", file=sys.stderr)
        return 2
    root = Path(__file__).resolve().parents[1]
    temp = Path(os.environ["RUNNER_TEMP"]).resolve()
    work = temp / ("amber-matrix-" + str(time.time_ns()))
    work.mkdir()
    bundle = work / "bundle"
    runs = work / "runs"
    env = os.environ.copy()
    env.update(DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1",
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_GENERATE_ASPNET_CERTIFICATE="false")
    evidence = {"schema_version": 1, "source": "synthetic_cloud_matrix",
                "scope": "newly_launched_synthetic_fixture_only", "os": platform.platform(),
                "architecture": platform.machine(), "run_id": os.environ.get("GITHUB_RUN_ID"),
                "commit": os.environ.get("GITHUB_SHA"), "started_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
                "business_success_established": False, "evaluations": [], "timeout_cleanup": []}
    deadline = time.monotonic() + 245  # reserve job time for checkout/cleanup/export

    def run_owned(command, limit, check=False, capture=False):
        remaining = deadline - time.monotonic()
        if remaining <= 1:
            raise TimeoutError("Global experiment work budget exhausted")
        process = subprocess.Popen(command, env=env, cwd=work, text=True,
                                   stdout=subprocess.PIPE if capture else None,
                                   stderr=subprocess.PIPE if capture else None)
        try:
            stdout, stderr = process.communicate(timeout=min(limit, remaining))
        except subprocess.TimeoutExpired:
            # taskkill is limited to this live Popen child, never a process name.
            cleanup = {"owned_pid": process.pid, "tree_kill_requested": False,
                       "descendant_cleanup_verified": False}
            try:
                if process.poll() is None:
                    cleanup["tree_kill_requested"] = True
                    killer = Path(os.environ["SystemRoot"]) / "System32/taskkill.exe"
                    kill = subprocess.run([str(killer), "/PID", str(process.pid), "/T", "/F"],
                                          capture_output=True, text=True, timeout=8)
                    cleanup["taskkill_exit_code"] = kill.returncode
                process.communicate(timeout=5)
                cleanup["parent_exited"] = True
            except Exception as error:
                cleanup["cleanup_error"] = type(error).__name__
                if process.poll() is None:
                    process.kill()
            evidence["timeout_cleanup"].append(cleanup)
            raise TimeoutError("Owned process exceeded experiment time budget")
        result = subprocess.CompletedProcess(command, process.returncode, stdout, stderr)
        if check:
            result.check_returncode()
        return result

    failure = None
    try:
        listing = run_owned(["dotnet", "--list-sdks"], 10, check=True, capture=True).stdout
        versions = re.findall(r"^(10\.\d+\.\d+) \[", listing, re.MULTILINE)
        if not versions:
            raise RuntimeError("This experiment requires a preinstalled .NET 10 SDK; none will be installed automatically.")
        selected_sdk = max(versions, key=lambda value: tuple(map(int, value.split('.'))))
        write_json(work / "global.json", {"sdk": {"version": selected_sdk, "rollForward": "disable", "allowPrerelease": False}})
        sdk = run_owned(["dotnet", "--version"], 10, check=True, capture=True).stdout.strip()
        evidence["sdk"] = sdk
        if not sdk.startswith("10."):
            raise RuntimeError("This experiment requires a preinstalled .NET 10 SDK; none will be installed automatically.")
        for name in ("Amber.SyntheticDesk", "Amber.Collector"):
            run_owned(["dotnet", "publish", str(root / name / (name + ".csproj")),
                            "-c", "Release", "-r", "win-x64", "--self-contained", "true",
                            "-p:PublishSingleFile=false", "-o", str(bundle), "-v", "minimal"],
                           80, check=True)
        files = [{"path": p.relative_to(bundle).as_posix(), "sha256": sha(p), "bytes": p.stat().st_size}
                 for p in sorted(bundle.rglob("*")) if p.is_file()]
        write_json(bundle / "bundle-manifest.json", {"schema_version": 1, "target": "win-x64", "files": files})
        matrix = run_owned(["pwsh", "-NoProfile", "-File", str(root / "Run-SyntheticMatrix.ps1"),
                                 "-BundleDirectory", str(bundle), "-OutputDirectory", str(runs),
                                 "-SecondsPerMode", "35"], 190)
        evidence["matrix_exit_code"] = matrix.returncode
        if matrix.returncode:
            raise RuntimeError("Matrix failed; scoring skipped because process cleanup is not independently verified")
        for mode in ("heartbeat", "event", "hybrid"):
            folder = runs / mode
            if not (folder / "observations.jsonl").exists():
                evidence["evaluations"].append({"mode": mode, "status": "not_run_or_no_observations"})
                continue
            score = run_owned([sys.executable, str(root / "tools/evaluate_run_fast.py"), "--run-dir", str(folder)], 45)
            report_path = folder / "evaluation.json"
            report = json.loads(report_path.read_text(encoding="utf-8")) if report_path.exists() else {}
            screens = report.get("screenshots", {})
            frame_checks = (score.returncode == 0 and report.get("validation_passed") is True
                            and screens.get("referenced", 0) > 0
                            and all(screens.get(key) == screens.get("referenced") for key in
                                    ("files_present", "structurally_valid_png", "hash_matched", "decoded_non_uniform")))
            evidence["evaluations"].append({"mode": mode, "evaluator_exit_code": score.returncode,
                                            "report_written": report_path.exists(), "frame_checks_completed": frame_checks})
        if matrix.returncode or any(e.get("evaluator_exit_code") != 0 for e in evidence["evaluations"]):
            failure = "matrix_or_evaluation_did_not_pass"
    except Exception as error:
        failure = type(error).__name__ + ": " + str(error)
    finally:
        evidence["failure"] = failure
        evidence["finished_utc"] = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
        evidence["source_sha256"] = {p.relative_to(root).as_posix(): sha(p)
            for p in sorted(root.rglob("*")) if p.is_file()
            and not any(part in ("bin", "obj", "artifacts", "__pycache__") for part in p.relative_to(root).parts)
            and p.suffix in (".cs", ".csproj", ".py", ".ps1")}
        selected = []
        frame_inventory = []
        if runs.exists():
            selected.extend(p for p in runs.rglob("*") if p.is_file() and p.suffix in (".json", ".jsonl", ".md", ".csv"))
            # Retain three images per executed mode. All other frame hashes and
            # in-run evaluator results survive; omitted PNGs cannot be locally rechecked.
            for mode in ("heartbeat", "event", "hybrid"):
                frames = sorted((runs / mode / "frames").glob("*.png"))
                indexes = {0, len(frames) // 2, len(frames) - 1} if frames else set()
                for i, p in enumerate(frames):
                    kept = i in indexes
                    frame_inventory.append({"path": p.relative_to(runs).as_posix(), "sha256": sha(p),
                                            "bytes": p.stat().st_size, "exported": kept})
                    if kept:
                        selected.append(p)
        evidence["exported_frame_count"] = sum(f["exported"] for f in frame_inventory)
        evidence["total_frame_count"] = len(frame_inventory)
        evidence["image_reverification_limit"] = "Only exported sample PNGs can be independently rechecked after this job. Per-mode frame_checks_completed says whether all frame checks passed inside the ephemeral runner."
        evidence["partial_evidence_possible"] = bool(failure or evidence["timeout_cleanup"])
        evidence["export_status"] = "preparing"

        def make_archive():
            buffer = io.BytesIO()
            with zipfile.ZipFile(buffer, "w", zipfile.ZIP_DEFLATED) as archive:
                archive.writestr("cloud-matrix-summary.json", json.dumps(evidence, ensure_ascii=False, indent=2))
                archive.writestr("frame-inventory.json", json.dumps(frame_inventory, indent=2))
                for p in sorted(set(selected)):
                    archive.write(p, "runs/" + p.relative_to(runs).as_posix())
            return buffer.getvalue()

        raw = make_archive()
        export_ok = len(raw) <= 2 * 1024 * 1024 - 2048
        evidence["export_status"] = "included_in_log" if export_ok else "refused_size_exceeds_limit"
        if export_ok:
            raw = make_archive()
            export_ok = len(raw) <= 2 * 1024 * 1024
        if not export_ok:
            failure = failure or "evidence_export_limit_exceeded"
            evidence["failure"] = failure
            evidence["export_status"] = "refused_size_exceeds_limit"
        print("AMBER_MATRIX_SUMMARY=" + json.dumps(evidence, ensure_ascii=False), flush=True)
        if export_ok:
            print("AMBER_EVIDENCE_ZIP_SHA256=" + hashlib.sha256(raw).hexdigest(), flush=True)
            print("AMBER_EVIDENCE_ZIP_BEGIN", flush=True)
            encoded = base64.b64encode(raw).decode("ascii")
            for offset in range(0, len(encoded), 8192):
                print(encoded[offset:offset + 8192], flush=True)
            print("AMBER_EVIDENCE_ZIP_END", flush=True)
        else:
            print("AMBER_EVIDENCE_EXPORT_REFUSED=size_exceeds_2_MiB", flush=True)
    return 1 if failure else 0


if __name__ == "__main__":
    raise SystemExit(main())
