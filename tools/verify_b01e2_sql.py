"""Independent exact-source B01E.2 gate. Reuse E1 origin checks, independently check mixed/next-day lineage."""
import argparse
from collections import Counter
from decimal import Decimal
import json
import os
from pathlib import Path

from verify_b01e1_sql import one, require, verify as verify_origin


def eqid(a, b):
    return isinstance(a, str) and isinstance(b, str) and a.lower() == b.lower()


def verify(r, source, checkout, run, attempt):
    require(r["schema"] == "DEV_B01E2_MIXED_NEXTDAY_SQL_V1" and r["mixed"] is True, "E2 scope")
    verify_origin({**r, "schema": "DEV_B01E1_DAILY_CLOSE_SQL_V1"}, source, checkout, run, attempt)
    j = r["journey"]
    o = {x["stage"]: x["result"] for x in r["observations"]}
    ids = o["day2-identity"]
    for stage, expected in {
        "day1-loaded": (3, 36000, 7, 84000, 3, 1),
        "day1-b-sold": (3, 36000, 5, 60000, 3, 1),
        "day1-closed": (8, 96000, 0, 0, 8, 3),
        "day2-opened-zero": (8, 96000, 0, 0, 8, 3),
        "day2-loaded": (5, 60000, 3, 36000, 5, 0),
        "day2-delivered": (5, 60000, 0, 0, 5, 0),
    }.items():
        row = one(j[stage], stage)
        require(tuple(row[k] for k in ("MainQ", "MainV", "VehicleQ", "VehicleV", "PoolQ", "Held")) == expected, stage)
    loads = j["origin-loads"]
    require(Counter((x["RightKind"], x["Code"], x["Quantity"]) for x in loads) ==
            Counter({("A", "EARLY", 3): 1, ("B", "EARLY", 1): 1, ("B", "LATE", 3): 1}), "mixed load lots")
    require(all(eqid(x["TripId"], r["trip"]) and eqid(x["VehicleLocationId"], r["vehicle"]) for x in loads), "one vehicle")
    al = one([x for x in loads if x["RightKind"] == "A"], "A load")
    require(eqid(al["StockRightId"], ids["aRight"]) and eqid(al["Id"], ids["aManifest"]) and
            eqid(al["LoadBusinessSourceId"], o["day1-load-a"]["sourceId"]), "A manifest identity")
    require(all(eqid(x["StockRightId"], r["right"]) and eqid(x["Id"], r["manifest"]) and
                eqid(x["LoadBusinessSourceId"], o["day1-load-b"]["sourceId"]) for x in loads if x["RightKind"] == "B"), "B manifest identity")
    opening = one(j["origin-opening"], "opening")
    require(opening["SnapshotCode"].startswith("APP03-A-VEHICLE-") and
            (opening["BaseQuantity"], opening["CostAmount"]) == (0, 0) and
            eqid(opening["StockLocationId"], r["vehicle"]) and eqid(opening["SkuId"], r["sku"]), "one explicit A opening")
    ret = one(j["origin-a-return"], "A return")
    require((ret["BaseQuantity"], ret["CostAmount"], ret["Quantity"], ret["Code"]) == (3, 36000, 3, "EARLY") and
            eqid(ret["StockRightId"], ids["aRight"]) and eqid(ret["TripManifestLineId"], ids["aManifest"]) and
            eqid(ret["LotId"], al["LotId"]) and eqid(ret["TripUnloadId"], r["raw"]["closure"][0]["HandoffId"]), "returned A lineage")
    restart = o["day2-restart"]
    def digest(value):
        return isinstance(value, str) and len(value) == 64 and all(c in "0123456789ABCDEF" for c in value)
    require(restart["firstPid"] > 0 and restart["nextPid"] > 0 and restart["firstPid"] != restart["nextPid"] and
            restart["firstExited"] is True and restart["dbIdentityStable"] is True and restart["peerIdentityStable"] is True and
            digest(restart["beforeRestart"]) and restart["beforeRestart"] == restart["afterRestart"] and
            restart["businessDate"] == "2026-11-24", "restart")
    main_db, peer_db = restart["dbBefore"], restart["peerIdentity"]
    require(main_db == restart["dbAfter"] and peer_db == restart["peerAfterRestart"] and
            main_db["databaseId"] != peer_db["databaseId"], "database identity across restart")
    for db, tenant, slot in ((main_db, r["tenant"], "A" if r["tenant"] == "tenant-a" else "B"),
                             (peer_db, "tenant-b" if r["tenant"] == "tenant-a" else "tenant-a",
                              "B" if r["tenant"] == "tenant-a" else "A")):
        require(db["nonce"] == db["owner"] == r["fixtureNonce"] and db["tenant"] == tenant and
                db["name"] == f"Fmcg_App00_{r['fixtureNonce']}_{slot}" and db["versions"], "owned database identity")
    require(eqid(o["day2-historical-b-lookup"]["sourceId"], r["source"]), "historical B lookup")
    for stage, expected in {
        "day2-b-conflict": 409, "day2-peer-successors": 403, "day2-transfer-conflict": 409,
        "day2-a-conflict": 409, "day2-wrong-trip-lookup": 404, "day2-revoked-b-lookup": 403,
        "day2-revoked-b-replay": 403, "day2-revoked-a-lookup": 403, "day2-revoked-a-replay": 403,
    }.items():
        require(o[stage]["httpStatus"] == expected, stage)
    for stage in ("day2-b-conflict-stable", "day2-peer-denial-stable",
                  "day2-transfer-conflict-stable", "day2-denials-stable"):
        witness = o[stage]
        require(digest(witness["before"]) and witness["before"] == witness["after"], stage)
    peer_denial = o["day2-peer-denial-stable"]
    require(digest(peer_denial["peerBefore"]) and peer_denial["peerBefore"] == peer_denial["peerAfter"], "peer denial effects")
    require(o["day2-bind"] == o["day2-bind-replay"] and o["day2-transfer"] == o["day2-transfer-replay"], "successor exact replay")
    b = one(j["binding"], "binding")
    require(b["Quantity"] == 3 and all(eqid(b[k], v) for k, v in {
        "BindingId": ids["binding"], "OriginTripId": r["trip"], "DestinationTripId": ids["nextTrip"],
        "OrderLineId": r["aLine"], "ConfirmSourceId": ids["aConfirm"], "FollowUpId": ids["follow"], "SkuId": r["sku"],
    }.items()), "binding lineage")
    pending = one(j["transfer-pending"], "pending transfer")
    require(not j["pending-execution"] and (pending["NeverLoaded"], pending["Returned"],
            pending["LotNeverLoaded"], pending["LotReturned"], pending["Code"]) == (0, 3, 0, 3, "EARLY") and
            eqid(pending["LotId"], al["LotId"]) and eqid(pending["OriginalRightId"], ids["aRight"]) and
            eqid(pending["SuccessorRightId"], ids["nextRight"]) and eqid(pending["BindingId"], ids["binding"]), "returned HELD transfer")
    # F231-03: an opening is only zero physical stock, never execution.
    before = one(o["day2-opening-rights-before"], "transferred-only view")
    after = one(o["day2-opening-rights-after"], "still pending after opening")
    for view in (before, after):
        require(eqid(view["id"], ids["nextRight"]) and eqid(view["orderId"], ids["aOrder"]) and
                eqid(view["warehouseId"], r["warehouse"]) and eqid(view["skuId"], r["sku"]) and
                Decimal(view["warehouseHeld"]) == 3 and Decimal(view["loaded"]) == 0, "pending view identity")
    require(before["vehicleOpeningRequired"] is True and not after.get("vehicleOpeningRequired", False), "opening projection")
    effects = one(j["opening-before-effects"], "pre-open effects")
    require((effects["OriginGranted"], effects["OriginConsumed"], effects["OriginReleased"],
             effects["OriginStatus"], effects["PoolQ"], effects["Held"], effects["Transfers"]) ==
            (3, 0, 0, "HELD", 8, 3, 1), "pre-open HELD")
    require(all(effects[k] == 0 for k in ("SuccessorRights", "Executions", "SuccessorReserves", "Manifests", "VehicleLotOpenings")),
            "no preexisting successor execution")
    require(all(j[k] == j["opening-before-effects"] for k in
                ("opening-denied-effects", "opening-applied-effects", "opening-replayed-effects")), "opening has no business effects")
    require(not j["opening-before-rows"] and not j["opening-before-balance"], "opening originally absent")
    opening = one(j["opening-applied-rows"], "zero opening")
    balance = one(j["opening-applied-balance"], "zero balance")
    command = one(j["opening-command"], "durable opening command")
    require(eqid(opening["StockLocationId"], ids["nextVehicle"]) and eqid(opening["SkuId"], r["sku"]) and
            (opening["BaseQuantity"], opening["CostAmount"]) == (0, 0) and
            eqid(balance["StockLocationId"], ids["nextVehicle"]) and eqid(balance["SkuId"], r["sku"]) and
            (balance["OnHandBaseQuantity"], balance["OnHandCostAmount"]) == (0, 0), "zero opening identity and amounts")
    require(command["CommandId"].lower() == ids["openingCommandId"].replace("-", "").lower() and
            command["Status"] == "APPLIED" and command["OutcomeCode"] == "A_VEHICLE_OPENED" and
            command["RoleCode"] == "warehouse" and eqid(command["LoadTripId"], ids["nextTrip"]) and
            opening["SnapshotCode"] == "APP03-A-VEHICLE-" + command["Id"].replace("-", "").lower(), "opening command lineage")
    require(j["opening-applied-rows"] == j["opening-replayed-rows"] == j["successor-opening"] and
            j["opening-applied-balance"] == j["opening-replayed-balance"], "no duplicate or reset")
    for stage in ("day2-open-a", "day2-opening-replay", "day2-opening-lookup"):
        result = o[stage]
        require(result["status"] == "APPLIED" and result["outcomeCode"] == "A_VEHICLE_OPENED" and
                result.get("sourceId") is None and result["replayed"] == (stage != "day2-open-a"), stage)
    for stage, status in (("day2-opening-role-denial", 403), ("day2-opening-peer-denial", 403),
                          ("day2-opening-conflict", 409)):
        require(o[stage]["httpStatus"] == status and "responseBody" in o[stage], stage)
    for stage, reason in (("day2-opening-wrong-right", "C3_RESERVATION_NOT_ELIGIBLE"),
                          ("day2-opening-unconfirmed", "A_VEHICLE_CONFIRMATION_REQUIRED"),
                          ("day2-opening-duplicate", "A_VEHICLE_OPENING_NOT_ELIGIBLE")):
        require(o[stage + "-http"]["httpStatus"] == 422 and o[stage]["status"] == "REJECTED" and
                o[stage]["reasonCode"] == reason and json.loads(o[stage + "-http"]["responseBody"]) == o[stage], stage)
    e = one(j["execution"], "materialization")
    require(all(eqid(e[k], v) for k, v in {"RightId": ids["nextRight"], "BindingId": ids["binding"],
        "OriginalRightId": ids["aRight"], "OriginTripId": r["trip"], "DestinationTripId": ids["nextTrip"],
        "OrderLineId": r["aLine"], "WarehouseId": r["warehouse"], "SkuId": r["sku"]}.items()), "execution lineage")
    rights = j["rights"]
    require(len(rights) == 3, "right cardinality")
    for identity, trip, kind, expected in (
        (ids["aRight"], r["trip"], "A", (3, 0, 3)),
        (r["right"], r["trip"], "B", (5, 2, 3)),
        (ids["nextRight"], ids["nextTrip"], "A", (3, 3, 0)),
    ):
        row = one([x for x in rights if eqid(x["Id"], identity)], "right")
        require(eqid(row["TripId"], trip) and row["RightKind"] == kind and
                tuple(row[k] for k in ("GrantedBaseQuantity", "ConsumedBaseQuantity", "ReleasedBaseQuantity")) == expected, "right conservation")
    load = one(j["successor-load"], "successor load")
    issue = one(j["successor-issue"], "successor issue")
    require(load["Quantity"] == issue["Quantity"] == 3 and load["Code"] == issue["Code"] == "EARLY" and
            eqid(load["LotId"], issue["LotId"]) and eqid(load["LotId"], al["LotId"]) and
            eqid(load["Id"], ids["nextManifest"]) and eqid(load["StockRightId"], ids["nextRight"]) and
            eqid(load["LoadBusinessSourceId"], ids["loadSource"]) and eqid(issue["DeliveryId"], ids["nextDelivery"]), "successor lot lineage")
    d = one(j["successor-delivery"], "successor delivery")
    require(d["RightKind"] == "A" and d["BaseQuantity"] == 3 and d["PayableAmount"] == 54000 and
            all(eqid(d[k], v) for k, v in {"Id": ids["nextDelivery"], "TripId": ids["nextTrip"],
                "App05OriginTripId": r["trip"], "App05BindingId": ids["binding"], "App05HeldExecutorId": ids["nextRight"],
                "StockRightId": ids["nextRight"], "AOrderId": ids["aOrder"], "AOrderLineId": r["aLine"],
                "TripManifestLineId": ids["nextManifest"], "BusinessSourceId": ids["nextSource"]}.items()), "A delivery lineage")
    ar = one(j["successor-ar"], "A receivable")
    require(eqid(ar["SaleDeliveryId"], ids["nextDelivery"]) and
            eqid(ar["BusinessSourceLineId"], d["BusinessSourceLineId"]) and
            ar["TenantId"] == r["tenant"] and ar["RightKind"] == "A" and
            (ar["OriginalAmount"], ar["AppliedAmount"], ar["OutstandingAmount"]) == (54000, 0, 54000) and
            d["BusinessDate"][:10] == "2026-11-24" and ar["DueBusinessDate"][:10] == "2026-12-01" and
            d["CostAmount"] == 36000, "A receivable, frozen terms and cost")
    f = one(j["successor-finance"], "A D4 line")
    require(f["Status"] == "RECONCILED_OK" and eqid(f["DeliveryId"], ids["nextDelivery"]) and
            eqid(f["ReportId"], ids["nextReport"]) and eqid(f["SourceLineId"], d["BusinessSourceLineId"]), "A accounting lineage")
    for k, expected in (("Quantity", 3), ("Gross", 54000), ("Ar", 54000), ("Cost", 36000)):
        require(f["Expected" + k] == f["Actual" + k] == expected, "A accounting " + k)
    for stage in ("day2-deliver-a", "day2-a-lookup", "day2-a-replay", "day2-restored-lookup"):
        require(o[stage]["status"] == "APPLIED" and eqid(o[stage]["sourceId"], ids["nextSource"]), stage)
    require(o["day2-a-replay"]["replayed"] is True and o["day2-load-replay"]["replayed"] is True and
            eqid(o["day2-load-replay"]["sourceId"], ids["loadSource"]), "original-command recovery")
    require(j["confirmed-before"] == j["confirmed-after"] and len(j["confirmed-before"]) == 1 and
            j["closure-before"] == j["closure-after"] == r["raw"]["closure"], "immutable confirmation and closure")
    confirmed = one(j["confirmed-before"], "original confirmation")
    require(confirmed["TenantId"] == r["tenant"] and
            (confirmed["ConfirmedBaseQuantity"], confirmed["UnitPriceSnapshot"], confirmed["TermsDaysSnapshot"]) == (3, 18000, 7) and
            all(eqid(confirmed[k], v) for k, v in {"AOrderId": ids["aOrder"], "AOrderLineId": r["aLine"],
                "TripId": r["trip"], "ConfirmBusinessSourceId": ids["aConfirm"], "SkuId": r["sku"]}.items()), "frozen A confirmation")
    require(o["day2-origin-closure"]["closure"] == o["close"] and o["day2-origin-closure"]["currentOpenWorkCount"] == 0, "original closure remains immutable")
    work = one([x for x in o["day2-work"]["work"] if eqid(x["tripId"], r["trip"]) and eqid(x["sourceId"], r["aLine"])], "completed work")
    require(work["status"] == "COMPLETED" and len(work["completionSourceIds"]) == 1 and
            eqid(work["completionSourceIds"][0], ids["nextSource"]), "source-bound work resolution")
    require(o["day2-ready"]["canClose"] is True and o["day2-close"]["status"] == "CLOSED", "successor close")
    close = o["day2-close"]
    closure = one(j["successor-closure"], "SQL successor closure")
    require(close == o["day2-close-replay"] == o["day2-successor-closure"]["closure"] and
            o["day2-successor-closure"]["currentOpenWorkCount"] == 0 and
            closure["TenantId"] == r["tenant"] and closure["ActorId"] == "b01e1-ops" and
            closure["Status"] == "CLOSED" and closure["OpenWorkCount"] == close["openWorkCount"] == 0 and
            eqid(closure["TripId"], ids["nextTrip"]) and closure["Snapshot"] == close["snapshot"] and
            closure["ExpectedRevision"].upper() == o["day2-ready"]["revision"].upper(), "SQL successor closure scope")
    for sql_key, http_key in (("TripId", "tripId"), ("ClosureId", "closureId"), ("CommandId", "commandId"), ("HandoffId", "handoffId")):
        require(eqid(closure[sql_key], close[http_key]), "successor closure " + sql_key)
    unload = one(j["successor-unload"], "successor unload")
    require(eqid(unload["Id"], closure["HandoffId"]) and eqid(unload["TripId"], ids["nextTrip"]) and
            eqid(unload["Id"], o["day2-unload"]["sourceId"]), "successor handoff")
    opening = one(j["successor-opening"], "successor opening")
    require(opening["SnapshotCode"].startswith("APP03-A-VEHICLE-") and
            (opening["BaseQuantity"], opening["CostAmount"]) == (0, 0) and
            eqid(opening["StockLocationId"], ids["nextVehicle"]) and eqid(opening["SkuId"], r["sku"]), "successor vehicle opening")
    cash = one(j["successor-cash"], "successor cash")
    require(all(cash[k] == 0 for k in ("Receipts", "Offers", "Acceptances", "LedgerEffects")), "no A cash or custody effects")
    require(len(j["final-trips"]) == 2 and not eqid(r["trip"], ids["nextTrip"]), "distinct trips")
    for trip_id, status, date in ((r["trip"], "CLOSED_WITH_OPEN_CASES", "2026-11-23"), (ids["nextTrip"], "CLOSED", "2026-11-24")):
        trip_row = one([x for x in j["final-trips"] if eqid(x["Id"], trip_id)], "final trip")
        require(trip_row["Status"] == status and trip_row["BusinessDate"][:10] == date, "final trip identity/date")
    require(len(j["final-deliveries"]) == 2, "exactly two sales / no duplicate")
    for delivery_id, trip_id, source_id, expected in (
            (r["delivery"], r["trip"], r["source"], ("B", 2, 40000, 24000)),
            (ids["nextDelivery"], ids["nextTrip"], ids["nextSource"], ("A", 3, 54000, 36000))):
        row = one([x for x in j["final-deliveries"] if eqid(x["Id"], delivery_id)], "final delivery")
        require(eqid(row["TripId"], trip_id) and eqid(row["BusinessSourceId"], source_id) and
                tuple(row[k] for k in ("RightKind", "BaseQuantity", "PayableAmount", "CostAmount")) == expected, "final delivery lineage")
    require(len(j["final-balances"]) == 3 and not eqid(r["vehicle"], ids["nextVehicle"]), "three distinct final locations")
    for loc, expected in ((r["warehouse"], (5, 60000)), (r["vehicle"], (0, 0)), (ids["nextVehicle"], (0, 0))):
        row = one([x for x in j["final-balances"] if eqid(x["StockLocationId"], loc)], "final balance")
        require((row["OnHandBaseQuantity"], row["OnHandCostAmount"]) == expected, "final physical conservation")
    pool = one(j["final-pool"], "final pool")
    require((pool["OnHandBaseQuantity"], pool["AllocatedBaseQuantity"]) == (5, 0), "final pool conservation")


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--source", required=True)
    args = p.parse_args()
    paths = sorted(Path("tests/FmcgDms.Api.Tests/bin/Release").glob("**/TestResults/LAB-E02/b01e2-*.json"))
    require(len(paths) == 2, "expected two B01E.2 raw receipts")
    receipts = [json.loads(p.read_text(encoding="utf-8-sig"), parse_float=Decimal) for p in paths]
    require(Counter(r["tenant"] for r in receipts) == Counter({"tenant-a": 1, "tenant-b": 1}), "E2 tenant inventory")
    e1_paths = sorted(Path("tests/FmcgDms.Api.Tests/bin/Release").glob("**/TestResults/LAB-E02/b01e1-*.json"))
    require(len(e1_paths) == 4, "expected four E1 regression receipts")
    e1 = [json.loads(p.read_text(encoding="utf-8-sig"), parse_float=Decimal) for p in e1_paths]
    require(len({r["fixtureNonce"] for r in e1 + receipts}) == 6, "distinct E1/E2 nonces")
    for r in receipts:
        verify(r, args.source, os.environ["GITHUB_SHA"], os.environ["GITHUB_RUN_ID"], os.environ["GITHUB_RUN_ATTEMPT"])
    print("B01E.2: 2/2 exact-source fully mixed vehicle and successor raw receipts reconciled.")


if __name__ == "__main__":
    main()
