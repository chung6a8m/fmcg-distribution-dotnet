"""Independent raw inventory check; never grants B01 Owner lot-write admission."""
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import uuid
import xml.etree.ElementTree as ET

PHASES = (("start", "2026-11-23"), ("resume", "2026-11-23"), ("next-day", "2026-11-24"))
TENANTS = ("tenant-a", "tenant-b")
TABLES = {
    "PhysicalStockBalance", "PhysicalStockOpening", "PhysicalStockMovement",
    "StockPool", "StockRight", "BQuota", "BusinessCommand", "BusinessSource",
    "LedgerEffect", "SaleDelivery", "ReceivableOpenItem", "CashReceipt",
    "F03Lot", "F03LotIssue", "TripManifestLine", "ShipToSnapshot", "D2ShipToBinding", "VerifiedCashEvidence",
}
ROUTES = {
    "/__b01b-verifier/quota", "/__b01b-verifier/open", "/__b01b-verifier/load",
    "/api/synthetic/app02d2/b01d/preview", "/api/synthetic/app02d2/b01d/sales",
    "/__b01e3-witness/address", "/__b01e3-witness/cash", "/__b01e3-witness/verify",
}


def need(value, message):
    if not value:
        raise ValueError(message)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def guid(value):
    return isinstance(value, str) and uuid.UUID(value).int != 0


def index(rows, key, expected):
    result = {key(row): row for row in rows}
    need(len(rows) == len(result) == len(expected) and set(result) == set(expected),
         "missing, duplicate or unexpected inventory keys")
    return result


def verify(folder, source, head, run_id, attempt):
    receipt = read(folder / "admission-review.json")
    nonce = receipt["runId"]
    need(re.fullmatch(r"[0-9a-f]{32}", nonce) and nonce == folder.name, "nonce mismatch")
    need(receipt["schema"] == "B01E3_ADMISSION_CONTAINMENT_V1"
         and receipt["status"] == "CONTAINMENT_VERIFIED" and receipt["removed"] is True
         and receipt["ownerLotWriteAdmission"] == "DISABLED"
         and receipt["integratedLotJourney"] == "NOT_VERIFIED"
         and receipt["addressScope"] == "C1_SELECTION_ONLY"
         and receipt["paymentWitness"] == "NOT_IMPLEMENTED", "scope or result mismatch")
    need((receipt["source"], receipt["sourceHeadSha"], receipt["workflowRunId"],
          receipt["workflowAttempt"]) == (source, head, run_id, attempt), "source/run/attempt mismatch")
    stages = receipt["stages"]
    need([s["phase"] for s in stages] == [p for p, _ in PHASES], "stage inventory mismatch")
    first = stages[0]
    need(re.fullmatch(r"http://127\.0\.0\.1:\d+", first["webOrigin"]), "non-loopback origin")
    for i, ((phase, date), stage) in enumerate(zip(PHASES, stages)):
        need(stage == read(folder / (phase + "-sql.json")), "raw stage differs from summary")
        need(stage["businessDate"] == date and stage["webOrigin"] == first["webOrigin"]
             and stage["apiExited"] is True and stage["viteExited"] is True, "launcher lifecycle mismatch")
        need(stage["oldCredentialStatus"] == (401 if i else None), "old signing credential mismatch")
        for key in ("apiPid", "vitePid"):
            need(type(stage[key]) is int and stage[key] > 0, "bad PID")
            if i:
                need(stage[key] != stages[i - 1][key], "process was not restarted")
        need(stage["apiPid"] != stage["vitePid"], "host PIDs overlap")
        need(stage["beforeDatabases"] == stage["afterDatabases"] == first["afterDatabases"],
             "database identity changed")
        dbs = index(stage["afterDatabases"], lambda row: row["tenant"], TENANTS)
        for tenant, db in dbs.items():
            need(db["name"] == "Fmcg_App00_" + nonce + "_" + tenant[-1].upper()
                 and db["owner"] == db["nonce"] == db["sessionRunId"] == nonce
                 and db["boundTenant"] == tenant and type(db["databaseId"]) is int
                 and db["databaseId"] > 0 and bool(db["createdAt"]), "invalid SQL ownership")
        need(dbs[TENANTS[0]]["databaseId"] != dbs[TENANTS[1]]["databaseId"], "same tenant database")

        browser = index(stage["browser"], lambda row: row["tenant"], TENANTS)
        sql = index(stage["sql"], lambda row: row["tenant"], TENANTS)
        for tenant in TENANTS:
            b, s = browser[tenant], sql[tenant]
            need(b == read(folder / (phase + "-" + tenant + ".json")), "raw browser record differs")
            need(b["runId"] == nonce and b["phase"] == phase and b["businessDate"] == date
                 and guid(b["commandId"]) and guid(b["warehouseId"]) and guid(b["tripId"])
                 and b["code"] == "WH-B01E3-" + tenant[-1].upper()
                 and b["lotSaleVerifier"] is False and b["lotLines"] == 0
                 and b["previewStatus"] == b["saleStatus"] == 404
                 and b["originalPosts"] == (0 if i else 1)
                 and b["lookupStatus"] == (200 if i else None)
                 and b["peerLookupStatus"] == (404 if i else None), "browser facts mismatch")
            need(s["id"].lower() == s["resultId"].lower() == b["warehouseId"].lower()
                 and s["commandId"].lower() == b["commandId"].lower()
                 and s["code"] == b["code"] and s["locationKind"] == "WAREHOUSE"
                 and s["isActive"] is False and s["actorId"] == "c1-dev-sales"
                 and s["commandKind"] == "WAREHOUSE_SAVE" and s["httpStatus"] == 200
                 and s["outcomeCode"] == "APPLIED"
                 and re.fullmatch(r"[0-9A-Fa-f]{16}", s["version"])
                 and re.fullmatch(r"[0-9A-Fa-f]{64}", s["requestHash"])
                 and s["warehouses"] == s["commands"] == 1
                 and s["peerWarehouseRows"] == s["peerCommandRows"] == 0, "raw SQL facts mismatch")
        addresses = index(stage["addresses"], lambda row: row["tenant"], TENANTS)
        for tenant in TENANTS:
            b = browser[tenant]
            a = b["address"]
            s = addresses[tenant]
            need(a["code"] == s["code"] == "C-B01E3-" + tenant[-1].upper()
                 and b["addressLookups"] == ([200, 200] if i else [])
                 and b["addressPeerLookups"] == ([404, 404] if i else []), "C1 browser disposition mismatch")
            for key in ("customerId", "customerCommandId", "selectionId", "selectionCommandId"):
                need(guid(a[key]) and a[key].lower() == s[key].lower()
                     and a[key].lower() != browser[next(t for t in TENANTS if t != tenant)]["address"][key].lower(),
                     "C1 identity mismatch")
            need(s["actor"] == "c1-dev-sales" and s["origin"] == "DIRECT"
                 and json.loads(s["payload"]) == {"country": "VN", "region": "HCM", "locality": "Khu DEV",
                     "line": "25 Duong " + a["code"], "recipient": "Nguoi Nhan"}
                 and hashlib.sha256(s["payload"].encode("utf-8")).hexdigest() == s["payloadHash"].lower()
                 and all(re.fullmatch(r"[0-9A-Fa-f]{64}", s[k]) for k in ("customerHash", "selectionHash"))
                 and s["customerRows"] == s["selectionRows"] == 1
                 and s["peerRows"] == s["peerCommands"] == s["bindingRows"] == s["cashRows"] == 0,
                 "C1 raw selection lineage or containment mismatch")
        need(stage["addresses"] == first["addresses"], "C1 selection changed across restart")
        for key in ("commandId", "warehouseId"):
            need(browser[TENANTS[0]][key].lower() != browser[TENANTS[1]][key].lower(),
                 "browser identities reused across tenants")
        need(stage["sql"] == first["sql"], "durable original row or command changed")

        expected = {(tenant, route) for tenant in TENANTS for route in ROUTES}
        need(stage["denials"] == read(folder / (phase + "-http-denials.json")), "raw denial mismatch")
        denials = index(stage["denials"], lambda row: (row["tenant"], row["route"]), expected)
        need(all(row["status"] == 404 for row in denials.values()), "verifier route was exposed")
        before, after = stage["beforeBusiness"], stage["afterBusiness"]
        need(before == after, "protected business effects changed")
        facts = index(before, lambda row: (row["tenant"], row["table"]),
                      {(tenant, table) for tenant in TENANTS for table in TABLES})
        need(all(type(row["rows"]) is int and row["rows"] >= 0
                 and re.fullmatch(r"[0-9A-Fa-f]{64}", row["sha256"]) for row in facts.values()),
             "invalid SQL digest")
        if i == 1:
            need(before == first["afterBusiness"], "same-day Resume changed business rows")

        cases = list(ET.parse(folder / phase / "junit.xml").getroot().iter("testcase"))
        need(len(cases) == 2 and all(
            len([case for case in cases if case.attrib.get("name", "").startswith(tenant + ":")]) == 1
            for tenant in TENANTS), "browser JUnit inventory mismatch")
        need(all(not any(case.find(tag) is not None for tag in ("failure", "error", "skipped"))
                 for case in cases), "browser JUnit contains unsuccessful tests")
    print("B01E.3 containment raw gate PASS: 3 phases, 6 browser cases, 48 direct denials; Owner lot-write disabled.")


def main():
    env = tuple(os.environ[key] for key in
                ("GITHUB_SHA", "APP03_SOURCE_HEAD_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
    need(all(env), "missing hosted source/run/attempt provenance")
    receipts = list(Path("TestResults/b01e3").glob("*/admission-review.json"))
    need(len(receipts) == 1, "expected exactly one fresh containment receipt")
    verify(receipts[0].parent, *env)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, TypeError, ET.ParseError) as exc:
        print(f"B01E.3 raw gate FAILED: {exc}", file=sys.stderr)
        sys.exit(1)
