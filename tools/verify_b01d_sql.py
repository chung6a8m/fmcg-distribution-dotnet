"""Fail closed on B01D raw, exact-source two-tenant SQL and browser receipts.

Independent literal oracle: no import of the application or test's expected values.
The four cells are mandatory in each core/browser run. This is synthetic evidence.
"""
import argparse
import json
import os
import re
from collections import Counter
from decimal import Decimal
from pathlib import Path
from xml.etree import ElementTree as ET

COLUMNS = ("mainQ mainV vehicleQ vehicleV poolQ allocated free aHeld bConsumed "
           "deliveries cash allocatedCash gross applied net cogs custody early late").split()
LOADED = [6, 72000, 4, 48000, 6, 4, 2, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]
SOLD = [6, 72000, 2, 24000, 6, 4, 2, 3, 2, 1, 40000, 40000, 40000, 40000, 0, 24000, 40000, 1, 1]
ALL = [6, 72000, 0, 0, 6, 4, 2, 3, 4, 2, 80000, 80000, 80000, 80000, 0, 48000, 80000, 1, 3]
RETURN_PARTIAL = [8, 96000, 0, 0, 8, 3, 5, 3, 2, 1, 40000, 40000, 40000, 40000, 0, 24000, 40000, 1, 1]
RETURN_ALL = [6, 72000, 0, 0, 6, 3, 3, 3, 4, 2, 80000, 80000, 80000, 80000, 0, 48000, 80000, 1, 3]


def require(condition, message):
    if not condition:
        raise ValueError(message)


def normalize_guids(value):
    # SQL FOR JSON and .NET/Chromium may emit different GUID letter casing.
    # Preserve every other value (including nonces, hashes, and business codes).
    if isinstance(value, str) and re.fullmatch(
            r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", value):
        return value.lower()
    if isinstance(value, dict):
        return {key: normalize_guids(item) for key, item in value.items()}
    if isinstance(value, list):
        return [normalize_guids(item) for item in value]
    return value


def load(path):
    return normalize_guids(json.loads(path.read_text(encoding="utf-8-sig"), parse_float=Decimal))


def singleton(rows, label):
    require(len(rows) == 1, f"{label}: expected one row")
    return rows[0]


def verify_cell(r, mode, source, checkout, run, attempt):
    require(r["schema"] == "DEV_B01D_LOT_SALE_SQL_V1" and r["completed"] is True, "incomplete SQL cell")
    require(r["sourceHeadSha"] == source and r["workflowSha"] == checkout and
            str(r["runId"]) == run and str(r["attempt"]) == attempt, "wrong source/run/attempt")
    require(r["tenant"] in ("tenant-a", "tenant-b") and type(r["partialReturn"]) is bool, "wrong cell identity")
    require(r["browserVerify"] is (mode == "browser"), "wrong verification mode")
    require(re.fullmatch("[0-9a-f]{32}", r["fixtureNonce"]), "wrong nonce")
    require(r["peerBefore"] == r["peerAfter"] and re.fullmatch("[0-9A-F]{64}", r["peerBefore"]), "peer drift")
    partial = r["partialReturn"]
    expected = {
        "loaded": LOADED, "no-posting-before-sale": LOADED, "rollback-no-effects": LOADED,
        "first-sale": SOLD, "replay-no-duplicate": SOLD,
        ("partial-sale-before-return" if partial else "race-no-oversale"): SOLD if partial else ALL,
        "post-sale-return": RETURN_PARTIAL if partial else RETURN_ALL,
    }
    checkpoints = r["checkpoints"]
    require(len(checkpoints) == len(expected) and {c["stage"] for c in checkpoints} == set(expected), "checkpoint inventory")
    for c in checkpoints:
        require(c["columns"] == COLUMNS, "SQL column drift")
        require(c["actual"] == expected[c["stage"]] and c["expected"] == expected[c["stage"]], "literal SQL mismatch")

    raw = r["raw"]
    sales = raw["deliveries"]
    count = 1 if partial else 2
    require(len(sales) == count and len({d["Id"] for d in sales}) == count, "delivery inventory")
    require(len(raw["pricing"]) == count and len(raw["receipts"]) == count and
            len(raw["allocations"]) == count and len(raw["receivables"]) == count and
            len(raw["saleSources"]) == count and len(raw["ledger"]) == count * 6, "posting inventory")
    require(len(raw["issues"]) == (2 if partial else 3), "lot issue inventory")
    require(len({c["Id"] for c in raw["commands"]}) == len(raw["commands"]), "command duplicates")
    for d in sales:
        did, line = d["Id"], d["BusinessSourceLineId"]
        require(d["TenantId"] == r["tenant"] and d["TripId"] == r["trip"] and d["StockRightId"] == r["right"] and
                d["TripManifestLineId"] == r["manifest"] and d["SkuId"] == r["sku"] and
                d["RightKind"] == "B" and d["InvoiceEligible"] is False and
                (d["BaseQuantity"], d["PayableAmount"], d["CostAmount"]) == (2, 40000, 24000), "delivery scope/value")
        p = singleton([p for p in raw["pricing"] if p["SaleDeliveryId"] == did], "price")
        require(p["PlanId"] == r["plan"] and p["Currency"] == "VND" and p["UnitPrice"] == 20000 and p["TaxAmount"] == 0, "price snapshot")
        cash = singleton([c for c in raw["receipts"] if c["SaleDeliveryId"] == did], "cash")
        ar = singleton([a for a in raw["receivables"] if a["SaleDeliveryId"] == did], "AR")
        alloc = singleton([a for a in raw["allocations"] if a["CashReceiptId"] == cash["Id"]], "allocation")
        require(cash["BusinessSourceLineId"] == line == ar["BusinessSourceLineId"] and
                cash["CustomerId"] == d["CustomerId"] == ar["CustomerId"] == alloc["CustomerId"] and
                cash["TripId"] == d["TripId"] and alloc["ReceivableOpenItemId"] == ar["Id"] and
                cash["ReceivedAmount"] == cash["AppliedAmount"] == ar["OriginalAmount"] ==
                ar["AppliedAmount"] == alloc["AppliedAmount"] == 40000 and ar["OutstandingAmount"] == 0, "cash/AR binding")
        src = singleton([s for s in raw["saleSources"] if s["Id"] == d["BusinessSourceId"]], "source")
        cmd = singleton([c for c in raw["commands"] if c["Id"] == src["BusinessCommandId"]], "command")
        require(src["SourceKind"] == "B_SALE_DELIVERY" and src["TripId"] == r["trip"] and
                src["CustomerId"] == d["CustomerId"] and cmd["Status"] == "APPLIED" and
                cmd["TripId"] == r["trip"] and cmd["ActorId"] == src["ActorId"], "source/command binding")
        effects = [e for e in raw["ledger"] if e["BusinessSourceLineId"] == line]
        expected_effects = {
            "PHYSICAL-OUT": ("PHYSICAL_STOCK", -2, -24000),
            "COGS": ("COGS", 0, 24000), "AR-GROSS": ("AR", 0, 40000),
            "RIGHT-B-USED": ("RIGHT_B_CONSUMED", -2, 0),
            "AR-CASH-ALLOC": ("AR", 0, -40000), "CASH-CUSTODY": ("CUSTODY", 0, 40000),
        }
        require(len(effects) == 6 and
                {e["EffectKey"]: (e["LedgerKind"], e["QuantityDelta"], e["AmountDelta"]) for e in effects}
                == expected_effects, "six source-bound effects")
        issues = [i for i in raw["issues"] if i["DeliveryId"] == did]
        require(sum(i["Quantity"] for i in issues) == 2 and all(i["Quantity"] > 0 for i in issues), "delivery lot quantity")
        if d["BusinessSourceId"] == r["source"]:
            require({i["Code"]: i["Quantity"] for i in issues} == {"EARLY": 1, "LATE": 1}, "first sale FEFO")
    require(sum(i["Quantity"] for i in raw["issues"] if i["Code"] == "EARLY") == 1 and
            sum(i["Quantity"] for i in raw["issues"] if i["Code"] == "LATE") == (1 if partial else 3), "total lot issues")
    right = singleton(raw["rightAfter"], "right")
    release = singleton(raw["quotaRelease"], "quota release")
    require(right["Id"] == release["StockRightId"] == r["right"] and right["Status"] == "RELEASED" and
            right["GrantedBaseQuantity"] == 5 and right["ConsumedBaseQuantity"] == (2 if partial else 4) and
            right["ReleasedBaseQuantity"] == release["ReleasedBaseQuantity"] == (3 if partial else 1) and
            release["NeverLoadedBaseQuantity"] == 1, "right conservation")
    if partial:
        unload = singleton(raw["unloadLines"], "physical return")
        lot = singleton(raw["lotUnload"], "lot return")
        require(unload["TripUnloadId"] == release["TripUnloadId"] and unload["TripManifestLineId"] == lot["ManifestLineId"] == r["manifest"] and
                unload["BaseQuantity"] == lot["Quantity"] == 2 and unload["CostAmount"] == 24000 and lot["Code"] == "LATE",
                "only unissued LATE returned")
    else:
        require(raw["unloadLines"] == [] and raw["lotUnload"] == [], "sold-out manifest returned")
    rec = singleton([x for x in r["observations"] if x.get("stage") == "lost-ack-os-restart"], "recovery")
    require(rec["browser"] is (mode == "browser") and rec["source"] == r["source"] and
            rec["running"]["pid"] == rec["stopped"]["pid"] != rec["newProcess"]["pid"] and rec["stopped"]["exited"] is True and
            rec["committed"] == rec["stoppedDigest"] == rec["resumedDigest"] != rec["before"] and
            rec["peerBefore"] == rec["peerAfter"] and rec["recovered"]["sourceId"] == rec["replayed"]["sourceId"] == r["source"] and
            rec["recovered"]["replayed"] is True and rec["replayed"]["replayed"] is True, "process recovery")
    if mode == "core":
        require(rec["transport"].startswith("HTTP/1.1 200") and rec["browserReceipt"] is None, "TCP response witness")
    else:
        require(rec["browserReceipt"]["original"] == rec["original"], "browser original command")
    return len(checkpoints) * len(COLUMNS)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--mode", choices=("core", "browser"), required=True)
    parser.add_argument("--source", required=True)
    args = parser.parse_args()
    checkout, run, attempt = (os.environ[k] for k in ("GITHUB_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
    paths = sorted(Path("tests/FmcgDms.Api.Tests/bin/Release").glob("**/TestResults/LAB-E02/b01d-*-lot-sale-*.json"))
    require(len(paths) == 4, "expected exactly four B01D SQL receipts")
    receipts = [load(p) for p in paths]
    require(Counter((r["tenant"], r["partialReturn"]) for r in receipts) ==
            Counter((t, p) for t in ("tenant-a", "tenant-b") for p in (False, True)), "missing or duplicate tenant/arm")
    require(len({r["fixtureNonce"] for r in receipts}) == 4, "reused scratch nonce")
    total = sum(verify_cell(r, args.mode, args.source, checkout, run, attempt) for r in receipts)
    require(total == 532, "wrong checkpoint count")
    if args.mode == "browser":
        base = Path("web/test-results/b01d")
        require({p.name for p in base.iterdir() if p.is_dir()} == {r["fixtureNonce"] for r in receipts}, "browser nonce inventory")
        for r in receipts:
            folder = base / r["fixtureNonce"]
            browser = load(folder / "receipt.json")
            rec = singleton([x for x in r["observations"] if x.get("stage") == "lost-ack-os-restart"], "browser recovery")
            require(browser["drops"] == 1 and browser["original"] == rec["original"] and
                    browser["posted"]["sourceId"] == browser["replayed"]["sourceId"] ==
                    browser["lookedUp"]["sourceId"] == r["source"] and browser["posted"]["status"] == "APPLIED" and
                    browser["posted"]["replayed"] is False and browser["replayed"]["replayed"] is True and
                    browser["lookedUp"]["replayed"] is True, "browser raw receipt mismatch")
            suite = ET.parse(folder / "junit.xml")
            require(len(suite.findall(".//testcase")) == 1 and not suite.findall(".//failure") and
                    not suite.findall(".//error") and not suite.findall(".//skipped"), "browser JUnit")
    print(f"B01D {args.mode}: 4/4 source-bound receipts, {total}/{total} literal checkpoint cells; raw source/return/recovery checked.")


if __name__ == "__main__":
    main()
