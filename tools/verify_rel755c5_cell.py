"""Nonofficial source-bound matched-overhead inventory. Raw log review is separate."""
import hashlib
import json
import math
import os
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

from verify_dev_http_evidence import read_owned, require, utc
from verify_app00a_jobs import load_json

NONCE = re.compile(r"[0-9a-f]{32}\Z")
SHA = re.compile(r"[0-9a-f]{40}\Z")
ARMS = {"lightweight": (0, False), "delay-only": (12000, False), "observer": (12000, True)}
POLICIES = {"windows-2022": (20348, "Legacy15", "15.0"), "windows-2025": (26100, "Win2025LocalDb17", "17.0")}
EARLY = {"pre-upgrade-" + s for s in "AB"} | {
    "pre-browser-" + case + "-" + s for s in "AB"
    for case in ("D2-02", "D2-03", "D2-04", "D2-05", "D2-06", "D2-17")}
CONTROLLED = EARLY | {case + "-" + s for s in "AB" for case in ("D2-12", "D2-13")}
CANONICAL = {"initial", "A-to-B", "B-to-A"} | {
    case + "-" + s for s in "AB" for case in ("D2-07", "D2-13", "D2-14", "D2-15")}
SCOPES = CONTROLLED | CANONICAL


def identity(row, expected):
    require(row["schema"] == "REL755C5_CELL_V1" and row["scope"] == "NONOFFICIAL_DIAGNOSTIC_ONLY" and
            all(row.get(k) == v for k, v in expected.items()), "identity")
    require(all(SHA.fullmatch(row[k]) for k in ("sourceHead", "baseSha", "checkout")) and
            all(re.fullmatch(r"[1-9][0-9]*", row[k]) for k in ("run", "attempt")), "shaAttempt")
    require(row["scenario"] == "D2" and row["arm"] in ARMS and row["os"] in POLICIES, "matrix")
    build, policy, _ = POLICIES[row["os"]]
    require(row["build"] == build and row["policy"] == policy and
            re.fullmatch(r"[0-9.]{1,32}", row["imageVersion"]) and
            utc(row["startedUtc"]) <= utc(row["endedUtc"]), "runner")
    require(all(row[k] in ("success", "failure", "skipped", "cancelled")
                for k in ("bootstrapOutcome", "scenarioOutcome")), "outcome")


def preparation(row, arm, scope, source, run_id):
    target, observer = ARMS[arm]
    require(row["schema"] == "REL755C5_PREPARATION_V1" and row["source"] == source and
            row["runId"] == run_id and row["scope"] == scope and row["arm"] == arm and
            row["targetMs"] == target and row["observerRequested"] is observer and
            row["disposition"] in ("PREPARED", "WITNESS_UNAVAILABLE", "INCOMPLETE"), "preparation")
    elapsed = row["elapsedMs"]
    require(type(elapsed) in (int, float) and math.isfinite(elapsed) and elapsed >= 0 and
            utc(row["startedUtc"]) <= utc(row["endedUtc"]), "preparationTime")
    setup = row["setupMs"]
    require(setup is None or type(setup) in (int, float) and math.isfinite(setup) and 0 <= setup <= elapsed, "setupTime")
    require(row["disposition"] != "PREPARED" or setup is not None, "preparedSetupTime")
    matched = target == 0 or target - 20 <= elapsed <= target + 500
    require(row["withinWindow"] is matched, "window")
    return row["disposition"] == "PREPARED" and matched


READ_STAGES = ("ownership-start", "ownership-complete", "connection-open-start",
               "connection-open-complete", "impersonation-start", "permission-check-start", "connection-ready")


def read_trace_complete(ops):
    # A complete success proves every original setup phase, not merely a terminal record.
    previous_utc, previous_ms = utc(ops[0]["startedUtc"]), 0
    for q in ops:
        stamp, elapsed = utc(q["utc"]), q["elapsedMs"]
        require(type(elapsed) in (int, float) and math.isfinite(elapsed) and
                elapsed >= previous_ms and stamp >= previous_utc, "readTime")
        previous_utc, previous_ms = stamp, elapsed
    phases = [q["stage"] for q in ops if q["kind"] == "phase"]
    require(phases == list(READ_STAGES[:len(phases)]), "readStageOrder")
    kinds = [q["kind"] for q in ops]
    return (kinds == ["phase"] * len(READ_STAGES) + ["end"] and
            phases == list(READ_STAGES) and ops[-1]["stage"] == READ_STAGES[-1])


def junit_count(raw):
    value = raw.decode("utf-8-sig")
    require("<!DOCTYPE" not in value.upper() and "<!ENTITY" not in value.upper(), "xml")
    root = ET.fromstring(value)
    cases = root.findall("./testsuite/testcase")
    require(root.tag == "testsuites" and len(cases) == 12 and root.get("tests") == "12" and
            all(root.get(k) == "0" for k in ("failures", "errors", "skipped")) and
            all(not any(c.find(k) is not None for k in ("failure", "error", "skipped")) for c in cases), "junit")
    return len(cases)


def verify(root, row, expected):
    identity(row, expected)
    result = {"schema": "REL755C5_CELL_VERIFICATION_V1", **expected,
              "scope": "NONOFFICIAL_DIAGNOSTIC_ONLY", "officialEligible": False,
              "scenarioOutcome": row["scenarioOutcome"], "bootstrapOutcome": row["bootstrapOutcome"],
              "correlation": "REQUIRES_INDEPENDENT_RAW_JOB_LOG_REVIEW"}
    if row["bootstrapOutcome"] != "success":
        return dict(result, status="BOOTSTRAP_NOT_READY")
    leaf = row["bootstrapReceipt"]
    require(re.fullmatch(r"bootstrap-[0-9a-f]{32}\.json", leaf), "bootstrapName")
    def read(path):
        return load_json(read_owned(root, path).decode("utf-8-sig"))
    bootpath = Path("TestResults/LocalDbBootstrap") / leaf
    boot = read(bootpath)
    _, policy, family = POLICIES[row["os"]]
    require(boot["sourceHeadSha"] == row["sourceHead"] and boot["workflowSha"] == row["checkout"] and
            boot["runId"] == row["run"] and boot["runAttempt"] == row["attempt"] and
            boot["job"] == "compare" and boot["status"] == "READY" and boot["mode"] == "COLD" and
            boot["imageVersion"] == row["imageVersion"] and
            re.fullmatch(re.escape(family) + r"\.[0-9]+\.[0-9]+", boot["engineVersion"]), "bootstrap")
    if policy == "Win2025LocalDb17":
        require(boot["compatibilityPolicy"] == policy and boot["runnerBuild"] == 26100 and
                boot["installedVersions"] == [boot["engineVersion"]] and
                boot["selectedVersion"] == boot["engineVersion"], "engine")
    result["engineVersion"] = boot["engineVersion"]
    result["bootstrapSha256"] = hashlib.sha256(read_owned(root, bootpath)).hexdigest()
    folders = [x for x in (root / "TestResults/app02d2").glob("*") if NONCE.fullmatch(x.name)]
    if len(folders) != 1:
        return dict(result, status="SCENARIO_EVIDENCE_INCOMPLETE")
    folder = folders[0]
    rel = folder.relative_to(root)
    run_id = folder.name
    source = row["checkout"]
    arm = row["arm"]
    result["fixtureRunId"] = run_id
    def owned(name):
        value = read(rel / name)
        require(value["source"] == source and value["runId"] == run_id, "fixtureIdentity")
        return value

    prep, missing, incomplete, starts, pairs, observers = {}, [], [], {}, [], []
    for scope in sorted(SCOPES):
        prep_name = f"rel755c5-{scope}-preparation.json"
        startup_name = f"d2-peer-{scope}-startup.json"
        if (folder / prep_name).exists():
            require(scope in CONTROLLED, "unexpectedPreparation")
            q = owned(prep_name)
            prep[scope] = q
            if not preparation(q, arm, scope, source, run_id):
                incomplete.append(scope + ":preparation")
        elif scope in CONTROLLED:
            missing.append(scope + ":preparation")
        if not (folder / startup_name).exists():
            missing.append(scope + ":startup")
            continue
        startup = owned(startup_name)
        require(startup["schema"] == "D2_PEER_STARTUP_V1" and startup["direction"] == scope and
                startup["profile"] == "app02d2", "startup")
        wants = scope not in CONTROLLED or ARMS[arm][1]
        require(startup["observersRequested"] is wants, "observerArm")
        starts[scope] = startup
        for tenant in ("tenant-a", "tenant-b"):
            stem = f"d2-peer-{scope}-{tenant}"
            obs_path = folder / (stem + "-observer.json")
            clean_path = folder / (stem + "-cleanup.json")
            sample_path = folder / (stem + "-sql.ndjson")
            if not wants:
                require(not obs_path.exists() and not clean_path.exists() and not sample_path.exists(), "observerLeak")
                continue
            if not obs_path.exists():
                incomplete.append(stem + ":missingObserver")
                continue
            obs = owned(obs_path.name)
            require(obs["tenant"] == tenant and obs["scope"] == scope and obs["profile"] == "app02d2", "observer")
            clean = owned(clean_path.name) if clean_path.exists() else None
            if clean:
                require(clean["tenant"] == tenant and clean["scope"] == scope and clean["profile"] == "app02d2", "cleanup")
            cleanup = clean["cleanup"] if clean else obs.get("cleanup", "notStarted")
            samples = []
            if sample_path.exists():
                samples = [load_json(line) for line in read_owned(root, rel / sample_path.name).decode("utf-8-sig").splitlines()]
                if samples:
                    first = samples[0]
                    require(first["event"] == "start" and first["source"] == source and first["runId"] == run_id and
                            first["scope"] == scope and first["tenant"] == tenant and first["pid"] == obs["pid"], "sample")
            usable = sum(s["event"] == "sample" and s.get("truncated") is False for s in samples)
            if obs["status"] != "ready" or cleanup != "exited" or not usable:
                incomplete.append(stem + ":observerIncomplete")
            observers.append({"scope": scope, "tenant": tenant, "status": obs["status"],
                              "cleanup": cleanup, "usableSamples": usable})

    seen = set()
    for path in sorted(folder.glob("d2-peer-*-start.json")):
        if not re.fullmatch(r"d2-peer-.+-[0-9a-f]{32}-start\.json", path.name):
            phase = owned(path.name)
            require(phase["schema"] == "D2_PEER_PHASE_V1", "unexpectedStart")
            continue
        first = owned(path.name)
        ident, scope = first["id"], first["direction"]
        require(NONCE.fullmatch(ident) and ident not in seen and scope in starts and
                path.name == f"d2-peer-{scope}-{ident}-start.json", "clientId")
        seen.add(ident)
        end_name = f"d2-peer-{scope}-{ident}-end.json"
        if not (folder / end_name).exists():
            incomplete.append(ident + ":missingEnd")
            continue
        last = owned(end_name)
        for item in (first, last):
            require(item["schema"] == "D2_PEER_CLIENT_V1" and item["tenant"] in ("tenant-a", "tenant-b") and
                    NONCE.fullmatch(item["id"]) and item["timeoutMs"] == 3000, "client")
        require(first["phase"] == "start" and last["phase"] == "end" and all(first[k] == last[k] for k in (
            "id", "direction", "tenant", "route", "casePhase", "ordinal", "startedUtc", "apiPid", "vitePid", "parentId")) and
            utc(first["startedUtc"]) <= utc(last["endedUtc"]), "pair")
        if scope in prep:
            require(utc(prep[scope]["endedUtc"]) <= utc(first["startedUtc"]), "preparationBeforeRequest")
        pair = {k: last[k] for k in ("id", "direction", "tenant", "route", "casePhase", "ordinal", "apiPid",
                                     "vitePid", "parentId", "outcome", "status", "startedUtc", "endedUtc", "elapsedMs")}
        failed = last["outcome"] != "RESPONSE_PARSED" or last["status"] != 200
        snap_name = None
        if scope in EARLY:
            require(last["route"] == "C2_CONFIRM" and last["tenant"] == "tenant-" + scope[-1].lower(), "earlyConfirm")
            if failed:
                snap_name = f"rel755c4-confirm-{ident}-failure.json"
        if last["route"] == "D2_POST" and last["casePhase"] in ("rollback-stock-replay", "rollback-allocation-replay") and failed:
            snap_name = f"rel755c5-replay-{ident}-failure.json"
        if snap_name:
            if not (folder / snap_name).exists():
                incomplete.append(ident + ":snapshotMissing")
            else:
                snapshot = owned(snap_name)
                require(snapshot["id"] == ident and snapshot["tenant"] == last["tenant"] and
                        snapshot["disposition"] == "POINT_IN_TIME_NOT_FINAL_OUTCOME" and
                        snapshot["status"] in ("UNAVAILABLE", "OBSERVED_POINT_IN_TIME") and
                        utc(last["endedUtc"]) <= utc(snapshot["startedUtc"]) <= utc(snapshot["endedUtc"]), "snapshot")
                pair["snapshot"] = snapshot["status"]
        pairs.append(pair)
    for path in folder.glob("d2-peer-*-end.json"):
        if not re.fullmatch(r"d2-peer-.+-[0-9a-f]{32}-end\.json", path.name):
            phase = owned(path.name)
            require(phase["schema"] == "D2_PEER_PHASE_V1", "unexpectedEnd")
            continue
        last = owned(path.name)
        require(last["id"] in seen and path.name == f"d2-peer-{last['direction']}-{last['id']}-end.json", "orphanEnd")
    read_ops = {}
    for path in folder.glob("rel755c5-read-*.json"):
        q = owned(path.name)
        require(q["schema"] == "REL755C5_READ_PHASE_V1" and NONCE.fullmatch(q["id"]) and
                q["scope"] in ("D2-12-A", "D2-12-B") and q["tenant"] == "tenant-" + q["scope"][-1].lower() and
                type(q["ordinal"]) is int and q["ordinal"] > 0 and
                path.name == f"rel755c5-read-{q['id']}-{q['ordinal']:02d}.json", "readTrace")
        read_ops.setdefault(q["id"], []).append(q)
    for ident, ops in read_ops.items():
        ops.sort(key=lambda q: q["ordinal"])
        require([q["ordinal"] for q in ops] == list(range(1, len(ops)+1)) and
                all(q["scope"] == ops[0]["scope"] and q["tenant"] == ops[0]["tenant"] and
                    q["pid"] == ops[0]["pid"] and q["startedUtc"] == ops[0]["startedUtc"] for q in ops), "readIdentity")
        if not read_trace_complete(ops):
            incomplete.append(ident + ":readIncomplete")
    result.update(preparations=list(prep.values()), clientPairs=pairs, observerDispositions=observers,
                  readOperations=list(read_ops.values()), missing=missing, incomplete=incomplete)
    if (folder / "sql-review.json").exists():
        sql_raw = read_owned(root, rel / "sql-review.json")
        sql = load_json(sql_raw.decode("utf-8-sig"))
        require(sql["source"] == source and sql["runId"] == run_id, "sqlIdentity")
        result.update(sqlSha256=hashlib.sha256(sql_raw).hexdigest(),
                      cases=len(sql["cases"]), passedCases=sum(c["status"] == "PASS" for c in sql["cases"]))
    if row["scenarioOutcome"] != "success":
        return dict(result, status="SCENARIO_FAILED_OR_NOT_RUN")
    require(result.get("cases") == result.get("passedCases") == 36, "sqlCases")
    require(all(c["comparisons"] and all(x["expected"] == x["actual"] and x["diff"] is None
                for x in c["comparisons"]) for c in sql["cases"]), "sqlComparisons")
    junit = read_owned(root, Path("web/test-results-app02d2") / run_id / "junit.xml")
    require(junit_count(junit) == 12 and sql["browserReportSha256"].lower() == hashlib.sha256(junit).hexdigest(), "browser")
    result["browserTests"] = 12
    require(len([p for p in pairs if p["direction"] == "initial" and p["route"] == "C1_SESSION"]) == 2 and
            all(len([p for p in pairs if p["direction"] == scope]) == 1 for scope in EARLY), "earlyCoverage")
    for s in "AB":
        require(len([p for p in pairs if p["direction"] == "D2-12-" + s and p["route"] == "D2_POST"]) == 2 and
                any(ops[0]["scope"] == "D2-12-" + s for ops in read_ops.values()), "raceCoverage")
        require({p["casePhase"] for p in pairs if p["direction"] == "D2-13-" + s and p["route"] == "D2_POST"}
                >= {"rollback-stock-replay", "rollback-allocation-replay"}, "replayCoverage")
    return dict(result, status="SCENARIO_PASS_DIAGNOSTICS_INCOMPLETE" if missing or incomplete
                else "SCENARIO_PASS_EVIDENCE_REVIEW_PENDING")


def main():
    expected = dict(zip(("sourceHead", "baseSha", "checkout", "run", "attempt", "scenario", "arm", "os"),
                        (os.environ[k] for k in ("SOURCE_HEAD", "BASE_SHA", "GITHUB_SHA", "GITHUB_RUN_ID",
                                                  "GITHUB_RUN_ATTEMPT", "SCENARIO", "ARM", "EXPECTED_OS"))))
    root = Path.cwd()
    try:
        row = load_json(read_owned(root, Path("TestResults/rel755c5-cell.json")).decode("utf-8-sig"))
        result = verify(root, row, expected)
    except (OSError, ValueError, TypeError, KeyError, AttributeError, ET.ParseError) as ex:
        result = {"schema": "REL755C5_CELL_VERIFICATION_V1", **expected, "officialEligible": False,
                  "status": "EVIDENCE_REJECTED", "errorType": type(ex).__name__}
    with (root / "TestResults/rel755c5-verification.json").open("x", encoding="utf-8") as f:
        json.dump(result, f, indent=2)
    print(result["status"])
    return 0 if result["status"] == "SCENARIO_PASS_EVIDENCE_REVIEW_PENDING" else 1


if __name__ == "__main__":
    sys.exit(main())
