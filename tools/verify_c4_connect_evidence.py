"""Validate source-bound C.4 comparison evidence, never mask a scenario failure."""
import collections
import datetime
import hashlib
import json
import math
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
    result = datetime.datetime.fromisoformat(value.replace("Z", "+00:00"))
    require(result.utcoffset() == datetime.timedelta(0), "Timestamp must be UTC")
    return result

# 250 ms configured sampling interval + 1000 ms command budget + 250 ms
# scheduling allowance. These are evidence quality gates, not request budgets.
MAX_SQL_GAP_MS = 1500
CLOCK_TOLERANCE_MS = 250
TENANTS = ("tenant-a", "tenant-b")
ROUTES = ("C2_SESSION", "C4_TRIPS", "C4_LINES", "C4_AR", "C4_CASES")
EXPECTED_COUNTS = collections.Counter({
    (tenant, route): (3 if tenant == "tenant-a" else 1)
    for tenant in TENANTS for route in ROUTES[:2]
})
EXPECTED_COUNTS.update({("tenant-a", route): 5 for route in ROUTES[2:]})
# Independent copy of the 13 standalone C.4 expected rows from
# App02c4DevFixture.Verify, not inferred from actual or receipt counts.
EXPECTED_SQL = [
    "AR|375.0000|375.0000|7|FROZEN",
    "CASE|13.000|RECEIVED|0", "CASE|25.000|APPLIED|1",
    "COUNTS|2|2|1|1|1|0|0",
    "DELIVERY-EFFECT|AR-GROSS|0.000|375.0000",
    "DELIVERY-EFFECT|COGS|0.000|250.0000",
    "DELIVERY-EFFECT|PHYSICAL-OUT|-25.000|-250.0000",
    "DELIVERY-EFFECT|RIGHT-A-USED|-25.000|0.0000",
    "DELIVERY|PARTIALLY_DELIVERED|25.000|375.0000|250.0000|LOCAL|04 Duong DEV, Khu DEV, HCM, VN",
    "LOAD|40.000|400.0000|MANIFEST_LOAD",
    "PHYSICAL|C2-MAIN|60.000|600.0000",
    "PHYSICAL|C2-TRUCK|15.000|150.0000",
    "RIGHT|HELD|40.000|25.000|15.000",
]

def milliseconds(delta):
    return delta.total_seconds() * 1000

def finite_between(value, low, high):
    return type(value) in (int, float) and math.isfinite(value) and low <= value < high

def positive_pid(value):
    return type(value) is int and value > 0

def canonical_id(value):
    return isinstance(value, str) and re.fullmatch("[a-f0-9]{32}", value) is not None

def chronology(*times):
    parsed = [utc(t) for t in times]
    require(all(a <= b for a, b in zip(parsed, parsed[1:])), "Reversed lifecycle chronology")

def verify_sql(sql, checkout):
    require(canonical_id(sql["runId"]) and sql["source"] == checkout
            and sql["fixtureVersion"] == 1 and sql["matches"] is True
            and sql["expected"] == EXPECTED_SQL == sql["actual"]
            and sql["expectedTenantBEffects"] == sql["actualTenantBEffects"] == 0,
            "Original SQL comparison mismatch")
    dates = sql["dates"]
    business_date = datetime.date.fromisoformat(dates["BusinessDate"])
    due_date = datetime.date.fromisoformat(dates["DueDate"])
    require(business_date != datetime.date(2000, 1, 1) and due_date-business_date == datetime.timedelta(days=7),
            "Original SQL due date mismatch")

def phases(group, expected):
    by_phase = {row["phase"]: row for row in group}
    require(len(group) == len(by_phase) and set(by_phase) == set(expected), "Missing or duplicate lifecycle phase")
    return by_phase

def verify_inventory(counts):
    require(counts == EXPECTED_COUNTS, "Unexpected exact C4 request inventory")

def verify_observer(observer, cleanup, raw, checkout, nonce, tenant):
    for row in (observer, cleanup, raw[0]):
        require(row["source"] == checkout and row["runId"] == nonce and row["profile"] == "app02c4"
                and row["scope"] == "browser" and row["tenant"] == tenant, "SQL observer identity mismatch")
    proof = observer["startupProof"]
    require(observer["schema"] == "DEV_SQL_OBSERVER_V1" and observer["implementation"] == "managedChild"
            and observer["status"] == "ready" and observer["readinessSource"] == "flushedSample"
            and proof["status"] == "ready" and observer["startupFailure"] == "none"
            and observer["startupBudgetMs"] == 4000 and finite_between(observer["startupElapsedMs"], 0, 4000)
            and observer["handshakeTransport"] == "syncPrivatePipe" and observer["startupPollMode"] == "dedicatedThread"
            and finite_between(observer["handshakeElapsedMs"], 0, 4000)
            and observer["handshakeElapsedMs"] <= observer["startupElapsedMs"], "SQL observer admission")
    chronology(observer["jobAttachedUtc"], observer["handshakeStartedUtc"], observer["handshakeSentUtc"],
               observer["startupPollStartedUtc"], observer["startupPollCompletedUtc"], observer["startupDecisionUtc"],
               observer["endedUtc"])
    require(cleanup["schema"] == "DEV_SQL_OBSERVER_CLEANUP_V1" and cleanup["cleanup"] == "exited"
            and cleanup["exitCode"] == 0, "Incomplete SQL cleanup")
    require(len(raw) >= 5 and raw[0]["event"] == "start" and raw[0]["schema"] == "DEV_SQL_OBSERVER_V1"
            and positive_pid(observer["pid"]) and raw[0]["pid"] == raw[0]["observerPid"] == observer["pid"]
            and raw[1]["event"] == "available" and raw[1]["sampleIntervalMs"] == 250
            and raw[1]["commandTimeoutMs"] == 1000 and raw[-1]["event"] == "stop"
            and raw[-1]["reason"] == "parentEnded" and raw[-1]["finalSampleStatus"] == "usable",
            "SQL raw startup or stop proof mismatch")
    samples = raw[2:-1]
    require(all(row["event"] == "sample" and row["truncated"] is False
                and isinstance(row["rows"], list) and len(row["rows"]) <= 32 for row in samples)
            and all(row["finalSample"] is False for row in samples[:-1]) and samples[-1]["finalSample"] is True,
            "Partial SQL observation")
    for key, raw_value in {
        "handshakeUtc": raw[0]["handshakeUtc"], "childStartUtc": raw[0]["utc"],
        "availableUtc": raw[1]["utc"], "firstSampleStartedUtc": samples[0]["startedUtc"],
        "firstSampleUtc": samples[0]["utc"],
    }.items():
        require(utc(proof[key]) == utc(raw_value), "SQL flushed startup proof differs from raw")
    chronology(observer["handshakeStartedUtc"], raw[0]["handshakeUtc"], raw[0]["utc"], raw[1]["utc"],
               samples[0]["startedUtc"], samples[0]["utc"], observer["startupDecisionUtc"])
    connection = raw[1]["connection"]
    require(connection["mode"] == "syncChild" and connection["attempts"] == 1 and connection["outcome"] == "opened"
            and connection["timeoutMs"] == 2000 and finite_between(connection["elapsedMs"], 0, 2000)
            and all(connection[k] is None for k in ("sqlNumber", "sqlState", "sqlSeverity")), "SQL observer connection")
    chronology(raw[0]["utc"], connection["startedUtc"], connection["endedUtc"], raw[1]["utc"])
    previous = raw[1]["utc"]
    for row in samples:
        chronology(previous, row["startedUtc"], row["utc"])
        require(milliseconds(utc(row["utc"])-utc(previous)) <= MAX_SQL_GAP_MS, "Excessive SQL sampling gap")
        previous = row["utc"]
    chronology(previous, raw[-1]["utc"], cleanup["utc"])
    return samples

def verify_bracket(samples, begin, finish):
    require(begin <= finish, "Reversed request interval")
    stamps = [utc(row["utc"]) for row in samples]
    before = [t for t in stamps if t <= begin]
    after = [t for t in stamps if t >= finish]
    require(before and after, "Missing request-tenant SQL bracket")
    gap = max(milliseconds(begin-max(before)), milliseconds(min(after)-finish))
    require(gap <= MAX_SQL_GAP_MS, "Excessive SQL bracket gap")
    # Validate interior coverage too, rather than only the endpoints.
    bracket = [t for t in stamps if max(before) <= t <= min(after)]
    require(all(0 <= milliseconds(b-a) <= MAX_SQL_GAP_MS for a, b in zip(bracket, bracket[1:])),
            "Excessive interior SQL gap")
    return gap

def verify_request(group, api, proxy, host):
    browser = phases(group, ("fetch-start", "fetch-headers", "network-start", "network-headers",
                            "network-finished", "parse-start", "parse-complete"))
    start = browser["fetch-start"]
    tenant, route, page_id = start["tenant"], start["route"], start["pageId"]
    require(route in ROUTES and canonical_id(page_id)
            and type(start["connection"]) is int and start["connection"] > 0
            and all(row["tenant"] == tenant and row["route"] == route and row["pageId"] == page_id
                    and row["connection"] == start["connection"] and row["duringTeardown"] is False for row in group)
            and browser["fetch-headers"]["status"] == browser["network-headers"]["status"] == 200,
            "Unexpected browser status or identity")
    for seq in (("fetch-start", "fetch-headers", "parse-start", "parse-complete"),
                ("network-start", "network-headers", "network-finished")):
        chronology(*(browser[p]["utc"] for p in seq))
    elapsed = [browser[p]["elapsedMs"] for p in ("fetch-start", "fetch-headers", "parse-start", "parse-complete")]
    require(all(finite_between(t, 0, 90000) for t in elapsed)
            and elapsed == sorted(elapsed), "Reversed browser elapsed chronology")
    a = phases(api, ("start", "end"))
    p = phases(proxy, ("ingress", "upstream-request", "upstream-headers", "upstream-end", "client-finish"))
    require(all(row["schema"] == "D2_PEER_API_V1" and row["route"] == route
                and row["apiPid"] == host["apiPid"] for row in api)
            and a["end"]["status"] == 200 and a["end"]["faulted"] is False
            and a["end"]["requestAborted"] is False and a["end"]["responseStarted"] is True
            and finite_between(a["end"]["elapsedMs"], 0, 90000), "API correlation incomplete or wrong host")
    require(all(row["schema"] == "DEV_HTTP_PROXY_V1" and row["route"] == route
                and row["vitePid"] == host["vitePid"] for row in proxy)
            and p["upstream-headers"]["status"] == p["client-finish"]["status"] == 200,
            "Proxy correlation incomplete or wrong host")
    chronology(a["start"]["utc"], a["end"]["utc"])
    chronology(*(p[k]["utc"] for k in ("ingress", "upstream-request", "upstream-headers", "upstream-end")))
    chronology(p["upstream-headers"]["utc"], p["client-finish"]["utc"])
    begin = utc(start["utc"])
    finish = max(utc(browser["network-finished"]["utc"]), utc(browser["parse-complete"]["utc"]))
    tolerance = datetime.timedelta(milliseconds=CLOCK_TOLERANCE_MS)
    require(utc(host["utc"]) <= begin <= finish
            and all(begin-tolerance <= utc(row["utc"]) <= finish+tolerance for row in api + proxy)
            and utc(p["upstream-request"]["utc"])-tolerance <= utc(a["start"]["utc"])
            <= utc(p["upstream-headers"]["utc"])+tolerance,
            "Stale or out-of-window server lifecycle")
    return tenant, route, begin, finish

def verify_milestones(milestones, browser_groups, checkout, nonce):
    pages = collections.defaultdict(list)
    for row in milestones:
        require(row["schema"] == "C4_CONNECT_MILESTONE_V1" and row["source"] == checkout
                and row["runId"] == nonce and row["tenant"] in TENANTS and canonical_id(row["pageId"])
                and type(row["connection"]) is int and row["connection"] >= 0, "Milestone identity mismatch")
        pages[row["pageId"]].append(row)
    require(len(pages) == 3 and set(pages) == {g[0]["pageId"] for g in browser_groups.values()},
            "Missing or unexpected C4 page milestones")
    expected = {"initial-ar": "tenant-a", "reconnect-lookup": "tenant-a",
                "recovery-ready": "tenant-a", "peer-empty": "tenant-b"}
    observed = {}
    for page_id, entries in pages.items():
        chronology(*(r["utc"] for r in entries))
        tenant = entries[0]["tenant"]
        require(all(r["tenant"] == tenant for r in entries), "Milestone tenant changed")
        allowed = {"navigation-start", "connect-start", "connect-click-returned", "assertion-start",
                   "assertion-pass", "teardown-start", "page-closed"}
        require(all(r["phase"] in allowed for r in entries), "Unexpected successful milestone")
        prior = {}
        for row in entries:
            requests = row["requests"]
            require(len({r["id"] for r in requests}) == len(requests), "Duplicate milestone request")
            current = {}
            for request in requests:
                group = browser_groups[request["id"]]
                require(group[0]["pageId"] == page_id and group[0]["route"] == request["route"]
                        and len(request["phases"]) == len(set(request["phases"]))
                        and set(request["phases"]) <= {r["phase"] for r in group},
                        "Milestone request identity mismatch")
                current[request["id"]] = set(request["phases"])
            # The snapshot is emitted synchronously in the same Node process as the
            # request observations. Allow equal millisecond stamps to straddle the
            # snapshot, but not coherently omitted earlier events or future events.
            at = utc(row["utc"])
            for id, group in browser_groups.items():
                if group[0]["pageId"] != page_id:
                    continue
                earlier = {r["phase"] for r in group if utc(r["observedUtc"]) < at}
                possible = {r["phase"] for r in group if utc(r["observedUtc"]) <= at}
                actual = current.get(id, set())
                require(earlier <= actual <= possible, "Milestone snapshot differs from raw observations")
            require(all(id in current and values <= current[id] for id, values in prior.items()),
                    "Milestone observation regressed")
            prior = current
        teardown = [r for r in entries if r["phase"] == "teardown-start"]
        closed = [r for r in entries if r["phase"] == "page-closed"]
        require(len(teardown) == 1 and len(closed) <= 1
                and (not closed or utc(teardown[0]["utc"]) <= utc(closed[0]["utc"])), "Teardown milestone missing")
        connections = [r for r in entries if r["phase"] == "connect-start"]
        require([r["connection"] for r in connections] == list(range(1, len(connections)+1)),
                "Connect sequence mismatch")
        for connect in connections:
            index = connect["connection"]
            segment = [r for r in entries if r["connection"] == index and r["phase"] in
                       ("connect-start", "connect-click-returned", "assertion-start", "assertion-pass")]
            grouped = phases(segment, ("connect-start", "connect-click-returned", "assertion-start", "assertion-pass"))
            chronology(*(grouped[k]["utc"] for k in
                         ("connect-start", "connect-click-returned", "assertion-start", "assertion-pass")))
            checkpoint = grouped["assertion-start"]["checkpoint"]
            require(checkpoint == grouped["assertion-pass"]["checkpoint"] and expected.get(checkpoint) == tenant
                    and checkpoint not in observed and utc(grouped["assertion-pass"]["utc"]) <= utc(teardown[0]["utc"]),
                    "Missing or duplicate UI checkpoint")
            observed[checkpoint] = (page_id, index)
            ids = [g for g in browser_groups.values() if g[0]["pageId"] == page_id and g[0]["connection"] == index
                   and g[0]["route"] in ROUTES[:2]]
            require(collections.Counter(g[0]["route"] for g in ids) == collections.Counter(ROUTES[:2])
                    and all(utc(next(r["utc"] for r in g if r["phase"] == "parse-complete"))
                            <= utc(grouped["assertion-pass"]["utc"])+datetime.timedelta(milliseconds=CLOCK_TOLERANCE_MS)
                            for g in ids), "Connect UI checkpoint lacks parsed session/trips")
    require(set(observed) == set(expected) and observed["initial-ar"][0] == observed["reconnect-lookup"][0]
            and observed["initial-ar"][1] == 1 and observed["reconnect-lookup"][1] == 2
            and observed["recovery-ready"][1] == observed["peer-empty"][1] == 1,
            "Unexpected C4 UI checkpoint inventory")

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
    verify_sql(sql, checkout)
    require(sql_files[0].name == nonce + "-sql.json", "Original SQL receipt filename mismatch")
    browser_dir = ROOT / "web" / "test-results-app02c4" / nonce
    report = browser_dir / "junit.xml"
    junit = ET.parse(report).getroot()
    cases = junit.findall("./testsuite/testcase")
    require(junit.tag == "testsuites" and int(junit.attrib["tests"]) == 1
            and all(int(junit.attrib[k]) == 0 for k in ("failures", "errors", "skipped"))
            and len(cases) == 1 and not any(cases[0].find(k) is not None for k in ("failure", "error", "skipped")),
            "Original C.4 browser result not PASS")
    require(digest(report) == sql["browserReportSha256"].lower()
            and digest(ROOT / "web/e2e-app02c4/delivery.spec.ts") == sql["browserFixtureSha256"].lower(),
            "Browser evidence digest mismatch")
    receipt = dict(context, nonce=nonce, sqlCells=len(sql["expected"]), browserTests=1,
                   browserReportSha256=digest(report), sqlSha256=digest(sql_files[0]))
    witness_files = list(browser_dir.rglob("c4-connect-http.ndjson"))
    milestone_files = list(browser_dir.rglob("c4-connect-milestones.ndjson"))
    if context["arm"] == "baseline":
        require(not witness_files and not milestone_files and not (sql_dir / nonce).exists()
                and not (RESULTS / "c4-server-markers.txt").exists(), "Baseline unexpectedly instrumented")
    else:
        require(context["arm"] == "instrumented" and len(witness_files) == len(milestone_files) == 1,
                "Missing unique browser witness")
        host = read(sql_dir / nonce / "c4-host.json")
        startup = read(sql_dir / nonce / "d2-peer-browser-startup.json")
        for row in (host, startup):
            require(row["source"] == checkout and row["runId"] == nonce and row["profile"] == "app02c4",
                    "Host or startup identity mismatch")
        require(host["schema"] == "C4_CONNECT_HOST_V1" and host["scope"] == "browser"
                and positive_pid(host["apiPid"]) and positive_pid(host["vitePid"]) and host["apiPid"] != host["vitePid"]
                and startup["schema"] == "D2_PEER_STARTUP_V1" and startup["direction"] == "browser"
                and startup["tenantAStarted"] is True and startup["tenantBStarted"] is True,
                "Host or observer startup proof mismatch")
        chronology(startup["utc"], host["utc"])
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
        observer_pids = set()
        for tenant in TENANTS:
            stem = sql_dir / nonce / ("d2-peer-browser-" + tenant)
            observer = read(Path(str(stem) + "-observer.json"))
            cleanup = read(Path(str(stem) + "-cleanup.json"))
            raw = rows(Path(str(stem) + "-sql.ndjson"))
            samples[tenant] = verify_observer(observer, cleanup, raw, checkout, nonce, tenant)
            chronology(observer["startupDecisionUtc"], startup["utc"], host["utc"], cleanup["utc"])
            observer_pids.add(observer["pid"])
        require(len(observer_pids | {host["apiPid"], host["vitePid"]}) == 4, "Observer/host PID collision")
        counts = collections.Counter()
        max_gap = 0
        for id, group in browser_groups.items():
            tenant, route, begin, finish = verify_request(group, markers["D2_PEER_HTTP"][id],
                                                           markers["DEV_HTTP_PROXY"][id], host)
            counts[(tenant, route)] += 1
            max_gap = max(max_gap, verify_bracket(samples[tenant], begin, finish))
        verify_inventory(counts)
        verify_milestones(rows(milestone_files[0]), browser_groups, checkout, nonce)
        receipt.update(clientIds=len(browser_groups), apiIds=len(markers["D2_PEER_HTTP"]),
                       proxyIds=len(markers["DEV_HTTP_PROXY"]), usableSqlSamples=sum(map(len, samples.values())),
                       maxSqlBracketGapMs=max_gap, sqlGapBudgetMs=MAX_SQL_GAP_MS,
                       apiPid=host["apiPid"], vitePid=host["vitePid"],
                       browserWitnessSha256=digest(witness_files[0]),
                       milestoneSha256=digest(milestone_files[0]), uiCheckpoints=4)
    (RESULTS / "c4-connect-verification.json").write_text(json.dumps(receipt, indent=2), encoding="utf-8")
    print("C.4 diagnostic evidence verified (not proof of absence of timeout)")

if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, TypeError, IndexError, ET.ParseError) as error:
        # Preserve the original scenario receipt. This is a diagnostic failure, not
        # an alternative business verdict or proof that the scenario failed.
        (RESULTS / "c4-connect-verification.json").write_text(json.dumps({
            "schema": "C4_CONNECT_DIAGNOSTIC_FAILURE_V1",
            "sourceHead": os.environ.get("SOURCE_HEAD"), "checkout": os.environ.get("GITHUB_SHA"),
            "run": os.environ.get("GITHUB_RUN_ID"), "attempt": os.environ.get("GITHUB_RUN_ATTEMPT"),
            "arm": os.environ.get("ARM"), "iteration": os.environ.get("ITERATION"),
            "status": "DIAGNOSTIC_EVIDENCE_INCOMPLETE",
            "reason": str(error) if type(error) is ValueError and re.fullmatch(r"[A-Za-z0-9 ._/-]{1,100}", str(error)) else type(error).__name__,
        }, indent=2), encoding="utf-8")
        raise SystemExit("C4 diagnostic evidence incomplete: " + type(error).__name__) from None
