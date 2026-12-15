"""Classify original C3 and diagnostic completeness separately. Never waive a failed scenario."""
import hashlib
import json
import math
import os
import re
from datetime import datetime
from pathlib import Path
import xml.etree.ElementTree as ET

GUID = re.compile(r"[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}")
HEX = re.compile(r"[a-f0-9]{32}")
EXPECTED = [
    "CONFIRM|CONFIRMED|DIRECT|03 Duong DEV, Khu DEV, HCM, VN",
    "COUNTS|5|2|2|2|0|0|0",
    "LEDGER|PHYSICAL-IN|C2-TRUCK|10.000|100.0000",
    "LEDGER|PHYSICAL-IN|C2-TRUCK|15.000|150.0000",
    "LEDGER|PHYSICAL-OUT|C2-MAIN|-10.000|-100.0000",
    "LEDGER|PHYSICAL-OUT|C2-MAIN|-15.000|-150.0000",
    "MANIFEST|LOADED|PREPARED|APPLIED|10.000|100.0000",
    "MANIFEST|LOADED|PREPARED|APPLIED|15.000|150.0000",
    "PHYSICAL|C2-MAIN|75.000|750.0000",
    "PHYSICAL|C2-TRUCK|25.000|250.0000",
    "POOL|75.000|15.000|60.000",
    "RIGHT|40.000|0.000|0.000|15.000",
]


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def rows(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8-sig").splitlines() if line.strip()]


def time(value):
    return datetime.fromisoformat(value.replace("Z", "+00:00"))


def exactly(items, label):
    if len(items) != 1:
        raise ValueError(label)
    return items[0]


def phase(records, name):
    return exactly([r for r in records if r.get("phase") == name], name)


def validate_browser(records, source, run):
    if not records or any(r.get("schema") != "C3_SHIPTO_BROWSER_V1" or r.get("source") != source
                          or r.get("runId") != run or r.get("tenant") != "tenant-a" for r in records):
        raise ValueError("browser_identity")
    start = phase(records, "network-start")
    cid, cmd = start.get("id"), start.get("commandId")
    if not isinstance(cid, str) or not HEX.fullmatch(cid) or not isinstance(cmd, str) or not GUID.fullmatch(cmd):
        raise ValueError("command_identity")
    if any(r.get("id") is not None and (r.get("id") != cid or r.get("route") != "C1_SHIP_TO") for r in records):
        raise ValueError("unexpected_correlation")
    phase(records, "fetch-start")
    exactly([r for r in records if r.get("phase") in ("network-finished", "network-failed")], "network_terminal")
    assertion = exactly([r for r in records if r.get("phase") in ("assertion-pass", "assertion-fail")], "assertion_terminal")
    beginning = phase(records, "assertion-start")
    teardown = phase(records, "teardown-start")
    if not time(beginning["observedUtc"]) <= time(assertion["observedUtc"]) <= time(teardown["observedUtc"]):
        raise ValueError("assertion_order")
    if assertion["phase"] == "assertion-pass":
        for name in ("network-headers", "fetch-headers"):
            if phase(records, name).get("status") != 200:
                raise ValueError("success_http")
        for name in ("parse-start", "parse-complete", "network-finished"):
            phase(records, name)
    return cid, cmd, start, assertion


def validate_snapshot(doc, source, run, cid, cmd, github_run, attempt):
    if (doc.get("schema"), doc.get("source"), doc.get("runId"), doc.get("correlation"), doc.get("commandId"),
        doc.get("githubRun"), doc.get("attempt"), doc.get("status")) != (
            "C3_SHIPTO_COMMAND_STATE_V1", source, run, cid, cmd, github_run, attempt, "observed"):
        raise ValueError("snapshot_identity")
    snapshots = doc.get("snapshots", [])
    if len(snapshots) != 2 or {r.get("tenant") for r in snapshots} != {"tenant-a", "tenant-b"}:
        raise ValueError("snapshot_tenants")
    values = {}
    for r in snapshots:
        if r.get("status") != "observed":
            raise ValueError("snapshot_unavailable")
        v = tuple(r.get(k) for k in ("commandRows", "selectionRows", "appliedRows", "matchedRows"))
        if any(type(x) is not int or x < 0 for x in v):
            raise ValueError("snapshot_counts")
        values[r["tenant"]] = v
    if values["tenant-b"] != (0, 0, 0, 0):
        raise ValueError("peer_effect")
    return values["tenant-a"]


def finite_ms(value):
    return type(value) in (int, float) and math.isfinite(value) and value >= 0


def matched_samples(samples, spid, conn, window_start, window_end):
    # Count sample records, not rows. Do not attribute later pooled/reused
    # connections to the original request. Sampling intervals are observations,
    # not proof that a wait or CPU delta caused the browser failure.
    return sum(1 for sample in samples
               if window_start <= time(sample["utc"]) and time(sample["startedUtc"]) <= window_end
               and any(row.get("spid") == spid and str(row.get("connectionId")).lower() == conn.lower()
                       for row in sample.get("rows", [])))


def sql_attribution(matched, window_ms, assertion_passed):
    if matched > 0:
        return "MATCHED_SAMPLES_NOT_CAUSAL"
    if assertion_passed and window_ms < 250:
        return "SHORT_SUCCESS_NO_MATCHED_SAMPLE"
    return "INCOMPLETE_NO_MATCHED_SQL_SAMPLE"


def abort_attribution(end, tx, stages):
    # Callback observation is not the originating browser abort or exact
    # cancellation onset. Only compare same-API monotonic markers here.
    witness = tx.get("abortWitness")
    terminal = end.get("requestAborted")
    if (not isinstance(witness, dict) or witness.get("registered") is not True
            or type(witness.get("alreadyRequestedAtRegistration")) is not bool or type(terminal) is not bool
            or not finite_ms(end.get("elapsedMs")) or "callback" not in witness):
        return {"status": "INCOMPLETE_ABORT_WITNESS"}
    callback = witness["callback"]
    preexisting = witness["alreadyRequestedAtRegistration"]
    if callback is None:
        status = "INCOMPLETE_ABORT_CALLBACK_MISSING" if terminal or preexisting else "NO_ABORT_OBSERVED"
        return {"status": status}
    if (not isinstance(callback, dict) or not terminal or not finite_ms(callback.get("elapsedMs"))
            or callback["elapsedMs"] > end["elapsedMs"]):
        return {"status": "INCOMPLETE_ABORT_CALLBACK_INVALID"}
    try:
        if time(callback["utc"]).utcoffset() is None:
            raise ValueError("naive")
    except (KeyError, TypeError, AttributeError, ValueError):
        return {"status": "INCOMPLETE_ABORT_CALLBACK_INVALID"}
    fault = next((s for s in stages if s.get("phase") in ("fault", "request_fault")), None)
    if fault is None:
        order = "NO_FAULT_OBSERVED"
    elif callback["elapsedMs"] < fault["elapsedMs"]:
        order = "CALLBACK_BEFORE_FAULT"
    elif callback["elapsedMs"] > fault["elapsedMs"]:
        order = "CALLBACK_AFTER_FAULT"
    else:
        order = "SAME_MONOTONIC_TIME"
    return {"status": "PREEXISTING_ABORT" if preexisting else "ABORT_CALLBACK_OBSERVED",
            "callbackUtc": callback["utc"], "callbackElapsedMs": callback["elapsedMs"],
            "firstFaultElapsedMs": fault["elapsedMs"] if fault is not None else None,
            "faultOrder": order}


def proxy_attribution(proxy, end, assertion_passed):
    # The Vite witness emits a fixed phase inventory. A client terminal alone
    # does not establish an upstream terminal or a coherent HTTP outcome.
    def incomplete(reason):
        return {"status": "INCOMPLETE", "reason": reason}

    def valid_status(row):
        return type(row.get("status")) is int and 100 <= row["status"] <= 599

    allowed = ("ingress", "upstream-request", "upstream-headers", "upstream-end",
               "upstream-aborted", "upstream-error", "proxy-error", "client-finish", "client-close")
    events = {}
    for row in proxy:
        name = row.get("phase")
        if name not in allowed:
            return incomplete("UNKNOWN_PHASE")
        if name in events:
            return incomplete("DUPLICATE_PHASE")
        events[name] = row
    if not all(name in events for name in ("ingress", "upstream-request")):
        return incomplete("MISSING_REQUEST_PATH")
    clients = [name for name in ("client-finish", "client-close") if name in events]
    if len(clients) != 1:
        return incomplete("CLIENT_TERMINAL")
    client = clients[0]
    headers = events.get("upstream-headers")
    normal = "upstream-end" in events
    errors = [name for name in ("upstream-aborted", "upstream-error", "proxy-error") if name in events]
    if not normal and not errors:
        return incomplete("MISSING_UPSTREAM_TERMINAL")
    if normal and errors:
        return incomplete("CONFLICTING_UPSTREAM_TERMINAL")
    if (normal or "upstream-aborted" in errors or "upstream-error" in errors) and headers is None:
        return incomplete("MISSING_UPSTREAM_HEADERS")
    if (not valid_status(end) or type(end.get("responseStarted")) is not bool
            or (headers is not None and not valid_status(headers))
            or (client == "client-finish" and not valid_status(events[client]))):
        return incomplete("INVALID_HTTP_STATUS")
    if headers is not None and end["responseStarted"] and end["status"] != headers["status"]:
        return incomplete("API_PROXY_STATUS_MISMATCH")
    if normal and client == "client-finish" and headers["status"] != events[client]["status"]:
        return incomplete("UPSTREAM_CLIENT_STATUS_MISMATCH")
    if assertion_passed:
        if (not normal or client != "client-finish" or end["responseStarted"] is not True
                or end["status"] != 200 or headers["status"] != 200 or events[client]["status"] != 200):
            return incomplete("SUCCESS_DELIVERY_NOT_RECONCILED")
        return {"status": "NORMAL_HTTP_200"}
    # A failed assertion can coexist with a completed HTTP response or an
    # observed transport failure. Neither establishes the cause of failure.
    if normal:
        return {"status": "UPSTREAM_COMPLETE_CLIENT_FINISHED" if client == "client-finish"
                else "UPSTREAM_COMPLETE_CLIENT_CLOSED"}
    return {"status": "ERROR_PATH_OBSERVED", "errorPhases": errors}


def validate_observer(evidence, source, run, tenant, start, assertion, spid, conn, window_start, window_end):
    stem = "d2-peer-shipto-" + tenant
    log = rows(evidence / (stem + "-sql.ndjson"))
    first = exactly([r for r in log if r.get("event") == "start"], "observer_start")
    last = exactly([r for r in log if r.get("event") == "stop"], "observer_stop")
    for row in (first, read(evidence / (stem + "-observer.json")), read(evidence / (stem + "-cleanup.json"))):
        if (row.get("source"), row.get("runId"), row.get("profile"), row.get("scope"), row.get("tenant")) != (source, run, "app02c3", "shipto", tenant):
            raise ValueError("observer_identity")
    startup = read(evidence / (stem + "-observer.json"))
    cleanup = read(evidence / (stem + "-cleanup.json"))
    if startup.get("status") != "ready" or cleanup.get("cleanup") != "exited" or cleanup.get("exitCode") != 0:
        raise ValueError("observer_lifecycle")
    if last.get("reason") != "parentEnded" or last.get("finalSampleStatus") != "usable":
        raise ValueError("observer_terminal")
    samples = [r for r in log if r.get("event") == "sample"]
    if not samples or any(r.get("truncated") is not False for r in samples) or any(r.get("event") in ("sampleUnavailable", "unavailable") for r in log):
        raise ValueError("observer_gap")
    if (not any(time(r["utc"]) <= min(time(start["observedUtc"]), window_start) for r in samples)
            or not any(time(r["utc"]) >= max(time(assertion["observedUtc"]), window_end) for r in samples)):
        raise ValueError("observer_does_not_bracket")
    return matched_samples(samples, spid, conn, window_start, window_end)


def validate(root, receipt):
    arm, source = receipt["arm"], receipt["checkout"]
    if (receipt.get("schema") != "C3_SHIPTO_COMPARISON_V1"
        or receipt.get("sourceHead") != os.environ["SOURCE_HEAD"] or source != os.environ["GITHUB_SHA"]
        or str(receipt.get("run")) != os.environ["GITHUB_RUN_ID"] or str(receipt.get("attempt")) != os.environ["GITHUB_RUN_ATTEMPT"]
        or arm not in ("baseline", "instrumented") or arm != os.environ["ARM"] or str(receipt.get("iteration")) != os.environ["ITERATION"]
        or receipt.get("bootstrapOutcome") != "success" or receipt.get("predecessorOutcome") != "success"):
        raise ValueError("cell_identity")
    browser = exactly(list((root / "web/test-results-app02c3").glob("*/junit.xml")), "c3_junit_inventory")
    run = browser.parent.name
    if not HEX.fullmatch(run):
        raise ValueError("run_id")
    case = exactly(list(ET.parse(browser).iter("testcase")), "c3_test_inventory")
    if "C.2 reservation becomes two partial manifests and a failed attempt rolls back" not in case.get("name", ""):
        raise ValueError("c3_test_identity")
    failed = case.find("failure") is not None or case.find("error") is not None
    if case.find("skipped") is not None:
        raise ValueError("c3_skip")
    outcome = receipt.get("scenarioOutcome")
    if outcome not in ("success", "failure") or (outcome == "success" and failed):
        raise ValueError("scenario_outcome")
    if outcome == "success":
        raw = read(root / "TestResults/app02c3" / (run + "-sql.json"))
        if (raw.get("runId") != run or raw.get("source") != source or raw.get("expected") != EXPECTED or raw.get("actual") != EXPECTED
            or raw.get("matches") is not True or raw.get("expectedTenantBEffects") != 0 or raw.get("actualTenantBEffects") != 0):
            raise ValueError("original_sql")
        for field, path in (("browserFixtureSha256", root / "web/e2e-app02c3/load.spec.ts"), ("browserReportSha256", browser)):
            if str(raw.get(field)).lower() != hashlib.sha256(path.read_bytes()).hexdigest():
                raise ValueError("original_sql_hash")
    if arm == "baseline":
        return {"runId": run, "scenario": outcome, "diagnostics": "BASELINE_NOT_INSTRUMENTED"}
    evidence = root / "TestResults/app02c3" / run
    cid, cmd, start, assertion = validate_browser(rows(browser.parent / "shipto-browser.ndjson"), source, run)
    snapshot = read(evidence / "shipto-command-state.json")
    counts = validate_snapshot(snapshot, source, run, cid, cmd, str(receipt["run"]), str(receipt["attempt"]))
    if type(snapshot.get("browserExit")) is not int or (snapshot["browserExit"] != 0) != failed:
        raise ValueError("browser_exit")
    if any(time(r["startedUtc"]) < time(assertion["observedUtc"]) or time(r["utc"]) < time(r["startedUtc"]) for r in snapshot["snapshots"]):
        raise ValueError("snapshot_order")
    markers = []
    for line in (root / "TestResults/c3-shipto-server-markers.txt").read_text(encoding="utf-8-sig").splitlines():
        if line.startswith(("D2_PEER_HTTP ", "DEV_HTTP_PROXY ")):
            row = json.loads(line.split(" ", 1)[1])
            if row.get("id") == cid:
                markers.append(row)
    if any(r.get("route") != "C1_SHIP_TO" for r in markers):
        raise ValueError("wrong_server_route")
    api = [r for r in markers if r.get("schema") == "D2_PEER_API_V1"]
    proxy = [r for r in markers if r.get("schema") == "DEV_HTTP_PROXY_V1"]
    api_start, end = phase(api, "start"), phase(api, "end")
    proxy_delivery = proxy_attribution(proxy, end, assertion["phase"] == "assertion-pass")
    if api_start.get("apiPid") != end.get("apiPid") or len({r.get("vitePid") for r in proxy}) != 1:
        raise ValueError("host_identity")
    tx = end.get("shipToTransaction", {})
    if tx.get("commandId") != cmd or tx.get("tenant") != "tenant-a" or tx.get("truncated") is not False:
        raise ValueError("transaction_identity")
    spid, conn = tx.get("spid"), tx.get("clientConnectionId")
    if type(spid) is not int or spid <= 0 or not isinstance(conn, str) or not GUID.fullmatch(conn):
        raise ValueError("sql_connection")
    stages = tx.get("stages", [])
    if (not stages or any(not finite_ms(s.get("elapsedMs")) for s in stages)
            or any(a["elapsedMs"] > b["elapsedMs"] for a, b in zip(stages, stages[1:]))):
        raise ValueError("transaction_stages")
    committed = any(r.get("phase") == "commit_returned" for r in stages)
    if assertion["phase"] == "assertion-pass" and (not committed or counts != (1, 1, 1, 1) or end.get("faulted") is not False):
        raise ValueError("successful_shipto_not_reconciled")
    opened = phase(stages, "connection_open")
    terminal = next((s for s in stages if s.get("phase") in ("commit_returned", "fault", "request_fault")), None)
    if terminal is None or terminal["elapsedMs"] < opened["elapsedMs"]:
        raise ValueError("sql_window")
    window_start, window_end = time(opened["utc"]), time(terminal["utc"])
    if window_end < window_start:
        raise ValueError("sql_window")
    window_ms = terminal["elapsedMs"] - opened["elapsedMs"]
    matched = validate_observer(evidence, source, run, "tenant-a", start, assertion, spid, conn, window_start, window_end)
    peer_matched = validate_observer(evidence, source, run, "tenant-b", start, assertion, spid, conn, window_start, window_end)
    attribution = sql_attribution(matched, window_ms, assertion["phase"] == "assertion-pass")
    abort = abort_attribution(end, tx, stages)
    gaps = []
    if proxy_delivery["status"] == "INCOMPLETE":
        gaps.append("INCOMPLETE_PROXY_" + proxy_delivery["reason"])
    if attribution.startswith("INCOMPLETE"):
        gaps.append(attribution)
    if abort["status"].startswith("INCOMPLETE"):
        gaps.append(abort["status"])
    if peer_matched:
        gaps.append("UNEXPECTED_PEER_SQL_SAMPLE")
    # A fast SQL operation can fall between samples; zero rows never proves rollback.
    state = "COMMIT_RETURNED_MATCHED" if committed and counts == (1, 1, 1, 1) else "OBSERVATION_ONLY_ROLLBACK_UNPROVEN"
    return {"runId": run, "scenario": outcome, "diagnostics": "INCOMPLETE" if gaps else "CAPTURED",
            "diagnosticGaps": gaps, "correlation": cid, "commandId": cmd, "snapshotCounts": counts,
            "spid": spid, "clientConnectionId": conn, "sqlWindowMs": window_ms,
            "matchedSqlSamples": matched, "peerMatchedSqlSamples": peer_matched, "sqlAttribution": attribution,
            "abortAttribution": abort, "proxyAttribution": proxy_delivery,
            "transactionDisposition": state, "causality": "UNCONFIRMED"}


def main():
    root = Path.cwd()
    result = {"schema": "C3_SHIPTO_VERIFICATION_V1", "diagnostics": "INCOMPLETE"}
    try:
        receipt = read(root / "TestResults/c3-shipto-comparison.json")
        result.update({key: receipt.get(key) for key in ("sourceHead", "checkout", "run", "attempt", "arm", "iteration", "scenarioOutcome")})
        result.update(validate(root, receipt))
        code = 1 if result["diagnostics"] == "INCOMPLETE" else 0
    except Exception as exc:
        result["reason"] = str(exc) if isinstance(exc, ValueError) and re.fullmatch(r"[a-z_\-]+", str(exc)) else type(exc).__name__
        code = 1
    (root / "TestResults/c3-shipto-verification.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    print(json.dumps(result))
    return code


if __name__ == "__main__":
    raise SystemExit(main())
