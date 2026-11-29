#!/usr/bin/env python3
"""Compare frame-time captures or inspect explicit SKSE config copies offline."""

# Frame-time statistics adapt skyrim-modlist-optimizer. See docs/performance-optimizer-LICENSE.txt.
import argparse
import json
import math
import re
import statistics
import tomllib
from pathlib import Path


def frame_run(path):
    samples = []
    for number, line in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
        if not line.strip():
            continue
        try:
            duration = float(line)
        except ValueError:
            raise ValueError(f"{path}:{number}: expected one frame duration in milliseconds") from None
        if not math.isfinite(duration) or duration <= 0:
            raise ValueError(f"{path}:{number}: frame duration must be finite and positive")
        samples.append(duration)
    if not samples:
        raise ValueError(f"{path}: no frame durations")
    total_ms = math.fsum(samples)
    seconds = total_ms / 1000
    if not seconds or not math.isfinite(len(samples) / seconds):
        raise ValueError(f"{path}: capture duration is outside the supported range")
    samples.sort()
    median = statistics.median(samples)
    return {
        "file": str(path),
        "frames": len(samples),
        "seconds": seconds,
        "fps": len(samples) / seconds,
        "p50_ms": median,
        "p99_ms": samples[math.ceil(0.99 * len(samples)) - 1],
        "worst_ms": samples[-1],
        "hitches_per_minute": sum(ms > max(33, 2 * median) for ms in samples) / (seconds / 60)
        if samples[-1] > 33 else 0,
    }


def compare_frames(baseline, candidate):
    metrics = ("fps", "p50_ms", "p99_ms", "worst_ms", "hitches_per_minute")
    arms = {
        "baseline": [frame_run(path) for path in baseline],
        "candidate": [frame_run(path) for path in candidate],
    }
    summaries = {}
    for name, runs in arms.items():
        summaries[name] = {}
        for metric in metrics:
            values = [run[metric] for run in runs]
            summaries[name][metric] = {
                "median": statistics.median(values), "min": min(values), "max": max(values)
            }
    return {
        "runs": arms,
        "summary": summaries,
        "delta_candidate_minus_baseline": {
            metric: summaries["candidate"][metric]["median"] - summaries["baseline"][metric]["median"]
            for metric in metrics
        },
        "single_run_arm": any(len(runs) == 1 for runs in arms.values()),
    }


def inertia_debug(path):
    data = path.read_bytes()
    if data.startswith((b"\xff\xfe", b"\xfe\xff")):
        contents = data.decode("utf-16")
    else:
        try:
            contents = data.decode("utf-8-sig")
        except UnicodeDecodeError:
            contents = data.decode("cp1252")
    values = []
    for number, line in enumerate(contents.splitlines(), 1):
        match = re.match(r'^\s*bDebugLogging\s*=\s*([^;#]*)', line, re.IGNORECASE)
        if match:
            values.append({"line": number, "value": match[1].strip()})
    result = {"file": str(path), "entries": values}
    if len(values) != 1:
        return dict(result, status="ambiguous" if values else "missing")
    value = values[0]["value"]
    if len(value) >= 2 and value.startswith('"') and value.endswith('"'):
        value = value[1:-1]
    value = value.lower()
    status = {"1": "on", "true": "on", "yes": "on", "on": "on",
              "0": "off", "false": "off", "no": "off", "off": "off"}.get(value, "unrecognized")
    return dict(result, status=status)


def engine_fixes_alpha(base, custom):
    key = "bBSLightingShaderForceAlphaTest"
    entries = []
    for path in (base, custom):
        if path is None:
            continue
        with path.open("rb") as stream:
            fixes = tomllib.load(stream).get("Fixes", {})
        if not isinstance(fixes, dict):
            raise ValueError(f"{path}: expected a [Fixes] table")
        if key in fixes:
            value = fixes[key]
            if type(value) is not bool:
                raise ValueError(f"{path}: [Fixes].{key} must be a TOML boolean")
            entries.append({"file": str(path), "value": value})
    return {
        "setting": f"Fixes.{key}",
        "files_checked": [str(path) for path in (base, custom) if path is not None],
        "entries": entries,
        "effective_in_supplied_files": entries[-1] if entries else None,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="operation", required=True)
    frames = commands.add_parser("frames", help="compare raw frame durations, one value in ms per line")
    frames.add_argument("--baseline", type=Path, action="append", required=True)
    frames.add_argument("--candidate", type=Path, action="append", required=True)
    skse = commands.add_parser("skse", help="read supplied winning config copies")
    skse.add_argument("--fp-inertia", type=Path)
    skse.add_argument("--engine-fixes", type=Path)
    skse.add_argument("--engine-fixes-custom", type=Path)
    args = parser.parse_args()
    try:
        if args.operation == "frames":
            result = compare_frames(args.baseline, args.candidate)
        else:
            result = {}
            if args.fp_inertia is not None:
                result["fp_inertia_debug_logging"] = inertia_debug(args.fp_inertia)
            if args.engine_fixes is not None or args.engine_fixes_custom is not None:
                result["engine_fixes_alpha_test"] = engine_fixes_alpha(
                    args.engine_fixes, args.engine_fixes_custom
                )
            if not result:
                parser.error("skse requires at least one config path")
        print(json.dumps(result, indent=2, allow_nan=False))
    except (OSError, ValueError, OverflowError) as exc:
        parser.exit(2, f"performance-report: {exc}\n")


if __name__ == "__main__":
    main()
