"""Strict cell identity and inventory; runtime results and diagnostic completeness stay separate."""
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

from verify_dev_http_evidence import read_owned, require, utc
from verify_app00a_jobs import load_json

SHA = re.compile(r"[0-9a-f]{40}\Z")
NONCE = re.compile(r"[0-9a-f]{32}\Z")
POLICIES = {"windows-2022": (20348, "Legacy15", "15.0"),
            "windows-2025": (26100, "Win2025LocalDb17", "17.0")}


def verify_identity(row, expected):
    require(row.get("schema") == "REL755C4_CELL_V1" and
            row.get("scope") == "NONOFFICIAL_DIAGNOSTIC_ONLY" and
            all(row.get(k) == v for k, v in expected.items()), "cellIdentity")
    require(all(SHA.fullmatch(row[k]) for k in ("sourceHead", "baseSha", "checkout")), "sha")
    require(all(re.fullmatch(r"[1-9][0-9]*", row[k]) for k in ("run", "attempt")), "attempt")
    require(row["scenario"] == "D2" and row["arm"] in ("baseline", "instrumented"), "scenario")
    build, policy, _ = POLICIES[row["os"]]
    require(row["build"] == build and row["policy"] == policy and
            re.fullmatch(r"[0-9.]{1,32}", row["imageVersion"]), "runner")
    require(utc(row["startedUtc"]) <= utc(row["endedUtc"]), "time")
    require(row["bootstrapOutcome"] in ("success", "failure", "skipped", "cancelled") and
            row["scenarioOutcome"] in ("success", "failure", "skipped", "cancelled"), "outcome")


def sql_bracket(rows, started, ended):
    """A temporal bracket is not a unique HTTP-to-SPID mapping."""
    samples = [(utc(r["utc"]), r["event"] == "sample" and r.get("truncated") is False)
               for r in rows if r["event"] in ("sample", "sampleUnavailable")]
    require(all(x[0] <= y[0] for x, y in zip(samples, samples[1:])), "sampleOrder")
    left = [i for i, (stamp, usable) in enumerate(samples) if usable and stamp <= started]
    right = [i for i, (stamp, usable) in enumerate(samples) if usable and stamp >= ended]
    if not left or not right or left[-1] > right[0]:
        return False
    window = samples[left[-1]:right[0]+1]
    gaps = [(started-window[0][0]).total_seconds(), (window[-1][0]-ended).total_seconds()]
    gaps += [(y[0]-x[0]).total_seconds() for x, y in zip(window, window[1:])]
    return all(usable for _, usable in window) and max(gaps) <= 1


def verify_junit(raw):
    value = raw.decode("utf-8-sig")
    require("<!DOCTYPE" not in value.upper() and "<!ENTITY" not in value.upper(), "unsafeXml")
    root = ET.fromstring(value)
    cases = root.findall("./testsuite/testcase")
    require(root.tag == "testsuites" and cases and root.get("tests") == str(len(cases)) and
            all(root.get(k) == "0" for k in ("failures", "errors", "skipped")) and
            all(not any(c.find(k) is not None for k in ("failure", "error", "skipped")) for c in cases), "junit")
    return len(cases)


def verify(root, row, expected):
    verify_identity(row, expected)
    result = {"schema": "REL755C4_CELL_VERIFICATION_V1", **expected,
              "scope": "NONOFFICIAL_DIAGNOSTIC_ONLY", "officialEligible": False,
              "scenarioOutcome": row["scenarioOutcome"], "bootstrapOutcome": row["bootstrapOutcome"],
              "status": "INCOMPLETE", "correlation": "REQUIRES_INDEPENDENT_PROXY_API_SQL_LOG_REVIEW"}
    if row["bootstrapOutcome"] != "success":
        return dict(result, status="BOOTSTRAP_NOT_READY")
    leaf = row["bootstrapReceipt"]
    require(re.fullmatch(r"bootstrap-[0-9a-f]{32}\.json", leaf), "bootstrapName")
    bootstrap_raw = read_owned(root, Path("TestResults/LocalDbBootstrap") / leaf)
    boot = load_json(bootstrap_raw.decode("utf-8-sig"))
    _, policy, family = POLICIES[row["os"]]
    require(boot["sourceHeadSha"] == row["sourceHead"] and boot["workflowSha"] == row["checkout"] and
            boot["runId"] == row["run"] and boot["runAttempt"] == row["attempt"] and boot["job"] == "compare" and
            boot["status"] == "READY" and boot["mode"] == "COLD" and boot["imageVersion"] == row["imageVersion"] and
            re.fullmatch(re.escape(family) + r"\.[0-9]+\.[0-9]+", boot["engineVersion"]), "bootstrap")
    if policy == "Win2025LocalDb17":
        require(boot["compatibilityPolicy"] == policy and boot["runnerBuild"] == 26100 and
                boot["installedVersions"] == [boot["engineVersion"]] and
                boot["selectedVersion"] == boot["engineVersion"], "candidateEngine")
    result.update(engineVersion=boot["engineVersion"], bootstrapSha256=hashlib.sha256(bootstrap_raw).hexdigest())
    profile = "app02d2"
    base = Path("TestResults") / profile
    folders = [p for p in (root / base).glob("*") if NONCE.fullmatch(p.name)]
    if len(folders) != 1:
        return dict(result, status="SCENARIO_EVIDENCE_INCOMPLETE")
    run_id = folders[0].name
    folder = base / run_id
    result["fixtureRunId"] = run_id
    def read(path):
        return load_json(read_owned(root, folder / path).decode("utf-8-sig"))
    sql = folders[0] / "sql-review.json"
    if sql.exists():
        raw = read_owned(root, folder / "sql-review.json")
        body = load_json(raw.decode("utf-8-sig"))
        require(body["source"] == row["checkout"] and body["runId"] == run_id, "sqlIdentity")
        result["sqlReviewSha256"] = hashlib.sha256(raw).hexdigest()
        if profile == "app02d2":
            result["cases"] = len(body["cases"])
            result["passedCases"] = sum(c["status"] == "PASS" for c in body["cases"])
            if row["scenarioOutcome"] == "success":
                require(result["cases"] == result["passedCases"] == 36, "d2Cases")
    elif row["scenarioOutcome"] == "success":
        raise ValueError("missingSqlReview")
    if row["scenarioOutcome"] == "success":
        junit = read_owned(root, Path("web/test-results-app02d2") / run_id / "junit.xml")
        require(verify_junit(junit) == 12 and body["browserReportSha256"].lower() ==
                hashlib.sha256(junit).hexdigest(), "d2Browser")
        result["browserTests"] = 12

    inventory = ["initial"] + ["pre-upgrade-" + slot for slot in ("A", "B")] + [
        "pre-browser-" + case + "-" + slot for slot in ("A", "B")
        for case in ("D2-02", "D2-03", "D2-04", "D2-05", "D2-06", "D2-17")]
    early_scopes = set(inventory[1:])
    pairs, observers, missing, seen = [], [], [], set()
    baseline = row["arm"] == "baseline"
    for scope in inventory:
        starts = sorted(folders[0].glob(f"d2-peer-{scope}-*-start.json"))
        ends = sorted(folders[0].glob(f"d2-peer-{scope}-*-end.json"))
        startup_path = folders[0] / f"d2-peer-{scope}-startup.json"
        if baseline and scope in early_scopes:
            require(not starts and not ends and not startup_path.exists(), "baselineLeak")
            continue
        if not startup_path.exists():
            require(not starts and not ends, "missingStartup")
            missing.append(scope)
            continue
        startup = read(startup_path.name)
        require(startup["schema"] == "D2_PEER_STARTUP_V1" and startup["source"] == row["checkout"] and
                startup["runId"] == run_id and startup["direction"] == scope and
                startup["profile"] == profile, "observerIdentity")
        samples = {}
        for tenant in ("tenant-a", "tenant-b"):
            obs_path = f"d2-peer-{scope}-{tenant}-observer.json"
            cleanup_path = f"d2-peer-{scope}-{tenant}-cleanup.json"
            obs = read(obs_path)
            require(obs["source"] == row["checkout"] and obs["runId"] == run_id and
                    obs["tenant"] == tenant and obs["scope"] == scope and obs["profile"] == profile,
                    "observerReceipt")
            clean = read(cleanup_path) if (folders[0] / cleanup_path).exists() else None
            if clean:
                require(clean["source"] == row["checkout"] and clean["runId"] == run_id and
                        clean["tenant"] == tenant and clean["scope"] == scope and clean["profile"] == profile,
                        "cleanupReceipt")
            cleanup = clean["cleanup"] if clean else obs.get("cleanup", "notStarted")
            raw_path = f"d2-peer-{scope}-{tenant}-sql.ndjson"
            rows = []
            if (folders[0] / raw_path).exists():
                raw = read_owned(root, folder / raw_path)
                rows = [load_json(line) for line in raw.decode("utf-8-sig").splitlines()]
                if rows:
                    require(rows[0]["event"] == "start" and rows[0]["source"] == row["checkout"] and
                            rows[0]["runId"] == run_id and rows[0]["profile"] == profile and
                            rows[0]["scope"] == scope and rows[0]["tenant"] == tenant and
                            rows[0]["pid"] == obs["pid"], "sampleIdentity")
            samples[tenant] = rows
            observers.append({"scope": scope, "tenant": tenant, "status": obs["status"],
                              "cleanup": cleanup, "usableSamples": sum(
                                  s["event"] == "sample" and s.get("truncated") is False for s in rows)})
        ids = set()
        for start in starts:
            first = read(start.name)
            ident = first["id"]
            require(NONCE.fullmatch(ident) and ident not in seen and
                    start.name == f"d2-peer-{scope}-{ident}-start.json", "clientId")
            ids.add(ident)
            seen.add(ident)
            last = read(f"d2-peer-{scope}-{ident}-end.json")
            route = "C1_SESSION" if scope == "initial" else "C2_CONFIRM"
            for item in (first, last):
                require(item["schema"] == "D2_PEER_CLIENT_V1" and item["source"] == row["checkout"] and
                        item["runId"] == run_id and item["direction"] == scope and item["id"] == ident and
                        item["route"] == route and item["tenant"] in ("tenant-a", "tenant-b") and
                        item["timeoutMs"] == 3000 and item["casePhase"] == ("initial" if scope == "initial" else "seed"),
                        "clientIdentity")
            require(first["phase"] == "start" and last["phase"] == "end" and
                    all(first[k] == last[k] for k in ("tenant", "casePhase", "startedUtc", "apiPid", "vitePid", "ordinal")) and
                    all(type(first[k]) is int and first[k] > 0 for k in ("apiPid", "vitePid", "ordinal")) and
                    utc(first["startedUtc"]) <= utc(last["endedUtc"]), "clientLifecycle")
            if scope != "initial":
                require(first["tenant"] == "tenant-" + scope[-1].lower(), "seedTenant")
            bracketed = sql_bracket(samples[first["tenant"]], utc(first["startedUtc"]), utc(last["endedUtc"]))
            pair = {"id": ident, "scope": scope, "route": route, "tenant": first["tenant"],
                    "outcome": last["outcome"], "httpStatus": last["status"], "sqlBracketed": bracketed,
                    "apiPid": first["apiPid"], "vitePid": first["vitePid"],
                    "startedUtc": first["startedUtc"], "endedUtc": last["endedUtc"]}
            if route == "C2_CONFIRM" and (last["outcome"] != "RESPONSE_PARSED" or last["status"] != 200):
                failure_path = f"rel755c4-confirm-{ident}-failure.json"
                if (folders[0] / failure_path).exists():
                    snapshot = read(failure_path)
                    require(snapshot["schema"] == "REL755C4_CONFIRM_FAILURE_V1" and snapshot["source"] == row["checkout"] and
                            snapshot["runId"] == run_id and snapshot["id"] == ident and snapshot["tenant"] == first["tenant"] and
                            snapshot["disposition"] == "POINT_IN_TIME_NOT_FINAL_OUTCOME" and
                            snapshot["status"] in ("UNAVAILABLE", "OBSERVED_POINT_IN_TIME") and
                            utc(last["endedUtc"]) <= utc(snapshot["startedUtc"]) <= utc(snapshot["endedUtc"]),
                            "failureSnapshot")
                    pair["snapshot"] = snapshot["status"]
                else:
                    pair["snapshot"] = "MISSING"
            pairs.append(pair)
        require(len(ends) == len(ids) and all(p.name == f"d2-peer-{scope}-{read(p.name)['id']}-end.json" and
                    read(p.name)["id"] in ids for p in ends), "endInventory")
        if scope == "initial":
            require(len(ids) <= 2 and len({p["tenant"] for p in pairs if p["scope"] == scope}) == len(ids),
                    "sessionInventory")
        else:
            require(len(ids) <= 1, "seedInvocationInventory")
    result.update(clientPairs=pairs, observerDispositions=observers, scopesNotReachedOrMissing=missing,
                  phaseLogCorrelation="REQUIRES_INDEPENDENT_RAW_JOB_LOG_REVIEW")
    if row["scenarioOutcome"] != "success":
        return dict(result, status="SCENARIO_FAILED_OR_NOT_RUN")
    expected_pairs = 2 if baseline else 16
    require(not missing and len(pairs) == expected_pairs and
            all(p["outcome"] == "RESPONSE_PARSED" and p["httpStatus"] == 200 for p in pairs),
            "successfulScenarioCoverage")
    if not all(p["sqlBracketed"] for p in pairs) or not all(
            o["status"] == "ready" and o["cleanup"] == "exited" for o in observers):
        return dict(result, status="SCENARIO_PASS_DIAGNOSTICS_INCOMPLETE")
    return dict(result, status="SCENARIO_PASS_EVIDENCE_REVIEW_PENDING")


def main():
    root = Path.cwd()
    expected = dict(zip(("sourceHead", "baseSha", "checkout", "run", "attempt", "scenario", "arm", "os"),
                        (os.environ[k] for k in ("SOURCE_HEAD", "BASE_SHA", "GITHUB_SHA", "GITHUB_RUN_ID",
                                                  "GITHUB_RUN_ATTEMPT", "SCENARIO", "ARM", "EXPECTED_OS"))))
    out = root / "TestResults/rel755c4-verification.json"
    try:
        row = load_json(read_owned(root, Path("TestResults/rel755c4-cell.json")).decode("utf-8-sig"))
        result = verify(root, row, expected)
    except (OSError, ValueError, TypeError, KeyError, AttributeError, ET.ParseError) as ex:
        result = {"schema": "REL755C4_CELL_VERIFICATION_V1", **expected, "status": "EVIDENCE_REJECTED",
                  "errorType": type(ex).__name__, "officialEligible": False}
    with out.open("x", encoding="utf-8") as f:
        json.dump(result, f, indent=2)
    print(result["status"])
    return 0 if result["status"] == "SCENARIO_PASS_EVIDENCE_REVIEW_PENDING" else 1


if __name__ == "__main__":
    sys.exit(main())
