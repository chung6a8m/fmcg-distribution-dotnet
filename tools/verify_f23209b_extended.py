"""F232-09B: separate D2-18 and D2-17 diagnostic coverage, never acceptance."""
import argparse
import json
import re
from collections import defaultdict
from pathlib import Path
from xml.etree import ElementTree as ET

from verify_f23209_d2_witness import inspect_scope, load, require, utc, durable

SALE_PHASES = {"f232-old-ar", "f232-old-custody", "f232-new-sale"}
SUCCESS_STAGES = ["connection_open", "transaction_started", "validate_enter",
                  "delivery_batch_enter", "delivery_batch_returned", "validate_returned",
                  "commit_enter", "commit_returned"]
ALLOWED_STAGES = set(SUCCESS_STAGES) | {"fault", "rollback_enter", "rollback_returned",
                                       "rollback_not_confirmed", "request_fault"}
CONNECT_ROUTES = {"C1_SESSION", "D2_TRIPS"}
CONNECT_STAGES = ["installed", "navigation-start", "connect-start", "click-returned", "assertion-start"]
SUCCESS_FETCH = {"fetch-start", "fetch-headers", "parse-start", "parse-complete",
                 "network-start", "network-headers", "network-finished"}


def provenance(row, source, nonce, run, attempt, schema):
    require(row["schema"] == schema and row["source"] == source and row["checkoutSha"] == source
            and row["runId"] == nonce and row["githubRun"] == run and row["attempt"] == attempt,
            "source/run/attempt mismatch")


def transport(records, correlation, route):
    rows = records.get(correlation, [])
    require(all(row["route"] == route for row in rows), "relay route mismatch")
    api = [r for r in rows if r["schema"] == "D2_PEER_API_V1"]
    proxy = [r for r in rows if r["schema"] == "DEV_HTTP_PROXY_V1"]
    starts = [r for r in api if r["phase"] == "start"]
    ends = [r for r in api if r["phase"] == "end"]
    require(len(starts) <= 1 and len(ends) <= 1 and len(api) == len(starts) + len(ends),
            "ambiguous API lifecycle")
    require(len(proxy) == len({r["phase"] for r in proxy}), "duplicate proxy phase")
    if starts and ends:
        require(starts[0]["apiPid"] == ends[0]["apiPid"]
                and utc(starts[0]["utc"]) <= utc(ends[0]["utc"]), "API identity/order mismatch")
    require(len({p["vitePid"] for p in proxy}) <= 1, "proxy PID mismatch")
    return starts, ends, {p["phase"]: p for p in proxy}


def exact_success_transport(starts, ends, proxy, status):
    require(len(starts) == len(ends) == 1, "missing API terminal pair")
    end = ends[0]
    require(not end["faulted"] and not end["requestAborted"] and end["status"] == status,
            "API outcome mismatch")
    require(set(proxy) == {"ingress", "upstream-request", "upstream-headers",
                           "upstream-end", "client-finish"}, "proxy success lifecycle incomplete")
    require(proxy["upstream-headers"]["status"] == proxy["client-finish"]["status"] == status,
            "proxy status mismatch")


def classify_transaction(stages, observed, snapshot_start):
    # A missing row is not rollback. A committed/rejected command is durable
    # only when the independent snapshot agrees with a prior terminal marker.
    names = [s["phase"] for s in stages]
    if "commit_returned" in names and "rollback_returned" in names:
        return "CONFLICTING_TERMINALS"
    if "commit_returned" in names:
        terminal = stages[names.index("commit_returned")]
        if utc(terminal["utc"]) <= utc(snapshot_start) and observed in ("DURABLE_APPLIED", "DURABLE_REJECTED"):
            return "COMMIT_RETURNED_AND_DURABLE"
        return "COMMIT_RETURNED_SNAPSHOT_UNCONFIRMED"
    if "rollback_returned" in names:
        terminal = stages[names.index("rollback_returned")]
        if utc(terminal["utc"]) <= utc(snapshot_start) and observed == "NO_COMMAND_OBSERVED":
            return "ROLLBACK_RETURNED_AND_NO_ROW"
        return "ROLLBACK_RETURNED_SNAPSHOT_UNCONFIRMED"
    return "TRANSACTION_OUTCOME_UNKNOWN"


def inspect_sale_commands(directory, scope, records):
    case = load(directory / f"f232-{scope}-case.json")
    tenant = case["tenant"]
    sql = {r["correlationId"]: r for r in case["rows"] or []}
    samples_path = directory / f"d2-peer-{scope}-{tenant}-sql.ndjson"
    samples = [json.loads(line) for line in samples_path.read_text(encoding="utf-8-sig").splitlines()]
    commands = []
    for path in sorted(directory.glob(f"f232-{scope}-*-identity.json")):
        identity = load(path)["identity"]
        if identity["route"] != "D2_POST" or identity["casePhase"] not in SALE_PHASES:
            continue
        key = identity["id"]
        client_start = load(directory / f"d2-peer-{scope}-{key}-start.json")
        client = load(directory / f"d2-peer-{scope}-{key}-end.json")
        require(client["id"] == key and client_start["id"] == key
                and client["casePhase"] == identity["casePhase"], "command/client identity mismatch")
        starts, ends, proxy = transport(records, key, "D2_POST")
        require(len(starts) == len(ends) == 1, f"{scope}/{identity['casePhase']}: API terminal missing")
        end = ends[0]
        require(starts[0]["apiPid"] == client_start["apiPid"] == client["apiPid"]
                and all(p["vitePid"] == client["vitePid"] for p in proxy.values()),
                "client/relay PID mismatch")
        tx = end["saleTransaction"]
        require(tx["truncated"] is False, "transaction stage overflow")
        stages = tx["stages"]
        names = [r["phase"] for r in stages]
        require(stages and set(names) <= ALLOWED_STAGES and
                all(0 <= a["elapsedMs"] <= b["elapsedMs"] for a, b in zip(stages, stages[1:])),
                "invalid transaction stages")
        if "connection_open" in names:
            require(type(tx["spid"]) is int and tx["spid"] > 0
                    and isinstance(tx["clientConnectionId"], str)
                    and re.fullmatch(r"[0-9a-fA-F-]{36}", tx["clientConnectionId"])
                    and tx["clientConnectionId"] != "00000000-0000-0000-0000-000000000000",
                    "missing original SQL connection identity")
        observed = durable(sql[key]) if key in sql else "SQL_UNAVAILABLE"
        disposition = classify_transaction(stages, observed, case["startedUtc"])
        require(disposition != "CONFLICTING_TERMINALS", "contradictory transaction terminals")
        if case["caseOutcome"] == "PASS":
            require(client["outcome"] == "RESPONSE_PARSED" and client["status"] == 200,
                    "successful original command lacks response")
            exact_success_transport(starts, ends, proxy, 200)
            require(names == SUCCESS_STAGES and disposition == "COMMIT_RETURNED_AND_DURABLE"
                    and observed == "DURABLE_APPLIED", "successful original sale terminal mismatch")
        elif client["outcome"] == "RESPONSE_PARSED" and not end["faulted"]:
            exact_success_transport(starts, ends, proxy, client["status"])
        else:
            require("ingress" in proxy and "upstream-request" in proxy,
                    "faulted command proxy ingress missing")
        matched = []
        if "delivery_batch_enter" in names and tx["spid"]:
            begin = stages[names.index("delivery_batch_enter")]
            candidates = [s for s in stages[names.index("delivery_batch_enter")+1:]
                          if s["phase"] in ("delivery_batch_returned", "fault", "request_fault")]
            boundary = candidates[0] if candidates else end
            for sample in samples:
                if sample["event"] != "sample":
                    continue
                if utc(sample["startedUtc"]) <= utc(boundary["utc"]) and utc(sample["utc"]) >= utc(begin["utc"]):
                    matched.extend({"utc": sample["utc"], "row": row}
                                   for row in sample["rows"] if row["spid"] == tx["spid"])
        commands.append({"id": key, "phase": identity["casePhase"], "commandId": identity["commandId"],
                         "clientOutcome": client["outcome"], "clientElapsedMs": client["elapsedMs"],
                         "apiElapsedMs": end["elapsedMs"], "apiFaulted": end["faulted"],
                         "requestAborted": end["requestAborted"], "sqlObserved": observed,
                         "transactionDisposition": disposition, "spid": tx["spid"],
                         "clientConnectionId": tx["clientConnectionId"], "stages": stages,
                         "proxyPhases": sorted(proxy), "batchMatchedSampleCount": len(matched),
                         "batchMatchedSamples": matched[:32],
                         "note": "Matched SPID and overlapping batch window, not proof of causal statement delay."})
    require(len(commands) == len({c["phase"] for c in commands}) <= 3, "duplicate sale phase")
    if case["caseOutcome"] == "PASS":
        require({c["phase"] for c in commands} == SALE_PHASES, "missing sale commands")
    return commands


def inspect_connect(path, slot, arm, records, source, nonce, run, attempt):
    rows = [json.loads(line) for line in path.read_text(encoding="utf-8-sig").splitlines()]
    require(rows, "empty connect witness")
    page = rows[0]["pageId"]
    tenant = "tenant-a" if slot == "A" else "tenant-b"
    for i, row in enumerate(rows, 1):
        provenance(row, source, nonce, run, attempt, "F23209B_CONNECT_V1")
        require(row["ordinal"] == i and row["pageId"] == page and row["tenant"] == tenant
                and row["arm"] == arm and row["kind"] in ("milestone", "fetch", "network"),
                "connect identity/ordinal mismatch")
    markers = [r for r in rows if r["kind"] == "milestone" and r["phase"] != "page-closed"]
    terminal = [r for r in markers if r["phase"] in ("connect-pass", "connect-fail")]
    require(len(terminal) == 1 and markers[-1] == terminal[0], "missing connect assertion terminal")
    outcome = terminal[0]["phase"]
    before = [r["phase"] for r in markers[:-1]]
    require(before == CONNECT_STAGES[:len(before)] and before and before[0] == "installed",
            "connect milestone order/install failure")
    if outcome == "connect-pass":
        require(before == CONNECT_STAGES, "successful connect incomplete")
    ids = defaultdict(list)
    for row in rows:
        if row["kind"] != "milestone":
            require(re.fullmatch(r"[0-9a-f]{32}", row["id"]) and row["route"] in CONNECT_ROUTES,
                    "invalid browser correlation")
            ids[row["id"]].append(row)
    requests = []
    for key, events in ids.items():
        route = events[0]["route"]
        require(all(e["route"] == route for e in events), "browser route mismatch")
        phases = [e["phase"] for e in events]
        require(len(phases) == len(set(phases)) and "fetch-start" in phases, "duplicate/missing fetch start")
        starts, ends, proxy = transport(records, key, route)
        if outcome == "connect-pass":
            require(set(phases) == SUCCESS_FETCH and all(e.get("status", 200) == 200 for e in events),
                    "successful dependency lifecycle incomplete")
            exact_success_transport(starts, ends, proxy, 200)
        at_assertion = [e["phase"] for e in events if e["ordinal"] < terminal[0]["ordinal"]]
        requests.append({"id": key, "route": route, "atAssertion": at_assertion,
                         "observedPhases": phases, "apiStart": bool(starts), "apiEnd": bool(ends),
                         "apiStatus": ends[0]["status"] if ends else None,
                         "proxyPhases": sorted(proxy)})
    require(len(requests) == len({r["route"] for r in requests}) <= 2, "duplicate connect dependency")
    if outcome == "connect-pass":
        require({r["route"] for r in requests} == CONNECT_ROUTES, "missing connect dependencies")
    return {"slot": slot, "arm": arm, "outcome": outcome, "requests": requests,
            "assertionUtc": terminal[0]["observedUtc"],
            "note": "Missing terminal observations are unknown; events after assertion are retained separately."}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, default=Path("TestResults"))
    parser.add_argument("--browser-root", type=Path, default=Path("web/test-results-app02d2"))
    parser.add_argument("--source", required=True)
    parser.add_argument("--run", required=True)
    parser.add_argument("--attempt", required=True)
    args = parser.parse_args()
    summary = {"schema": "F23209B_REVIEW_V1", "source": args.source, "githubRun": args.run,
               "attempt": args.attempt, "diagnosticOnly": True, "rootCause": "NOT_CERTIFIED",
               "saleScopes": [], "connectScopes": [], "gaps": []}
    try:
        reports = list((args.root / "app02d2").glob("*/sql-review.json"))
        require(len(reports) == 1, "missing/duplicate original D2 report")
        directory = reports[0].parent
        nonce = directory.name
        report = load(reports[0])
        require(report["source"] == args.source and report["runId"] == nonce, "original report provenance")
        cases = {c["caseId"] + "-" + c["scope"]: c for c in report["cases"]}
        require(len(cases) == len(report["cases"]) == 36, "original D2 case inventory")
        relay = load(directory / "f23209b-relay.json")
        provenance(relay, args.source, nonce, args.run, args.attempt, "F23209B_RELAY_V1")
        require(relay["dropped"] == 0 and 0 < len(relay["records"]) <= 4096, "relay incomplete")
        records = defaultdict(list)
        for row in relay["records"]:
            require(re.fullmatch(r"[0-9a-f]{32}", row["id"])
                    and row["schema"] in ("D2_PEER_API_V1", "DEV_HTTP_PROXY_V1"), "invalid relay row")
            records[row["id"]].append(row)
        for slot in ("A", "B"):
            scope = "D2-18-" + slot
            row = {"scope": scope, "original": cases[scope]["status"]}
            summary["saleScopes"].append(row)
            try:
                row["inventory"] = inspect_scope(directory, scope, cases[scope],
                                                 args.source, args.run, args.attempt)
            except Exception as exc:
                summary["gaps"].append(f"{scope}/inventory: {type(exc).__name__}: {exc}")
            try:
                row["transactions"] = inspect_sale_commands(directory, scope, records)
            except Exception as exc:
                summary["gaps"].append(f"{scope}/transaction: {type(exc).__name__}: {exc}")
        junit = ET.parse(args.browser_root / nonce / "junit.xml")
        for slot in ("A", "B"):
            tests = [t for t in junit.iter("testcase") if f"tenant {slot} D2-17 " in t.attrib.get("name", "")]
            require(len(tests) == 1, f"D2-17/{slot}: missing JUnit case")
            browser_pass = all(tests[0].find(tag) is None for tag in ("failure", "error", "skipped"))
            primary = None
            for arm in ("primary", "secondary"):
                path = directory / "connect-witness" / f"f23209b-connect-{slot}-{arm}.ndjson"
                if arm == "secondary" and not path.exists() and primary == "connect-fail" and not browser_pass:
                    summary["connectScopes"].append({"slot": slot, "arm": arm, "outcome": "NOT_EXECUTED_AFTER_PRIMARY_FAIL"})
                    continue
                try:
                    result = inspect_connect(path, slot, arm, records, args.source, nonce, args.run, args.attempt)
                    if arm == "primary":
                        primary = result["outcome"]
                    require(not browser_pass or result["outcome"] == "connect-pass", "JUnit/connect outcome mismatch")
                    summary["connectScopes"].append(result)
                except Exception as exc:
                    summary["gaps"].append(f"D2-17/{slot}/{arm}: {type(exc).__name__}: {exc}")
    except Exception as exc:
        summary["gaps"].append(f"{type(exc).__name__}: {exc}")
    summary["diagnostics"] = "COMPLETE" if not summary["gaps"] and len(summary["saleScopes"]) == 2 \
        and len(summary["connectScopes"]) == 4 else "INCOMPLETE"
    args.root.mkdir(parents=True, exist_ok=True)
    (args.root / "f23209b-review.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({**summary, "saleScopes": [{"scope": s["scope"], "original": s["original"],
          "transactions": len(s.get("transactions", []))} for s in summary["saleScopes"]]}, indent=2))
    return 0 if summary["diagnostics"] == "COMPLETE" else 1


if __name__ == "__main__":
    raise SystemExit(main())
