"""Independent exact-source gate for the B01E.1 signed HTTP daily-close slice."""
import argparse
from collections import Counter
from decimal import Decimal
import json
import os
from datetime import datetime
from pathlib import Path
from uuid import UUID


def require(ok, message):
    if not ok:
        raise SystemExit("B01E.1: " + message)


def one(rows, label):
    require(len(rows) == 1, label + ": expected exactly one")
    return rows[0]


def verify(r, source, checkout, run, attempt):
    require(r["schema"] == "DEV_B01E1_DAILY_CLOSE_SQL_V1" and
            r["scope"] == "SIGNED_KESTREL_SQL_ISOLATED" and r["completed"] is True,
            "incomplete or wrong scope")
    require((r["sourceHeadSha"], r["workflowSha"], r["runId"], r["attempt"]) ==
            (source, checkout, run, attempt), "source/run mismatch")
    require(isinstance(r["peerBefore"], str) and len(r["peerBefore"]) == 64 and
            all(c in "0123456789ABCDEF" for c in r["peerBefore"]) and
            r["peerBefore"] == r["peerAfter"], "peer digest changed/invalid")
    require(UUID(r["fixtureNonce"]).hex == r["fixtureNonce"], "invalid scratch nonce")
    require(type(r["mixed"]) is bool, "invalid arm")
    mixed = r["mixed"]
    raw = r["raw"]
    status = "CLOSED_WITH_OPEN_CASES" if mixed else "CLOSED"
    require(len(raw["balances"]) == 2, "balance inventory")
    m = one([x for x in raw["balances"] if x["StockLocationId"].lower() == r["warehouse"].lower()], "MAIN")
    v = one([x for x in raw["balances"] if x["StockLocationId"].lower() == r["vehicle"].lower()], "vehicle")
    require((m["OnHandBaseQuantity"], m["OnHandCostAmount"],
             v["OnHandBaseQuantity"], v["OnHandCostAmount"]) == (8, 96000, 0, 0), "physical balance")
    pool = one(raw["pool"], "pool")
    require((pool["OnHandBaseQuantity"], pool["AllocatedBaseQuantity"]) == (8, 3 if mixed else 0), "pool")
    right = one(raw["right"], "B right")
    rel = one(raw["release"], "release")
    require(right["Id"].lower() == rel["StockRightId"].lower() == r["right"].lower() and
            (right["GrantedBaseQuantity"], right["ConsumedBaseQuantity"], right["ReleasedBaseQuantity"],
             rel["ReleasedBaseQuantity"], rel["NeverLoadedBaseQuantity"]) == (5, 2, 3, 3, 1), "B conservation")
    if mixed:
        a = one(raw["aRights"], "A right")
        require((a["GrantedBaseQuantity"], a["ConsumedBaseQuantity"], a["ReleasedBaseQuantity"]) == (3, 0, 0), "A held")
    else:
        require(not raw["aRights"], "B-only A scope")
    ret = one(raw["return"], "return")
    lot = one(raw["lotReturn"], "lot return")
    require(ret["TripUnloadId"].lower() == rel["TripUnloadId"].lower() and
            ret["TripManifestLineId"].lower() == r["manifest"].lower() and
            (ret["BaseQuantity"], ret["CostAmount"], lot["Quantity"], lot["Code"]) ==
            (2, 24000, 2, "LATE" if mixed else "EARLY"), "return lineage")
    delivery = one(raw["delivery"], "delivery")
    ar = one(raw["ar"], "AR")
    line = one(raw["finance"], "accounting report line")
    require(delivery["Id"].lower() == ar["SaleDeliveryId"].lower() == line["DeliveryId"].lower() == r["delivery"].lower() and
            delivery["BusinessSourceId"].lower() == r["source"].lower() and
            line["SourceLineId"].lower() == delivery["BusinessSourceLineId"].lower() and
            line["ReportId"].lower() == r["reportId"].lower(), "delivery/source/report binding")
    require(ar["OutstandingAmount"] == 0 and line["Status"] == "RECONCILED_OK", "AR/accounting")
    for name, expected in (("Quantity", 2), ("Gross", 40000), ("Ar", 0), ("Cost", 24000)):
        require(line["Expected" + name] == line["Actual" + name] == expected, "accounting " + name)
    require(one(raw["trip"], "trip")["Status"] == status, "SQL trip status")
    closure = one(raw["closure"], "closure")
    require(closure["TenantId"] == r["tenant"] and closure["TripId"].lower() == r["trip"].lower() and
            closure["ActorId"] == "b01e1-ops" and closure["Status"] == status and
            closure["OpenWorkCount"] == (1 if mixed else 0) and
            closure["HandoffId"].lower() == ret["TripUnloadId"].lower(), "SQL closure binding")
    receipt = one(raw["cashReceipt"], "cash receipt")
    offer = one(raw["cashOffer"], "cash offer")
    acceptance = one(raw["cashAcceptance"], "cash acceptance")
    require(all(x["TenantId"] == r["tenant"] and x["TripId"].lower() == r["trip"].lower()
                for x in (receipt, offer, acceptance)) and
            acceptance["OfferId"].lower() == offer["Id"].lower() and
            receipt["ReceivedAmount"] == offer["OfferedAmount"] == acceptance["AcceptedAmount"] == 40000,
            "cash chain")
    ledger = raw["cashLedger"]
    require(len({x["Id"].lower() for x in ledger}) == 3 and len(ledger) == 3 and
            Counter((x["LedgerKind"], x["AmountDelta"]) for x in ledger) ==
            Counter({("CUSTODY", 40000): 1, ("CUSTODY", -40000): 1, ("FUND", 40000): 1}),
            "cash ledger cardinality/amounts")
    require(all(x["BusinessSourceId"].lower() == acceptance["Id"].lower() and
                x["BusinessSourceLineId"].lower() == acceptance["SourceLineId"].lower()
                for x in ledger if x["AmountDelta"] == -40000 or x["LedgerKind"] == "FUND"),
            "acceptance ledger lineage")
    observations = r["observations"]
    require(len({x["stage"] for x in observations}) == len(observations), "duplicate stage")
    obs = {x["stage"]: x["result"] for x in observations}
    for original, replay in (("sale", "sale-replay"), ("return", "return-replay")):
        require(obs[original]["status"] == obs[replay]["status"] == "APPLIED" and
                obs[original]["sourceId"] == obs[replay]["sourceId"] and obs[replay]["replayed"] is True,
                replay)
    require(obs["unsettled-unload"]["reasonCode"] == "CUSTODY_NOT_SETTLED", "custody guard")
    require(obs["before-accounting"]["canClose"] is False and
            any(w["sourceKind"] == "D4_RECONCILIATION" for w in obs["before-accounting"]["work"]), "D4 pending guard")
    ready = obs["assigned"] if mixed else obs["ready"]
    require(ready["state"] == ("READY_WITH_WORK" if mixed else "READY") and ready["canClose"] is True,
            "readiness")
    require(obs["closed"]["status"] == status and obs["closed"]["canClose"] is False, "close result")
    close = obs["close"]
    require(close == obs["close-replay"] == obs["closure"]["closure"] and
            obs["closure"]["currentOpenWorkCount"] == (1 if mixed else 0), "close replay/lookup")
    for sql_name, http_name in (("ClosureId", "closureId"), ("CommandId", "commandId"),
                                ("TripId", "tripId"), ("HandoffId", "handoffId")):
        require(closure[sql_name].lower() == close[http_name].lower(), "closure " + sql_name)
    require(close["status"] == status and close["openWorkCount"] == closure["OpenWorkCount"] and
            close["snapshot"] == closure["Snapshot"] and
            closure["ExpectedRevision"].upper() == ready["revision"].upper(), "closure snapshot/revision")
    require(offer["Id"].lower() == obs["offer"]["sourceId"].lower() and
            acceptance["Id"].lower() == obs["accept"]["sourceId"].lower() and
            obs["offer"]["status"] == obs["accept"]["status"] == "APPLIED", "cash HTTP/source binding")
    require(obs["reconcile"]["report"]["status"] == "RECONCILED_OK", "reconcile HTTP")
    if mixed:
        pending = one(obs["ready"]["work"], "A pending work")
        assigned = one(ready["work"], "assigned work")
        assignment = one(raw["assignments"], "SQL assignment")
        require(obs["ready"]["state"] == "NEEDS_ASSIGNMENT" and pending["sourceKind"] == "A_REMAINDER" and
                pending["sourceId"].lower() == assigned["sourceId"].lower() ==
                assignment["SourceId"].lower() == r["aLine"].lower() and
                assignment["TenantId"] == r["tenant"] and assignment["TripId"].lower() == r["trip"].lower() and
                assignment["SourceKind"] == "A_REMAINDER" and assignment["ActorId"] == "b01e1-ops" and
                assignment["Assignee"] == assigned["followUp"]["assignee"] == "b01e1-assignee" and
                assignment["FollowUpId"].lower() == obs["assign-a"]["followUpId"].lower() ==
                assigned["followUp"]["followUpId"].lower() and
                datetime.fromisoformat(assignment["DueAt"]) > datetime.fromisoformat(assignment["AssignedAt"]),
                "A handoff assignment lineage/deadline")
    else:
        require(not obs["ready"]["work"] and not raw["assignments"], "unexpected B-only work")
    overview = obs["owner-report"]
    require(overview["tenantId"] == r["tenant"], "owner tenant")
    for metric, unit, field, identity, expected in (
            ("ar-b", "VND", "relatedId", r["delivery"], 0),
            ("cogs", "VND", "relatedId", r["delivery"], 24000),
            ("b-quota", "EA", "id", r["right"], 0),
            ("trip-qty", "EA", "id", r["trip"], 0),
            ("trip-value", "VND", "id", r["trip"], 0),
            ("custody", "VND", "relatedId", r["trip"], 0),
            ("fund", "VND", "relatedId", r["trip"], 40000)):
        bucket = one([x for x in overview["metrics"] if x["metric"] == metric and x["unit"] == unit], metric)
        rows = [x for x in bucket["sources"] if (x.get(field) or "").lower() == identity.lower()]
        require(rows and all(x["value"] is not None for x in rows) and
                sum(Decimal(x["value"]) for x in rows) == expected, "owner " + metric)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", required=True)
    args = parser.parse_args()
    paths = sorted(Path("tests/FmcgDms.Api.Tests/bin/Release").glob("**/TestResults/LAB-E02/b01e1-*.json"))
    require(len(paths) == 4, "expected four raw receipts")
    receipts = [json.loads(p.read_text(encoding="utf-8-sig"), parse_float=Decimal) for p in paths]
    require(Counter((r["tenant"], r["mixed"]) for r in receipts) ==
            Counter((t, m) for t in ("tenant-a", "tenant-b") for m in (False, True)), "tenant/arm inventory")
    require(len({r["fixtureNonce"] for r in receipts}) == 4, "duplicate scratch nonce")
    for r in receipts:
        verify(r, args.source, os.environ["GITHUB_SHA"], os.environ["GITHUB_RUN_ID"], os.environ["GITHUB_RUN_ATTEMPT"])
    print("B01E.1: 4/4 exact-source signed HTTP daily close raw receipts reconciled.")


if __name__ == "__main__":
    main()
