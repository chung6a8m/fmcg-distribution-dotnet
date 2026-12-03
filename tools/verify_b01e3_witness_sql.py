"""Independent operational witness + existing E1/E2 business oracle gate (isolated only)."""
import argparse
from collections import Counter
from decimal import Decimal
import hashlib
import json
import os
from pathlib import Path
from uuid import UUID

from verify_b01e1_sql import one, require, verify as verify_e1
from verify_b01e2_sql import eqid, verify as verify_e2


def command_hash(kind, body):
    # The frozen inputs are ASCII, whole VND, explicit null outlet and a
    # stable typed-record member order, independent of the stored hash.
    return hashlib.sha256((kind + "\n" + json.dumps(body, separators=(",", ":"), ensure_ascii=True)).encode("utf-8")).hexdigest().upper()


def verify(r, source, checkout, run, attempt):
    require(r["schema"] == "DEV_B01E3_WITNESS_JOURNEY_SQL_V1" and r["operationalWitnesses"] is True, "E3 witness scope")
    if r["mixed"]:
        verify_e2({**r, "schema": "DEV_B01E2_MIXED_NEXTDAY_SQL_V1"}, source, checkout, run, attempt)
    else:
        verify_e1({**r, "schema": "DEV_B01E1_DAILY_CLOSE_SQL_V1"}, source, checkout, run, attempt)
    o = {x["stage"]: x["result"] for x in r["observations"]}
    i = o["witness-identity"]
    w = r["witness"]
    bind, propose, approval = i["binding"], i["propose"], i["approval"]
    ref = "B01E3-CASH-" + UUID(propose["commandId"]).hex
    require(i["cashRef"] == ref and eqid(bind["tripId"], r["trip"]) and
            eqid(bind["selectionId"], i["selection"]) and bind["outletId"] is None,
            "witness identity")
    require(all(eqid(x["tripId"], r["trip"]) and eqid(x["customerId"], bind["customerId"]) and
                eqid(x["selectionId"], i["selection"]) and eqid(x["shipToSnapshotId"], i["shipTo"]) and
                x["outletId"] is None and x["currency"] == "VND" and
                x["amount"] == 40000 and x["counted"] is True for x in (propose, approval)) and
            eqid(approval["proposalCommandId"], propose["commandId"]), "cash request lineage")
    b = one(w["binding"], "D2 binding")
    require(b["TenantId"] == r["tenant"] and eqid(b["CustomerId"], bind["customerId"]) and
            eqid(b["ShipToSnapshotId"], i["shipTo"]) and eqid(b["SelectionId"], i["selection"]) and
            eqid(b["SelectionCommandId"], i["select"]["commandId"]) and b["ActorId"] == "b01b-sales" and
            b["ValidatorVersion"] == 1 and b["OutletId"] is None and b["RegisteredId"] is None and
            b["RegisteredRevision"] is None and b["DisplayName"] == "Receiver" and b["Address"] == "01 B01E3, DEV, HN, VN",
            "D2 snapshot lineage")
    require(json.loads(b["Payload"]) == i["select"]["address"] and
            hashlib.sha256(b["Payload"].encode("utf-8")).hexdigest().upper() == b["PayloadHash"].upper(), "selection payload hash")
    commands = {x["Kind"]: x for x in w["commands"]}
    require(len(w["commands"]) == len(commands) == 4, "command inventory")
    for kind, body, result, actor in (
        ("SHIP_TO_SELECT", i["select"], i["selection"], "b01b-sales"),
        ("B01E3_ADDRESS_BIND", bind, i["shipTo"], "b01b-sales"),
        ("B01E3_CASH_PROPOSE", propose, propose["commandId"], "b01b-sales"),
        ("B01E3_CASH_VERIFY", approval, propose["commandId"], "b01e1-accountant"),
    ):
        # Decimal parser is used for business values; these amounts are exactly
        # integral and serialized as whole VND by the typed command.
        body = {k: int(v) if isinstance(v, Decimal) else v for k, v in body.items()}
        c = commands[kind]
        require(c["TenantId"] == r["tenant"] and c["ActorId"] == actor and c["HttpStatus"] == 200 and
                c["Code"] == "APPLIED" and c["HashVersion"] == 1 and eqid(c["CommandId"], body["commandId"]) and
                eqid(c["ResultId"], result) and c["RequestHash"].upper() == command_hash(kind, body), "command hash/actor " + kind)
    pending, confirmed = one(w["pending"], "pending"), one(w["verified"], "verified")
    require(w["verified"] == w["final"], "verified witness changed")
    for x in (pending, confirmed):
        require(x["TenantId"] == r["tenant"] and x["EvidenceRef"] == ref and eqid(x["TripId"], r["trip"]) and
                eqid(x["CustomerId"], bind["customerId"]) and eqid(x["ShipToSnapshotId"], i["shipTo"]) and
                x["PaymentMethod"] == "CASH" and x["VerifiedAmount"] == 40000, "witness scope")
    require(pending["VerificationStatus"] == "PENDING" and pending["VerifiedBy"] is None and pending["VerifiedAtUtc"] is None and
            confirmed["VerificationStatus"] == "VERIFIED" and confirmed["VerifiedBy"] == "b01e1-accountant" and
            confirmed["VerifiedAtUtc"][:10] == "2026-11-23", "independent verification")
    receipt = one(w["receipt"], "sale cash receipt")
    require(receipt["TenantId"] == r["tenant"] and eqid(receipt["SaleDeliveryId"], r["delivery"]) and
            eqid(receipt["Id"], one(r["raw"]["cashReceipt"], "business receipt")["Id"]) and
            eqid(receipt["TripId"], r["trip"]) and eqid(receipt["CustomerId"], bind["customerId"]) and
            eqid(receipt["ShipToSnapshotId"], i["shipTo"]) and eqid(receipt["D2SelectionId"], i["selection"]) and
            receipt["VerificationEvidenceRef"] == ref and receipt["VerificationStatus"] == "VERIFIED" and
            receipt["ReceivedAmount"] == receipt["AppliedAmount"] == 40000, "witness consumed by exact delivery")
    effects = one(w["before-effects"], "before effects")
    require(w["before-effects"] == w["after-effects"] and effects["Sales"] == effects["Receipts"] == effects["Issues"] == 0 and
            (effects["StockQ"], effects["StockV"]) == (10, 120000), "witness created premature effects")
    require(one(w["peer"], "peer") == {"Commands": 0, "Bindings": 0, "Cash": 0}, "peer witness effects")
    for stage, code in (("witness-bind-conflict", "COMMAND_PAYLOAD_CONFLICT"), ("witness-bind-duplicate", "B01E3_SELECTION_BOUND"),
                        ("witness-propose-conflict", "COMMAND_PAYLOAD_CONFLICT"), ("witness-self-verify", "B01E3_CASH_INDEPENDENCE_REQUIRED"),
                        ("witness-wrong-amount", "B01E3_CASH_SCOPE_INVALID"), ("witness-verify-duplicate", "B01E3_CASH_ALREADY_VERIFIED")):
        require(o[stage]["code"] == code, stage)
    for stage, status in (("witness-peer-bind", 403), ("witness-warehouse-bind", 403), ("witness-cashier-verify", 403),
                          ("witness-field-verify", 403), ("witness-revoked-lookup", 403), ("witness-revoked-replay", 403)):
        require(o[stage]["httpStatus"] == status, stage)
    require(o["witness-pending-sale"]["reasonCode"] == "CASH_EVIDENCE_NOT_VERIFIED" and
            o["witness-used-sale"]["reasonCode"] == "CASH_EVIDENCE_ALREADY_USED", "payment guard")
    for suffix, identity in (("bind", i["shipTo"]), ("cash", propose["commandId"]), ("verify", propose["commandId"])):
        for stage in ("witness-original-" + suffix, "witness-restart-" + suffix, "witness-" + ("propose" if suffix == "cash" else suffix) + "-replay"):
            require(o[stage]["replayed"] is True and o[stage]["code"] == "APPLIED" and eqid(o[stage]["id"], identity), stage)
    if not r["mixed"]:
        restart = o["witness-restart-identity"]
        require(restart["firstPid"] > 0 and restart["nextPid"] > 0 and restart["firstPid"] != restart["nextPid"] and
                restart["identityBefore"] == restart["identityAfter"] and o["witness-stale-token"]["httpStatus"] == 401,
                "B-only witness restart")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", required=True)
    args = parser.parse_args()
    root = Path("tests/FmcgDms.Api.Tests/bin/Release")
    paths = sorted(root.glob("**/TestResults/LAB-E02/b01e3-witness-*.json"))
    require(len(paths) == 4, "four E3 witness receipts required")
    receipts = [json.loads(p.read_text(encoding="utf-8-sig"), parse_float=Decimal) for p in paths]
    require(Counter((r["tenant"], r["mixed"]) for r in receipts) ==
            Counter((t, m) for t in ("tenant-a", "tenant-b") for m in (False, True)), "tenant/arm inventory")
    predecessor = list(root.glob("**/TestResults/LAB-E02/b01e1-*.json")) + list(root.glob("**/TestResults/LAB-E02/b01e2-*.json"))
    require(len(predecessor) == 6, "predecessor inventory")
    nonces = [r["fixtureNonce"] for r in receipts] + [json.loads(p.read_text(encoding="utf-8-sig"))["fixtureNonce"] for p in predecessor]
    require(len(set(nonces)) == 10, "distinct E1/E2/E3 nonces")
    for r in receipts:
        verify(r, args.source, os.environ["GITHUB_SHA"], os.environ["GITHUB_RUN_ID"], os.environ["GITHUB_RUN_ATTEMPT"])
    print("B01E.3: 4/4 signed isolated operational witness journeys reconciled; Owner lot-write not admitted.")


if __name__ == "__main__":
    main()
