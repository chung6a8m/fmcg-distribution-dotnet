"""Strict cell identity and inventory; runtime results and diagnostic completeness stay separate."""
import hashlib
import json
import os
from pathlib import Path
import re
import sys

from verify_dev_http_evidence import read_owned, require, utc
from verify_app00a_jobs import load_json

SHA = re.compile(r"[0-9a-f]{40}\Z")
NONCE = re.compile(r"[0-9a-f]{32}\Z")
POLICIES = {"windows-2022": (20348, "Legacy15", "15.0"),
            "windows-2025": (26100, "Win2025LocalDb17", "17.0")}


def verify_identity(row, expected):
    require(row.get("schema") == "REL755C3_CELL_V1" and
            row.get("scope") == "NONOFFICIAL_DIAGNOSTIC_ONLY" and
            all(row.get(k) == v for k, v in expected.items()), "cellIdentity")
    require(all(SHA.fullmatch(row[k]) for k in ("sourceHead", "baseSha", "checkout")), "sha")
    require(all(re.fullmatch(r"[1-9][0-9]*", row[k]) for k in ("run", "attempt")), "attempt")
    require(row["scenario"] in ("VerifyFinance", "D2") and row["arm"] in ("baseline", "instrumented"), "scenario")
    build, policy, _ = POLICIES[row["os"]]
    require(row["build"] == build and row["policy"] == policy and
            re.fullmatch(r"[0-9.]{1,32}", row["imageVersion"]), "runner")
    require(utc(row["startedUtc"]) <= utc(row["endedUtc"]), "time")
    require(row["bootstrapOutcome"] in ("success", "failure", "skipped", "cancelled") and
            row["scenarioOutcome"] in ("success", "failure", "skipped", "cancelled"), "outcome")


def verify(root, row, expected):
    verify_identity(row, expected)
    result = {"schema": "REL755C3_CELL_VERIFICATION_V1", **expected,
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
    profile = "app03-7" if row["scenario"] == "VerifyFinance" else "app02d2"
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
    if profile == "app03-7":
        markers = list(folders[0].glob("resume-session-http-*.json"))
        if row["arm"] == "baseline":
            require(not markers and not (folders[0] / "resume-witness-coverage.json").exists(), "baselineLeak")
        else:
            coverage_path = folders[0] / "resume-witness-coverage.json"
            if coverage_path.exists():
                coverage = read("resume-witness-coverage.json")
                require(coverage["source"] == row["checkout"] and coverage["runId"] == run_id and
                        coverage["profile"] == profile and coverage["schema"] == "APP03_RESUME_WITNESS_COVERAGE_V1", "coverageIdentity")
                result["coverage"] = coverage["status"]
                result["probes"] = len(coverage["probes"])
                if row["scenarioOutcome"] == "success":
                    require(coverage["status"] == "CLIENT_SQL_READY_FOR_REVIEW" and len(coverage["probes"]) == 6 and
                            len(markers) == 12, "financeCoverage")
            elif row["scenarioOutcome"] == "success":
                raise ValueError("missingFinanceCoverage")
    else:
        confirms = []
        for slot in ("A", "B"):
            scope = "D2-09-" + slot
            starts = list(folders[0].glob(f"d2-peer-{scope}-*-start.json"))
            if row["arm"] == "baseline":
                require(not starts and not (folders[0] / f"d2-peer-{scope}-startup.json").exists(), "baselineLeak")
                continue
            for start in starts:
                first = read(start.name)
                if first.get("route") != "C2_CONFIRM":
                    continue
                ident = first["id"]
                require(NONCE.fullmatch(ident) and start.name == f"d2-peer-{scope}-{ident}-start.json", "confirmId")
                last = read(f"d2-peer-{scope}-{ident}-end.json")
                for item in (first, last):
                    require(item["source"] == row["checkout"] and item["runId"] == run_id and
                            item["direction"] == scope and item["id"] == ident and item["route"] == "C2_CONFIRM" and
                            item["tenant"] == "tenant-" + slot.lower() and item["timeoutMs"] == 3000 and
                            item["casePhase"] in ("stock-origin-seed", "stock-foreign-seed"), "confirmIdentity")
                require(first["casePhase"] == last["casePhase"] and first["startedUtc"] == last["startedUtc"] and
                        first["apiPid"] == last["apiPid"] and first["vitePid"] == last["vitePid"], "confirmPair")
                confirms.append({"id": ident, "scope": scope, "phase": first["casePhase"], "outcome": last["outcome"]})
            if row["scenarioOutcome"] == "success":
                require({c["phase"] for c in confirms if c["scope"] == scope} ==
                        {"stock-origin-seed", "stock-foreign-seed"} and
                        sum(c["scope"] == scope for c in confirms) == 2, "confirmInventory")
                startup = read(f"d2-peer-{scope}-startup.json")
                require(startup["source"] == row["checkout"] and startup["runId"] == run_id and
                        startup["direction"] == scope and startup["tenantAStarted"] is True and
                        startup["tenantBStarted"] is True, "observerStartup")
                for tenant in ("tenant-a", "tenant-b"):
                    obs = read(f"d2-peer-{scope}-{tenant}-observer.json")
                    clean = read(f"d2-peer-{scope}-{tenant}-cleanup.json")
                    require(all(x["source"] == row["checkout"] and x["runId"] == run_id and
                                x["tenant"] == tenant and x["scope"] == scope for x in (obs, clean)) and
                            obs["status"] == "ready" and clean["cleanup"] == "exited" and clean["exitCode"] == 0,
                            "observerLifecycle")
                    read_owned(root, folder / f"d2-peer-{scope}-{tenant}-sql.ndjson")
        result["confirmPairs"] = confirms
    return dict(result, status="SCENARIO_PASS_EVIDENCE_REVIEW_PENDING" if row["scenarioOutcome"] == "success"
                else "SCENARIO_FAILED_OR_NOT_RUN")


def main():
    root = Path.cwd()
    expected = dict(zip(("sourceHead", "baseSha", "checkout", "run", "attempt", "scenario", "arm", "os"),
                        (os.environ[k] for k in ("SOURCE_HEAD", "BASE_SHA", "GITHUB_SHA", "GITHUB_RUN_ID",
                                                  "GITHUB_RUN_ATTEMPT", "SCENARIO", "ARM", "EXPECTED_OS"))))
    out = root / "TestResults/rel755c3-verification.json"
    try:
        row = load_json(read_owned(root, Path("TestResults/rel755c3-cell.json")).decode("utf-8-sig"))
        result = verify(root, row, expected)
    except (OSError, ValueError, TypeError, KeyError, AttributeError) as ex:
        result = {"schema": "REL755C3_CELL_VERIFICATION_V1", **expected, "status": "EVIDENCE_REJECTED",
                  "errorType": type(ex).__name__, "officialEligible": False}
    with out.open("x", encoding="utf-8") as f:
        json.dump(result, f, indent=2)
    print(result["status"])
    return 0 if result["status"] == "SCENARIO_PASS_EVIDENCE_REVIEW_PENDING" else 1


if __name__ == "__main__":
    sys.exit(main())
