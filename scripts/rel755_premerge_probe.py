"""R75-01 premerge investigation only; official REL-75.5 matrix is unchanged."""
from __future__ import annotations

import argparse
import collections
import json
import os
import re
from pathlib import Path

import rel75_localdb_matrix as legacy
import rel755_localdb_matrix as native

PARENT = "f66415729e3b6d0f5cc0e4298bc0c8be821b0498"
ALLOCATIONS = {"win22-auto": 12, "win22-named": 6, "win25-auto": 6}
PREFIX = "rel755-premerge"


def plan():
    return [p for p in legacy.plan(20) if p["iteration"] <= ALLOCATIONS[p["arm"]]]


def observe_cell(path, arm, iteration, identity):
    row = native.inspect_cell(path, arm, iteration, identity)
    if not (path / "sample.json").is_file():
        return row
    original = legacy.read_receipt(path / "sample.json")
    # inspect_cell validates identity, digest and allowlisted metadata.
    # Copy only fixed numeric/system-file fields, never MDF/LDF contents.
    files = []
    before = {f["file"]: f for f in original["filesBefore"]}
    for f in original["filesAfter"]:
        name = f["file"]
        status = f["status"]
        if status not in ("PRESENT", "MISSING"):
            status = "UNAVAILABLE"
        item = {"file": name, "before": before.get(name, {}).get("status")
                if before.get(name, {}).get("status") in ("PRESENT", "MISSING") else "UNAVAILABLE",
                "after": status}
        if status == "PRESENT":
            item["sizeBytes"] = f["sizeBytes"]
            item["createdUtcMs"] = native.time_ms(f["createdUtc"])
            item["modifiedUtcMs"] = native.time_ms(f["modifiedUtc"])
        files.append(item)
    row["fileInventory"] = files
    row["diskFreeBytesBefore"] = original["diskBefore"].get("freeBytes") if original["diskBefore"] else None
    row["diskFreeBytesAfter"] = original["diskAfter"].get("freeBytes") if original["diskAfter"] else None
    for key in ("diskFreeBytesBefore", "diskFreeBytesAfter"):
        if not legacy.integer(row[key]):
            row[key] = None
    return row


def summarize(root, identity):
    source, workflow, run, attempt = identity
    if not (legacy.SHA.fullmatch(source) and legacy.SHA.fullmatch(workflow)
            and re.fullmatch(r"\d{1,20}", run) and re.fullmatch(r"\d{1,10}", attempt)):
        raise ValueError("RUN_CONTEXT")
    expected = {f"{PREFIX}-{run}-{attempt}-{p['arm']}-{p['iteration']}": p for p in plan()}
    unexpected = sum(p.name not in expected for p in root.iterdir()) if root.is_dir() else 0
    rows = []
    for name, p in expected.items():
        try:
            row = observe_cell(root / name, p["arm"], p["iteration"], identity)
        except (OSError, ValueError, KeyError, TypeError, AttributeError, IndexError,
                OverflowError, RecursionError) as ex:
            code = str(ex)
            row = {"arm": p["arm"], "iteration": p["iteration"], "status": "INCOMPLETE",
                   "nativeEvidenceComplete": False,
                   "reason": code if re.fullmatch(r"[A-Z0-9_]{1,80}", code) else type(ex).__name__}
        rows.append(row)
    counts = collections.Counter(r["status"] for r in rows)
    partial = sum(not r["nativeEvidenceComplete"] for r in rows)
    status = ("INCOMPLETE" if unexpected or partial or counts["READY"] + counts["BOOTSTRAP_FAILED"] != len(expected)
              else "COMPLETE_WITH_BOOTSTRAP_FAILURES" if counts["BOOTSTRAP_FAILED"] else "COMPLETE_ALL_READY")
    arms = {arm: {"expected": count, "counts": dict(collections.Counter(
        r["status"] for r in rows if r["arm"] == arm)),
        "partial": sum(not r["nativeEvidenceComplete"] for r in rows if r["arm"] == arm)}
        for arm, count in ALLOCATIONS.items()}
    return {"schema": "REL755_R75_01_PREMERGE_V1",
            "scope": "PREMERGE_DIAGNOSTIC_ONLY_NOT_OFFICIAL", "officialEligible": False,
            "nativeCollectorParent": PARENT, "sourceHeadSha": source, "workflowSha": workflow,
            "runId": run, "runAttempt": attempt, "expected": len(expected),
            "status": status, "counts": dict(counts), "partial": partial,
            "unexpectedArtifacts": unexpected, "arms": arms,
            "sectorDispositions": dict(collections.Counter(r.get("sectorDisposition", "UNAVAILABLE") for r in rows)),
            "rows": rows, "rootCause": "REQUIRES_INDEPENDENT_DISPOSITION", "remediation": "NOT_APPLIED"}


def main():
    parser = argparse.ArgumentParser()
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("plan")
    aggregate = sub.add_parser("summarize")
    aggregate.add_argument("--root", type=Path, required=True)
    aggregate.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if args.command == "plan":
        print(json.dumps({"include": plan()}, separators=(",", ":")))
        return 0
    identity = tuple(os.environ[k] for k in ("REL75_SOURCE_SHA", "GITHUB_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
    result = summarize(args.root, identity)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8")
    print(result["status"], result["counts"])
    return 0 if result["status"] == "COMPLETE_ALL_READY" else 1


if __name__ == "__main__":
    raise SystemExit(main())
