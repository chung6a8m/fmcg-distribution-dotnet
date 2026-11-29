"""Validate source-bound C.4 comparison evidence, never mask a scenario failure."""
import collections
import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as ET

ROOT = Path.cwd()
RESULTS = ROOT / "TestResults"

def require(condition, message):
    if not condition:
        raise ValueError(message)

def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))

def rows(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8-sig").splitlines() if line.strip()]

def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def utc(value):
    return datetime.datetime.fromisoformat(value.replace("Z", "+00:00"))

def main():
    context = read(RESULTS / "c4-connect-comparison.json")
    checkout = subprocess.check_output(["git", "rev-parse", "HEAD"], text=True).strip()
    require(context["schema"] == "C4_CONNECT_COMPARISON_V1" and context["sourceHead"] == os.environ["SOURCE_HEAD"]
            and context["checkout"] == checkout == os.environ["GITHUB_SHA"]
            and context["run"] == os.environ["GITHUB_RUN_ID"] and context["attempt"] == os.environ["GITHUB_RUN_ATTEMPT"]
            and context["arm"] == os.environ["ARM"] and context["iteration"] == int(os.environ["ITERATION"])
            and context["scenarioOutcome"] == "success", "Comparison identity/outcome mismatch")
    sql_dir = RESULTS / "app02c4"
    sql_files = list(sql_dir.glob("*-sql.json"))
    require(len(sql_files) == 1, "Expected one original C.4 SQL receipt")
    sql = read(sql_files[0])
    nonce = sql["runId"]
    require(re.fullmatch("[a-f0-9]{32}", nonce) and sql_files[0].name == nonce + "-sql.json"
            and sql["source"] == checkout and sql["matches"] is True and sql["expected"] == sql["actual"]
            and len(sql["expected"]) > 0 and sql["expectedTenantBEffects"] == sql["actualTenantBEffects"] == 0,
            "Original SQL comparison mismatch")
    browser_dir = ROOT / "web" / "test-results-app02c4" / nonce
    report = browser_dir / "junit.xml"
    junit = ET.parse(report).getroot()
    require(int(junit.attrib["tests"]) == 1 and all(int(junit.attrib.get(k, 0)) == 0 for k in ("failures", "errors", "skipped")),
            "Original C.4 browser result not PASS")
    require(digest(report) == sql["browserReportSha256"].lower()
            and digest(ROOT / "web/e2e-app02c4/delivery.spec.ts") == sql["browserFixtureSha256"].lower(),
            "Browser evidence digest mismatch")
    receipt = dict(context, nonce=nonce, sqlCells=len(sql["expected"]), browserTests=1,
                   browserReportSha256=digest(report), sqlSha256=digest(sql_files[0]))
    witness_files = list(browser_dir.rglob("c4-connect-http.ndjson"))
    if context["arm"] == "baseline":
        require(not witness_files and not (sql_dir / nonce).exists()
                and not (RESULTS / "c4-server-markers.txt").exists(), "Baseline unexpectedly instrumented")
    else:
        require(context["arm"] == "instrumented" and len(witness_files) == 1, "Missing unique browser witness")
        browser_groups = collections.defaultdict(list)
        for row in rows(witness_files[0]):
            require(row["schema"] == "C4_CONNECT_BROWSER_V1" and row["source"] == checkout
                    and row["runId"] == nonce and row["tenant"] in ("tenant-a", "tenant-b")
                    and re.fullmatch("[a-f0-9]{32}", row["id"]), "Browser witness identity mismatch")
            browser_groups[row["id"]].append(row)
        markers = {"D2_PEER_HTTP": collections.defaultdict(list), "DEV_HTTP_PROXY": collections.defaultdict(list)}
        for line in (RESULTS / "c4-server-markers.txt").read_text(encoding="utf-8-sig").splitlines():
            prefix, raw = line.split(" ", 1)
            row = json.loads(raw)
            markers[prefix][row["id"]].append(row)
        require(set(browser_groups) == set(markers["D2_PEER_HTTP"]) == set(markers["DEV_HTTP_PROXY"]),
                "Client/API/proxy ID inventories differ")
        samples = {}
        for tenant in ("tenant-a", "tenant-b"):
            stem = sql_dir / nonce / ("d2-peer-browser-" + tenant)
            observer = read(Path(str(stem) + "-observer.json"))
            cleanup = read(Path(str(stem) + "-cleanup.json"))
            raw = rows(Path(str(stem) + "-sql.ndjson"))
            for row in (observer, cleanup, raw[0]):
                require(row["source"] == checkout and row["runId"] == nonce and row["profile"] == "app02c4"
                        and row["scope"] == "browser" and row["tenant"] == tenant, "SQL observer identity mismatch")
            require(observer["status"] == "ready" and cleanup["cleanup"] == "exited" and cleanup["exitCode"] == 0
                    and raw[-1]["event"] == "stop" and raw[-1]["reason"] == "parentEnded"
                    and raw[-1]["finalSampleStatus"] == "usable", "Incomplete SQL observation/cleanup")
            require(not any(row["event"] in ("sampleUnavailable", "unavailable") or row.get("truncated") is True for row in raw),
                    "SQL observation gap")
            samples[tenant] = [row for row in raw if row["event"] == "sample"]
            require(len(samples[tenant]) >= 2, "Missing SQL samples")
        counts = collections.Counter()
        max_gap = 0
        for id, group in browser_groups.items():
            by_phase = {row["phase"]: row for row in group}
            require(len(group) == len(by_phase) and set(by_phase) == {"fetch-start", "fetch-headers",
                    "network-start", "network-headers", "network-finished"}, "Incomplete/failed browser request " + id)
            start, end = by_phase["fetch-start"], by_phase["network-finished"]
            tenant, route = start["tenant"], start["route"]
            require(route in ("C2_SESSION", "C4_TRIPS", "C4_LINES", "C4_AR", "C4_CASES")
                    and all(row["tenant"] == tenant and row["route"] == route for row in group)
                    and by_phase["fetch-headers"]["status"] == by_phase["network-headers"]["status"] == 200,
                    "Unexpected browser status or route")
            counts[(tenant, route)] += 1
            api = markers["D2_PEER_HTTP"][id]
            proxy = markers["DEV_HTTP_PROXY"][id]
            require(len(api) == 2 and {row["phase"] for row in api} == {"start", "end"}
                    and all(row["schema"] == "D2_PEER_API_V1" and row["route"] == route for row in api)
                    and len({row["apiPid"] for row in api}) == 1, "API correlation incomplete")
            terminal = next(row for row in api if row["phase"] == "end")
            require(terminal["status"] == 200 and terminal["faulted"] is False and terminal["requestAborted"] is False,
                    "API terminal failure")
            require(len(proxy) == 5 and {row["phase"] for row in proxy} == {"ingress", "upstream-request",
                    "upstream-headers", "upstream-end", "client-finish"}
                    and all(row["schema"] == "DEV_HTTP_PROXY_V1" and row["route"] == route for row in proxy)
                    and len({row["vitePid"] for row in proxy}) == 1
                    and all(row["status"] == 200 for row in proxy if row["phase"] in ("upstream-headers", "client-finish")),
                    "Proxy correlation incomplete")
            # Temporal brackets, not a unique mapping to a SQL SPID.
            begin = utc(start["utc"])
            finish = utc(end["utc"])
            before = [utc(row["utc"]) for row in samples[tenant] if utc(row["utc"]) <= begin]
            after = [utc(row["utc"]) for row in samples[tenant] if utc(row["utc"]) >= finish]
            require(before and after, "Missing request-tenant SQL bracket")
            max_gap = max(max_gap, (begin-max(before)).total_seconds()*1000, (min(after)-finish).total_seconds()*1000)
        for route in ("C2_SESSION", "C4_TRIPS"):
            require(counts[("tenant-a", route)] == 3 and counts[("tenant-b", route)] == 1,
                    "Expected three A and one B connection probes")
        for route in ("C4_LINES", "C4_AR", "C4_CASES"):
            require(counts[("tenant-a", route)] >= 3 and counts[("tenant-b", route)] == 0, "Missing delivery refresh witnesses")
        receipt.update(clientIds=len(browser_groups), apiIds=len(markers["D2_PEER_HTTP"]),
                       proxyIds=len(markers["DEV_HTTP_PROXY"]), usableSqlSamples=sum(map(len, samples.values())),
                       maxSqlBracketGapMs=max_gap, browserWitnessSha256=digest(witness_files[0]))
    (RESULTS / "c4-connect-verification.json").write_text(json.dumps(receipt, indent=2), encoding="utf-8")
    print("C.4 diagnostic evidence verified (not proof of absence of timeout)")

if __name__ == "__main__":
    main()
