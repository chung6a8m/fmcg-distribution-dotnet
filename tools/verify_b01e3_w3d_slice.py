"""Independent raw gate for W3D handoff slice, NOT full W3D acceptance."""
import json
import os
import re
from pathlib import Path
from uuid import UUID

import verify_b01e3_w3c as w3c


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


def verify(d, parent):
    check(d["schema"] == "B01E3_W3D_HANDOFF_SLICE_V1" and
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
        for field in ("trip", "warehouse", "sku", "vehicle", "right"):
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
        check(committed == replayed, "replay unchanged")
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
                  and a["body"]["reasonCode"] == "CUSTODY_NOT_SETTLED" and a["body"]["sourceId"] is None,
                  "cash mismatch fence")
        ready = observations[t, "readiness"]["response"]
        check(ready["status"] == 200 and ready["body"]["tripId"] == trip
              and ready["body"]["canClose"] is False, "closure still blocked")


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
    print("W3D handoff slice only: exact return/release, unresolved mismatch, replay and peer SQL checked; full integrated acceptance NOT_VERIFIED.")


if __name__ == "__main__":
    main()
