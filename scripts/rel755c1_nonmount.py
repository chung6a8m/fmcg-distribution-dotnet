"""REL-75.5C.1: nonofficial, fixed non-mount runner/engine comparison."""
from __future__ import annotations

import argparse
import collections
import json
import os
import re
from pathlib import Path

import rel75_localdb_matrix as legacy
import rel755_localdb_matrix as native
import rel755_premerge_probe as probe

PARENT = "0117d24800d1d73916ba766a352dba83a6d42c55"
ALLOCATIONS = {"win22-auto": 12, "win25-auto": 12}
PREFIX = "rel755c1"
GEOMETRY_KEYS = native.SECTOR_KEYS
COLD = {"READY", "BOOTSTRAP_FAILED"}


def plan():
    return [p for p in legacy.plan(20)
            if p["arm"] in ALLOCATIONS and p["iteration"] <= ALLOCATIONS[p["arm"]]]


def geometry(row):
    """Classify only verified same-VM, same-volume, stable before/after geometry."""
    before, after = row.get("sectorBefore"), row.get("sectorAfter")
    if not row.get("nativeEvidenceComplete") or not before or not after:
        return ("UNVERIFIED", None, None, None, None)
    keys = ("rootDrive", "volumeIdentitySha256", *GEOMETRY_KEYS, "maxPhysicalBytes")
    if any(k not in before or k not in after or before[k] != after[k] for k in keys):
        return ("UNVERIFIED", None, None, None, None)
    values = tuple(before[k] for k in GEOMETRY_KEYS)
    if not all(native.sector_bytes(v) for v in values):
        return ("UNVERIFIED", None, None, None, None)
    maximum = max(values[1:3])
    if before["maxPhysicalBytes"] != maximum:
        return ("UNVERIFIED", None, None, None, None)
    return ("GT_4K" if maximum > 4096 else "LE_4K", *values)


def summarize(root, identity):
    source, workflow, run, attempt = identity
    if not (legacy.SHA.fullmatch(source) and legacy.SHA.fullmatch(workflow)
            and re.fullmatch(r"\d{1,20}", run) and re.fullmatch(r"\d{1,10}", attempt)):
        raise ValueError("RUN_CONTEXT")
    expected = {f"{PREFIX}-{run}-{attempt}-{p['arm']}-{p['iteration']}": p for p in plan()}
    unexpected = sum(p.name not in expected for p in root.iterdir()) if root.is_dir() else 0
    rows = []
    grouped = collections.defaultdict(collections.Counter)
    for name, p in expected.items():
        arm, iteration = p["arm"], p["iteration"]
        try:
            row = probe.observe_cell(root / name, arm, iteration, identity)
        except (OSError, ValueError, KeyError, TypeError, AttributeError, IndexError,
                OverflowError, RecursionError) as ex:
            code = str(ex)
            row = {"arm": arm, "iteration": iteration, "status": "INCOMPLETE",
                   "nativeEvidenceComplete": False,
                   "reason": code if re.fullmatch(r"[A-Z0-9_]{1,80}", code) else type(ex).__name__}
        g = geometry(row)
        row["geometryStratum"] = g[0]
        rows.append(row)
        key = (arm, row.get("imageVersion"), row.get("selectedVersion"), *g)
        grouped[key][row["status"]] += 1
    counts = collections.Counter(r["status"] for r in rows)
    partial = sum(not r["nativeEvidenceComplete"] or r["geometryStratum"] == "UNVERIFIED"
                  for r in rows)
    status = ("INCOMPLETE" if unexpected or partial or counts["READY"] + counts["BOOTSTRAP_FAILED"] != len(expected)
              else "COMPLETE_WITH_BOOTSTRAP_FAILURES" if counts["BOOTSTRAP_FAILED"] else "COMPLETE_ALL_READY")
    arms = {}
    for arm, count in ALLOCATIONS.items():
        observations = [r for r in rows if r["arm"] == arm]
        arms[arm] = {
            "expected": count,
            "counts": dict(collections.Counter(r["status"] for r in observations)),
            "geometryCounts": dict(collections.Counter(r["geometryStratum"] for r in observations)),
            "verifiedColdByGeometry": {
                g: sum(r["geometryStratum"] == g and r["status"] in COLD for r in observations)
                for g in ("LE_4K", "GT_4K")
            },
        }
    strata = []
    for key, counter in sorted(grouped.items(), key=lambda item: str(item[0])):
        arm, image, engine, label, *values = key
        strata.append({"arm": arm, "imageVersion": image, "selectedVersion": engine,
                       "geometryStratum": label, **dict(zip(GEOMETRY_KEYS, values)),
                       "counts": dict(counter)})
    shared = [g for g in ("LE_4K", "GT_4K")
              if all(a["verifiedColdByGeometry"][g] for a in arms.values())]
    return {
        "schema": "REL755C1_NONMOUNT_V1",
        "scope": "PREMERGE_DIAGNOSTIC_ONLY_NOT_OFFICIAL",
        "officialEligible": False, "causalRemediationProven": False,
        "frozenProbeParent": PARENT, "sourceHeadSha": source, "workflowSha": workflow,
        "runId": run, "runAttempt": attempt, "expected": len(expected),
        "status": status, "counts": dict(counts), "partial": partial,
        "unexpectedArtifacts": unexpected, "arms": arms, "strata": strata,
        "sharedGeometryClasses": shared,
        "gt4kCoverage": "BOTH_ARMS_OBSERVED" if "GT_4K" in shared else "NOT_OBSERVED_IN_BOTH_ARMS",
        "rows": rows, "rootCause": "REQUIRES_INDEPENDENT_DISPOSITION",
        "remediation": "NOT_APPLIED", "candidateSelection": "NOT_AUTOMATIC",
    }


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
    identity = tuple(os.environ[k] for k in
                     ("REL75_SOURCE_SHA", "GITHUB_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
    result = summarize(args.root, identity)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("x", encoding="utf-8") as output:
        json.dump(result, output, indent=2)
        output.write("\n")
    print(result["status"], result["counts"], result["gt4kCoverage"])
    return 0 if result["status"] == "COMPLETE_ALL_READY" else 1


if __name__ == "__main__":
    raise SystemExit(main())
