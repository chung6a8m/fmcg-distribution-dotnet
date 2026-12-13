"""Independent raw gate for W3D handoff slice, NOT full W3D acceptance."""
import json
import os
import re
from pathlib import Path
from uuid import UUID
from datetime import datetime, timezone
from xml.etree import ElementTree

import verify_b01e3_w3c as w3c
import verify_b01e3_w3b as w3b


def check(ok, label):
    if not ok:
        raise SystemExit("W3D slice raw gate: " + label)


TENANTS = {"tenant-a", "tenant-b"}
TABLES = {
    "Trip", "StockPool", "StockRight", "BQuota", "PhysicalStockOpening",
    "PhysicalStockBalance", "PhysicalStockMovement", "BusinessSource",
    "BusinessSourceLine", "LedgerEffect", "TripManifest", "TripManifestLine",
    "F03Lot", "F03LotHold", "F03LotLoad", "F03LotIssue", "SaleDelivery",
    "DeliveryStockIssue", "ReceivableOpenItem", "CashReceipt", "ReceiptAllocation",
    "CashHandoverOffer", "CashHandoverAcceptance", "CashierCountEvidence",
    "D2ShipToBinding", "VerifiedCashEvidence", "B01E3CashDiscrepancy",
    "B01E3CashDiscrepancyAction", "B01E3CashDiscrepancyRecount",
    "D3BQuotaRelease", "D3TripUnloadLine", "App03LotUnload", "App05TripClosure",
    "BusinessCommand",
}


def index(rows):
    keyed = {(r["tenant"], r["table"]): (r["rows"], r["sha256"]) for r in rows}
    check(len(keyed) == len(rows) and set(keyed) == {(t, n) for t in TENANTS for n in TABLES},
          "exact digest inventory")
    check(all(type(n) is int and n >= 0 and re.fullmatch("[0-9a-fA-F]{64}", sha)
              for n, sha in keyed.values()), "digest format")
    return keyed


def verify_mismatch_close(proof, journey, ready):
    check(proof["tenant"] == "tenant-b" and proof["trip"] == journey["subject"]["trip"]
          and proof["actor"] == "app05-tenant-ops", "mismatch close scope")
    check(proof["path"] == "/api/synthetic/app05/trip-close/trips/" + proof["trip"] + "/close",
          "mismatch close path")
    req = proof["request"]
    check(set(req) == {"commandId", "expectedRevision"} and UUID(req["commandId"]).int != 0
          and req["expectedRevision"] == ready["body"]["revision"]
          and ready["body"]["canClose"] is False, "mismatch close original envelope")
    check(any(x["code"] == "CASH_OFFER_PENDING" for x in ready["body"]["blockers"]),
          "mismatch cash blocker")
    expected = {"status": 409, "body": {"code": "TRIP_CLOSE_NOT_READY"}}
    check(proof["rejected"] == proof["replay"] == expected, "mismatch close actual rejection and replay")
    check(proof["journalBefore"] == [] and len(proof["journal"]) == 1
          and proof["journal"] == proof["replayJournal"], "immutable close rejection journal")
    row = proof["journal"][0]
    check(row["TenantId"] == proof["tenant"] and row["ActorId"] == proof["actor"]
          and UUID(row["TripId"]) == UUID(proof["trip"]) and UUID(row["CommandId"]) == UUID(req["commandId"])
          and row["Code"] == "TRIP_CLOSE_NOT_READY"
          and re.fullmatch("[0-9A-Fa-f]{64}", row["PayloadHash"]) is not None, "close rejection identity")
    check(index(proof["before"]) == index(journey["afterReadiness"]) == index(proof["rejectedState"])
          == index(proof["replayState"]), "mismatch close protected SQL")
    finance_tables = {"d4accounting.Receipt", "d4accounting.Posting", "d4accounting.Journal",
                      "d4app.AccountingReport", "d4app.AccountingReportLine", "d4app.AccountingCase",
                      "d4app.AccountingCorrection"}
    before = proof["financeBefore"]
    check(len(before) == 2 * len(finance_tables)
          and {(r["tenant"], r["table"]) for r in before} == {(t, n) for t in TENANTS for n in finance_tables}
          and all(type(r["rows"]) is int and r["rows"] >= 0
                  and re.fullmatch("[0-9A-Fa-f]{64}", r["sha256"]) for r in before)
          and before == proof["financeAfter"], "mismatch close protected finance")


def verify(d, parent):
    check(d["schema"] == "B01E3_W3D_HANDOFF_SLICE_V3" and
          d["status"] == "SLICE_COMPLETE" and d["integratedAcceptance"] == "NOT_VERIFIED"
          and d["removed"] is True and d["failureType"] is None, "slice status")
    for k in ("source", "sourceHeadSha", "workflowRunId", "workflowAttempt", "runId"):
        check(d[k] == parent[k], "W3C same-run " + k)
    check(parent["status"] == "COMPLETE" and parent["removed"] is True, "W3C prerequisite")
    check(len(d["journeys"]) == 2 and {j["subject"]["tenant"] for j in d["journeys"]} == TENANTS,
          "exact journey inventory")
    observations = {(r["tenant"], r["stage"]): r for r in d["observations"]}
    expected = {(t, s) for t in TENANTS for s in ("unload", "unload-replay", "readiness")}
    expected.add(("tenant-a", "unload-source"))
    check(len(observations) == len(d["observations"]) and set(observations) == expected,
          "exact observation inventory")
    for j in d["journeys"]:
        subject = j["subject"]
        t, trip = subject["tenant"], subject["trip"]
        exact = t == "tenant-a"
        check(j["exact"] is exact, "arm")
        for field in ("trip", "warehouse", "sku", "vehicle", "right", "saleSource"):
            check(UUID(subject[field]).int != 0, "subject identity")
        resolved = [s for s in parent["sql"] if s["tenant"] == t and s["phase"] == "resolved"]
        check(len(resolved) == 1 and resolved[0]["trip"] == trip, "W3C resolved trip continuity")
        financial = resolved[0]["financial"]
        initial = dict(mainQty=6, mainCost=72000, vehicleQty=2, vehicleCost=24000,
                       granted=5, consumed=2, released=0, neverLoaded=0, returned=0,
                       returnCost=0, earlyReturned=0, poolQty=6, closures=0, receipts=1,
                       acceptances=int(exact), custody=0 if exact else 40000,
                       fund=40000 if exact else 0, outstanding=0)
        before, after = j["before"], j["after"]
        check(set(before) == set(after) == set(initial) | {"poolAllocated", "tripStatus"},
              "SQL field inventory")
        check(all(before[k] == v for k, v in initial.items()), "literal pre-return facts " + t)
        for a, b in (("custody", "custody"), ("fund", "fund"), ("acceptances", "acceptance"),
                     ("receipts", "receipts"), ("outstanding", "outstanding")):
            check(before[a] == financial[b], "W3C financial continuity " + a)
        final = dict(before)
        if exact:
            final.update(mainQty=8, mainCost=96000, vehicleQty=0, vehicleCost=0,
                         released=3, neverLoaded=1, returned=2, returnCost=24000, earlyReturned=2,
                         poolQty=8, poolAllocated=0, tripStatus="RECONCILING")
        check(after == final, "literal post-return facts " + t)
        start, committed, replayed = map(index, (j["start"], j["committed"], j["replayed"]))
        check(all(start[k] == committed[k] for k in start if k[0] != t), "peer unchanged")
        check(committed == replayed == index(j["afterReadiness"]), "replay and readiness unchanged")
        if not exact:
            check(all(start[k] == committed[k] for k in start if k[1] != "BusinessCommand"),
                  "rejection business digests")
        original, replay = [observations[t, s] for s in ("unload", "unload-replay")]
        check(original["request"] == replay["request"] and original["request"]["tripId"] == trip,
              "same body replay")
        check(UUID(original["request"]["commandId"]).int != 0, "command identity")
        a, b = original["response"], replay["response"]
        check(a["status"] == b["status"] and a["body"]["replayed"] is False
              and b["body"]["replayed"] is True, "HTTP/replay")
        check({k: v for k, v in a["body"].items() if k != "replayed"} ==
              {k: v for k, v in b["body"].items() if k != "replayed"}, "stable outcome")
        if exact:
            check(a["status"] == 200 and a["body"]["status"] == "APPLIED"
                  and a["body"]["outcomeCode"] == "TRIP_REMAINDER_UNLOADED", "exact unload")
            binding = observations[t, "unload-source"]
            check(binding["sourceRows"] == 1 and UUID(binding["sourceId"]) == UUID(a["body"]["sourceId"]),
                  "source lineage")
        else:
            check(a["status"] in (200, 422) and a["body"]["status"] == "REJECTED"
                  and a["body"]["reasonCode"] == "CASH_HANDOVER_PENDING" and a["body"]["sourceId"] is None,
                  "cash mismatch fence")
        ready = observations[t, "readiness"]["response"]
        check(ready["status"] == 200 and ready["body"]["tripId"] == trip
              and ready["body"]["canClose"] is False, "closure still blocked")
        if not exact:
            verify_mismatch_close(d["mismatchClose"], j, ready)


def verify_finance(d, root):
    f = d["finance"]
    journey = next(j for j in d["journeys"] if j["subject"]["tenant"] == "tenant-a")
    check(f["subject"] == journey["subject"], "D4 original subject")
    delivery, line = UUID(f["deliveryId"]), UUID(f["sourceLineId"])
    before, after = f["before"], f["after"]
    check(len(before["source"]) == 1 and before["source"] == after["source"],
          "one immutable original D4 source")
    s = before["source"][0]
    check(UUID(s["DeliveryId"]) == delivery and UUID(s["SourceLineId"]) == line and
          UUID(s["BusinessSourceId"]) == UUID(journey["subject"]["saleSource"]) and
          UUID(s["TripId"]) == UUID(journey["subject"]["trip"]), "D4 source identity")
    check(all(before[k] == [] for k in ("receipts", "postings", "reportLines", "journal")),
          "no seeded finance effects")
    check(len(after["receipts"]) == len(after["postings"]) == 1 and
          after["reportLines"] == [] and len(after["journal"]) == 2, "finance inventory")
    receipt, posting = after["receipts"][0], after["postings"][0]
    check(UUID(receipt["DeliveryId"]) == delivery and
          UUID(receipt["SourceLineId"]) == UUID(posting["SourceLineId"]) == line and
          UUID(posting["ReceiptId"]) == UUID(receipt["Id"]) and
          posting["Kind"] == "BASE" and posting["Mapping"] == "DELIVERY", "finance SQL keys")
    expected = dict(Quantity=2, Gross=40000, Ar=0, Cost=24000)
    for row in (s, receipt, posting):
        check(all(row[k] == val for k, val in expected.items()), "literal D4 amounts")
    browser_dir = root / "w3d-finance" / "tenant-a"
    browser = json.loads((browser_dir / "browser.json").read_text(encoding="utf-8"))
    check(browser == f["browser"] and browser["status"] == "PASS" and
          browser["runId"] == d["runId"] and browser["tenant"] == "tenant-a" and
          UUID(browser["trip"]) == UUID(journey["subject"]["trip"]) and
          UUID(browser["delivery"]) == delivery and UUID(browser["sourceLine"]) == line,
          "standalone browser scope")
    cases = ElementTree.parse(browser_dir / "junit.xml").findall(".//testcase")
    check(len(cases) == 1 and "post the original exact-cash B delivery" in cases[0].get("name", "")
          and not any(c.find(k) is not None for c in cases
          for k in ("failure", "error", "skipped")), "actual Chromium test")
    calls = browser["calls"]
    check([c["operation"] for c in calls] == ["receive", "post"], "browser command inventory")
    for call, status, row, journal in zip(calls, ("RECEIVED", "POSTED"), (receipt, posting), after["journal"]):
        check(call["httpStatus"] == 200 and call["response"]["status"] == status and
              UUID(call["response"]["sourceLineId"]) == line and
              UUID(call["response"]["id"]) == UUID(row["Id"]) and
              call["request"]["transportId"] == journal["TransportId"] and
              journal["Operation"].lower() == call["operation"] and
              journal["Outcome"] == "COMMITTED" and UUID(journal["SourceLineId"]) == line,
              "browser command, SQL journal and acknowledgement")
    check(index(f["businessBefore"]) == index(f["businessAfter"]) ==
          index(f["businessAfterReadiness"]), "D4 does not post application ledgers")
    check(after == f["financeAfterReadiness"], "finance readiness is read-only")
    peer_tables = {"d4accounting.Receipt", "d4accounting.Posting", "d4accounting.Journal",
                   "d4app.AccountingReport", "d4app.AccountingReportLine", "d4app.AccountingCase",
                   "d4app.AccountingCorrection"}
    for rows in (f["peerBefore"], f["peerAfter"]):
        check(len(rows) == len(peer_tables) and {r["table"] for r in rows} == peer_tables and
              all(r["tenant"] == "tenant-b" and type(r["rows"]) is int and r["rows"] >= 0 and
                  re.fullmatch("[a-fA-F0-9]{64}", r["sha256"]) for r in rows), "peer D4 inventory")
    check(f["peerBefore"] == f["peerAfter"] == f["peerAfterReadiness"], "peer D4 unchanged")
    readiness = f["readiness"]
    check(readiness["status"] == 200 and readiness["body"]["canClose"] is False and
          UUID(readiness["body"]["tripId"]) == UUID(journey["subject"]["trip"]) and
          any(w["sourceKind"] == "D4_RECONCILIATION" and UUID(w["sourceId"]) == line
              for w in readiness["body"]["work"]), "posting does not reconcile or close")


def verify_w3b_lineage(d, root):
    folder = root / "w3b-preparation"
    original = json.loads((folder / "w3b-review.json").read_text(encoding="utf-8-sig"))
    check(original["schema"] == "B01E3_W3B_PRODUCT_V1" and
          original["status"] == "COMPLETE" and original["removed"] is True, "W3B prerequisite")
    check(all(original[k] == d[k] for k in ("source", "sourceHeadSha", "workflowRunId",
          "workflowAttempt", "runId")), "W3B same-session provenance")
    w3b.verify_browser_files(original, folder)
    sales = [b for b in original["browsers"] if b["phase"] == "sell"]
    check(len(sales) == 2 and {b["tenant"] for b in sales} == TENANTS, "W3B sales inventory")
    for j in d["journeys"]:
        s = j["subject"]
        sale = next(b for b in sales if b["tenant"] == s["tenant"])
        check(UUID(sale["trip"]) == UUID(s["trip"]) and
              UUID(sale["sku"]) == UUID(s["sku"]) and
              UUID(sale["sourceId"]) == UUID(s["saleSource"]) and
              sale["outcome"]["outcomeCode"] == "B01E3_W3A_POSTED" and
              sale["outcome"]["status"] == "APPLIED", "W3B original sale lineage")


def instant(s):
    return datetime.fromisoformat(s.replace("Z", "+00:00")).astimezone(timezone.utc)


def verify_close_identity(raw, run, trip):
    identities = raw.get("identities")
    check(isinstance(identities, list) and len(identities) == 2, "exact close actor context inventory")
    for x, (role, actor, route, selected) in zip(identities, (
        ("RECONCILER", "app03-d4-reconciler", "/work/finance", None),
        ("OPS", "app05-tenant-ops", "/work/trip-close", trip),
    )):
        check(isinstance(x, dict) and x.get("role") == role and x.get("actorId") == actor
              and x.get("tenantId") == "tenant-a" and x.get("sessionId") == run
              and x.get("businessDate") == "2026-11-23" and x.get("sessionHttpStatus") == 200
              and x.get("permission") is True and x.get("route") == route
              and "selectedTrip" in x and x["selectedTrip"] == selected, "actual close role/session/route")
    ready = raw.get("ready")
    cl = raw.get("close")
    check(isinstance(ready, dict) and ready.get("canClose") is True and ready.get("state") == "READY"
          and ready.get("work") == [] and isinstance(ready.get("revision"), str) and bool(ready["revision"])
          and isinstance(cl, dict) and isinstance(cl.get("request"), dict)
          and cl["request"].get("expectedRevision") == ready["revision"]
          and isinstance(cl.get("response"), dict) and cl["response"].get("closedBy") == "app05-tenant-ops"
          and raw.get("stage") == "closure-recovered", "actual close readiness and signed outcome")


def verify_close(d, root):
    f, c, n = d["finance"], d["close"], d["nextDay"]
    check(c["subject"] == f["subject"], "closure same subject")
    check(instant(c["cutoff"]) == datetime(2026,11,23,3,tzinfo=timezone.utc), "same-day cutoff")
    check(index(c["beforeClock"]) == index(c["afterClock"]), "clock advance no business effects")
    check(c["financeBefore"] == f["after"], "receipt and posting survive restart")
    before, after = c["financeBefore"], c["financeAfter"]
    check(all(before[k] == after[k] for k in ("source","receipts","postings","journal")), "original finance immutable")
    check(len(c["reports"]) == len(after["reportLines"]) == 1, "nonempty reconciliation")
    report, line = c["reports"][0], after["reportLines"][0]
    for key, value in dict(Status="RECONCILED_OK", ExpectedCount=1, ReceivedCount=1, PostedCount=1,
                           OkCount=1, DiffCount=0, PendingCount=0).items():
        check(report[key] == value, "report " + key)
    check(instant(report["CreatedAt"]) == instant(report["AsOf"]) == instant(report["Cutoff"]) == instant(c["cutoff"])
          and instant(report["FromUtc"]) <= instant(line["OccurredAt"]) < instant(report["Cutoff"]),
          "reconciliation source and cutoff")
    check(UUID(line["ReportId"]) == UUID(report["Id"]) and UUID(line["SourceLineId"]) == UUID(f["sourceLineId"])
          and UUID(line["DeliveryId"]) == UUID(f["deliveryId"])
          and UUID(line["ReceiptId"]) == UUID(after["receipts"][0]["Id"])
          and UUID(line["PostingId"]) == UUID(after["postings"][0]["Id"]) and line["Status"] == "RECONCILED_OK", "report line lineage")
    for key, value in dict(Quantity=2,Gross=40000,Ar=0,Cost=24000).items():
        check(line["Expected"+key] == line["Actual"+key] == value and line["Diff"+key] == 0, "report literal "+key)
    browser_dir = root / "w3d-close" / "tenant-a"
    raw = json.loads((browser_dir / "browser.json").read_text(encoding="utf-8"))
    check(raw == c["browser"] and raw["status"] == "PASS" and raw["runId"] == d["runId"]
          and raw["tenant"] == "tenant-a" and UUID(raw["trip"]) == UUID(f["subject"]["trip"])
          and UUID(raw["sourceLine"]) == UUID(f["sourceLineId"]) and UUID(raw["delivery"]) == UUID(f["deliveryId"]),
          "close browser scope")
    verify_close_identity(raw, d["runId"], raw["trip"])
    cases = ElementTree.parse(browser_dir / "junit.xml").findall(".//testcase")
    check(len(cases) == 1 and "reconcile and close the original W3D trip" in cases[0].get("name","")
          and not any(cases[0].find(k) is not None for k in ("failure","error","skipped")), "close Chromium JUnit")
    rec, cl = raw["reconcile"], raw["close"]
    check(rec["httpStatus"] == cl["httpStatus"] == 200 and UUID(rec["request"]["requestId"]) == UUID(report["Id"])
          and UUID(rec["response"]["report"]["id"]) == UUID(report["Id"])
          and rec["response"]["report"]["status"] == "RECONCILED_OK"
          and len(rec["response"]["lines"]) == 1
          and UUID(rec["response"]["lines"][0]["sourceLineId"]) == UUID(line["SourceLineId"]), "reconcile browser source")
    check(len(c["closed"]["closure"]) == 1, "one durable closure")
    closure = c["closed"]["closure"][0]
    check(closure["Status"] == cl["response"]["status"] == "CLOSED" and closure["OpenWorkCount"] == 0
          and UUID(closure["TripId"]) == UUID(raw["trip"]) and UUID(closure["ClosureId"]) == UUID(cl["response"]["closureId"])
          and UUID(closure["CommandId"]) == UUID(cl["request"]["commandId"])
          and closure["ExpectedRevision"] == cl["request"]["expectedRevision"], "closure browser original")
    expect = dict(c["factsBefore"], closures=1, tripStatus="CLOSED")
    check(c["factsAfter"] == expect, "close preserves stock and cash")
    a,b = index(c["protectedBefore"]), index(c["protectedAfter"])
    check(all(a[k] == b[k] for k in a if k[0] != "tenant-a" or k[1] not in ("Trip","App05TripClosure","BusinessCommand")),
          "protected closure effects")
    check(c["peerFinanceBefore"] == c["peerFinanceAfter"], "peer finance unchanged")
    check(instant(n["before"]) == instant(c["cutoff"]) and
          instant(n["published"]) == instant(n["retry"]) == instant(n["sameDay"]) ==
          datetime(2026,11,24,2,tzinfo=timezone.utc), "true NextDay")
    check(n["original"] == n["afterNext"] == c["closed"], "original closure and ledger survive NextDay")
    check(n["originalClosure"]["status"] == 200 and
          UUID(n["originalClosure"]["body"]["closure"]["closureId"]) == UUID(closure["ClosureId"])
          and n["originalClosure"]["body"]["currentOpenWorkCount"] == 0, "server-discovered original closure")
    ps, stops, dbs = d["processes"], d["stops"], d["databases"]
    check(len(ps) == len(stops) == len(dbs) == 6 and
          [p["action"] for p in ps] == ["Start"]+["Resume"]*5 and
          [p["qualified"] for p in ps] == [False]+[True]*5, "six real host stages")
    check(all(x == dbs[0] for x in dbs) and len({p[k] for p in ps for k in ("apiPid","vitePid")}) == 12,
          "database stable and distinct host PIDs")
    check(all(p["apiPid"] == s["apiPid"] and p["vitePid"] == s["vitePid"] and s["apiExited"] and s["viteExited"]
              for p,s in zip(ps,stops)), "actual host stops")


def main(root=Path("TestResults/b01e3-w3d")):
    w3c.main(root)
    files = list(root.glob("*/w3d-slice-review.json"))
    check(len(files) == 1, "one owned run receipt")
    p = files[0]
    d = json.loads(p.read_text(encoding="utf-8"))
    check(d["runId"] == p.parent.name and re.fullmatch("[a-f0-9]{32}", d["runId"]), "nonce path")
    for k, env in (("source", "GITHUB_SHA"), ("sourceHeadSha", "APP03_SOURCE_HEAD_SHA"),
                   ("workflowRunId", "GITHUB_RUN_ID"), ("workflowAttempt", "GITHUB_RUN_ATTEMPT")):
        check(d[k] == os.environ[env], "exact provenance " + k)
    verify(d, json.loads((p.parent / "w3c-review.json").read_text(encoding="utf-8")))
    verify_w3b_lineage(d, p.parent)
    verify_finance(d, p.parent)
    verify_close(d, p.parent)
    print("W3D exact tenant-a B-only through D4 and closure/NextDay recovery, tenant-b mismatch fence; full integrated acceptance NOT_VERIFIED.")


if __name__ == "__main__":
    main()
