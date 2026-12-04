"""Independent exact-run gate for the ordinary Owner preparation slice.

This is not the B lot-write admission gate. No inferred PASS from isolated E1/E2.
"""
import base64
import hashlib
import json
import os
import re
import sys
import uuid
import xml.etree.ElementTree as ET
from datetime import datetime
from pathlib import Path

TENANTS = ("tenant-a", "tenant-b")
DATES = {"start": "2026-11-23", "resume": "2026-11-23", "next-day": "2026-11-24"}
ACTOR = "c1-dev-sales"
CHECKER = "app03-commercial-checker"
APP = "/api/synthetic/app03"
C1 = "/api/synthetic/app02c1"
GR = APP + "/goods-receipts"
COMM = APP + "/commercial-b"
PATHS = {
    "sku": APP + "/skus/create", "warehouse": APP + "/warehouses/save",
    "customer": C1 + "/customers/save", "selection": C1 + "/ship-to-selections",
    "readiness": GR + "/readiness", "early": GR + "/post", "late": GR + "/post",
    "promotion": GR + "/sales-readiness", "proposal": COMM + "/propose",
    "approval": COMM + "/approve",
}
KINDS = {
    "sku": "SKU_CREATE", "warehouse": "WAREHOUSE_SAVE", "customer": "CUSTOMER_SAVE",
    "selection": "SHIP_TO_SELECT", "readiness": "GR_RECEIVE_READY",
    "promotion": "GR_A_STOCK_READY", "proposal": "B_COMMERCIAL_PROPOSE",
    "approval": "B_COMMERCIAL_APPROVE",
}


def need(ok, message):
    if not ok:
        raise ValueError(message)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def gid(value):
    result = uuid.UUID(value)
    need(result.int != 0, "empty GUID")
    return str(result)


def normalized_sql(value):
    # SQL Server FOR JSON may render uniqueidentifier values in uppercase.
    # Normalize GUID fields for comparison, not embedded payloads or hashes.
    if isinstance(value, dict):
        return {k: normalized_sql(v) for k, v in value.items()}
    if isinstance(value, list):
        return [normalized_sql(v) for v in value]
    if isinstance(value, str) and re.fullmatch(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", value):
        return gid(value)
    return value


def equal(row, expected):
    for k, v in expected.items():
        need(row[k] == v, f"{k}: expected {v!r}, actual {row[k]!r}")


def index(rows, key, expected):
    need(isinstance(rows, list), f"{key} inventory is not an array")
    result = {row[key]: row for row in rows}
    need(len(rows) == len(result) and set(result) == set(expected), f"unexpected {key} inventory")
    return result


def one(rows):
    need(isinstance(rows, list) and len(rows) == 1, "expected one SQL row")
    return rows[0]


def digest(text):
    return hashlib.sha256(text.encode("utf-8")).hexdigest().upper()


def receipt_hash(tenant, payload):
    lines = payload["lines"]
    fields = ["APP03-GR-v1", tenant, ACTOR, gid(payload["commandId"]), gid(payload["warehouseId"]),
              payload["sourceNumber"], payload["note"], "1" if payload["confirmed"] else "0", str(len(lines))]
    for line in lines:
        fields.extend([gid(line["skuId"]), line["quantity"], line["lotCode"], line["expiry"], line["unitCost"]])
    return digest("\n".join("-" if v is None else base64.b64encode(v.encode("utf-8")).decode("ascii") for v in fields))


def check_writes(browser, phase, tenant, nonce):
    equal(browser, {"runId": nonce, "phase": phase, "tenant": tenant, "businessDate": DATES[phase], "completed": True})
    names = list(PATHS)[:-1] if phase == "start" else ["approval"] if phase == "resume" else []
    need([w["name"] for w in browser["writes"]] == names, "missing or unexpected browser writes")
    need(browser["posts"] == [PATHS[n] for n in names], "actual browser POST inventory differs")
    for w in browser["writes"]:
        equal(w, {"path": PATHS[w["name"]], "commandId": gid(w["input"]["commandId"]), "id": gid(w["outcome"]["id"])})
        equal(w["outcome"], {"httpStatus": 200, "code": "APPLIED", "replayed": False})
    return {w["name"]: w for w in browser["writes"]}


def check_pending_commercial_sets(sql):
    # A pending proposal has two explicitly present, empty SQL arrays.
    # Null, missing fields, malformed values and any early rows fail closed.
    for key in ("approvals", "quotes"):
        need(key in sql and isinstance(sql[key], list), f"{key} inventory is not an array")
        need(not sql[key], "proposal approved before restart: " + key)


def check_sql(sql, w, tenant, phase):
    suffix = tenant[-1].upper()
    ids = {k: v["id"] for k, v in w.items()}
    cid = {k: v["commandId"] for k, v in w.items()}
    equal(sql, {"tenant": tenant, "stockRights": 0, "manifestLines": 0, "sales": 0,
                "receivables": 0, "bindings": 0, "cashWitnesses": 0, "peerRows": 0})
    equal(one(sql["sku"]), {"id": ids["sku"], "code": "SKU-OWNER-B-" + suffix, "baseUom": "EA", "active": True})
    warehouse = one(sql["warehouse"])
    equal(warehouse, {"id": ids["warehouse"], "code": "WH-OWNER-B-" + suffix, "kind": "WAREHOUSE", "active": True})
    need(re.fullmatch(r"[0-9A-F]{16}", warehouse["rowVersion"]), "warehouse rowversion")
    equal(one(sql["customer"]), {"id": ids["customer"], "code": "C-OWNER-B-" + suffix, "active": True})
    selection = one(sql["selections"])
    equal(selection, {"id": ids["selection"], "customerId": ids["customer"], "actor": ACTOR,
                      "commandId": cid["selection"], "origin": "DIRECT"})
    need(selection["payloadHash"] == digest(selection["payload"]), "selection payload hash")
    need(json.loads(selection["payload"]) == w["selection"]["input"]["address"], "selection payload differs from submitted address")
    commands = index(sql["commands"], "commandId", [cid[n] for n in w if n in KINDS])
    for n in w:
        if n in KINDS:
            row = commands[cid[n]]
            equal(row, {"actor": CHECKER if n == "approval" else ACTOR, "kind": KINDS[n],
                        "resultId": ids[n], "httpStatus": 200, "code": "APPLIED", "hashVersion": 1})
            need(re.fullmatch(r"[0-9A-F]{64}", row["hash"]), "invalid C1 request hash")
    equal(one(sql["readiness"]), {"id": ids["readiness"], "warehouseId": ids["warehouse"], "skuId": ids["sku"],
                                 "actor": ACTOR, "commandId": cid["readiness"], "baseUom": "EA", "step": 1})
    equal(one(sql["promotion"]), {"id": ids["promotion"], "readinessId": ids["readiness"],
                                 "warehouseId": ids["warehouse"], "skuId": ids["sku"], "actor": ACTOR,
                                 "commandId": cid["promotion"], "baseUom": "EA", "step": 1, "quantity": 10,
                                 "cost": 120000, "businessDate": DATES["start"]})
    equal(one(sql["physical"]), {"warehouseId": ids["warehouse"], "quantity": 10, "cost": 120000})
    equal(one(sql["pool"]), {"warehouseId": ids["warehouse"], "quantity": 10, "allocated": 0})
    equal(one(sql["units"]), {"uom": "EA", "factor": 1, "step": 1})
    receipts = index(sql["receipts"], "sourceId", [ids["early"], ids["late"]])
    lot_ids = []
    source_lines = []
    for name, qty, expiry in (("early", 4, "2026-11-28"), ("late", 6, "2026-11-30")):
        row = receipts[ids[name]]
        lot_code = "OWNER-" + suffix + "-" + name.upper()
        equal(row, {"warehouseId": ids["warehouse"], "skuId": ids["sku"], "lotCode": lot_code,
                    "expiry": expiry, "quantity": qty, "unitCost": 12000, "amount": qty * 12000,
                    "baseUom": "EA", "step": 1, "sourceNumber": "GR-OWNER-" + suffix + "-" + name.upper(),
                    "sourceKind": "GOODS_RECEIPT", "actor": ACTOR, "status": "APPLIED",
                    "outcomeCode": "APPLIED", "businessDate": DATES["start"], "effectCount": 1,
                    "ledgerQuantity": qty, "ledgerAmount": qty * 12000})
        need(gid(row["commandId"]) == cid[name], "receipt command identity")
        need(row["commandHash"] == receipt_hash(tenant, w[name]["input"]), "receipt command hash")
        lot_ids.append(gid(row["lotId"]))
        source_lines.append(gid(row["sourceLineId"]))
    need(len(set(lot_ids)) == len(set(source_lines)) == 2, "receipt lineage reused")
    lots = index(sql["lots"], "id", lot_ids)
    for row in receipts.values():
        equal(lots[row["lotId"]], {"code": row["lotCode"], "expiry": row["expiry"]})
    proposal = one(sql["proposals"])
    equal(proposal, {"id": ids["proposal"], "customerId": ids["customer"], "maker": ACTOR,
                     "commandId": cid["proposal"], "expectedVersion": 0})
    payload = json.loads(proposal["payload"])
    sent = dict(w["proposal"]["input"])
    for field in ("effectiveFromUtc", "effectiveUntilUtc"):
        expected = "2026-11-23T02:00:00+00:00" if field == "effectiveFromUtc" else "2026-11-30T02:00:00+00:00"
        need(datetime.fromisoformat(payload.pop(field)) == datetime.fromisoformat(sent.pop(field)) ==
             datetime.fromisoformat(expected), "proposal validity window")
    need(payload == sent, "persisted commercial proposal differs from original input")
    equal(payload, {"customerId": ids["customer"], "expectedVersion": 0, "taxMode": "EXCLUSIVE",
                    "termsDays": 0, "confirmed": True})
    need(float(payload["orderDiscount"]) == float(payload["creditCap"]) == 0, "non-cash B policy")
    equal(one(payload["quotes"]), {"skuId": ids["sku"]})
    need(float(one(payload["quotes"])["unitPrice"]) == 20000 and float(one(payload["quotes"])["taxRate"]) == 0,
         "unexpected proposed price or tax")
    if phase == "start":
        check_pending_commercial_sets(sql)
    else:
        evidence = "DEV-B-SALES-READY-01C:" + uuid.UUID(ids["proposal"]).hex
        equal(one(sql["approvals"]), {"proposalId": ids["proposal"], "planId": ids["approval"], "maker": ACTOR,
                                     "checker": CHECKER, "commandId": cid["approval"], "customerId": ids["customer"],
                                     "version": 1, "taxMode": "EXCLUSIVE", "discount": 0, "evidenceRef": evidence})
        equal(w["approval"]["input"], {"proposalId": ids["proposal"],
                                      "proposalHash": digest("B_COMMERCIAL_PROPOSE\n" + proposal["payload"]), "confirmed": True})
        equal(one(sql["quotes"]), {"planId": ids["approval"], "skuId": ids["sku"], "unitPrice": 20000,
                                  "taxRate": 0, "discount": 0, "termsDays": 0, "creditCap": 0,
                                  "decision": "APPROVED", "evidenceRef": evidence})
        gid(one(sql["quotes"])["quoteId"])


def check_reads(browser, phase, w):
    names = ["lookup-" + n for n in ("sku", "warehouse", "customer", "selection", "proposal", "early", "late")]
    names += ["customer-detail", "sales-readiness", "receipt-early", "receipt-late", "checker-catalog-before"]
    if phase == "start":
        names += ["maker-catalog"]
    else:
        names += ["lookup-approval", "checker-catalog-after", "peer-sku-lookup", "peer-proposal-lookup", "peer-receipt"]
    reads = index(browser["reads"], "name", names)
    for n, row in reads.items():
        need(row["status"] == (404 if n.startswith("peer-") else 200), "incorrect read outcome: " + n)
        if n.startswith("lookup-"):
            equal(row["data"], {"id": w[n[7:]]["id"], "code": "APPLIED", "replayed": True})
    pair = one([p for p in reads["sales-readiness"]["data"]["pairs"] if p["readinessId"] == w["readiness"]["id"]])
    equal(pair, {"skuId": w["sku"]["id"], "warehouseId": w["warehouse"]["id"],
                 "transitionId": w["promotion"]["id"], "status": "A_STOCK_READY", "receiptLines": 2})
    need(float(pair["quantity"]) == 10 and float(pair["value"]) == 120000, "readiness API inventory")
    for name in ("early", "late"):
        receipt = reads["receipt-" + name]["data"]
        equal(receipt["header"], {"id": w[name]["id"], "warehouseId": w["warehouse"]["id"], "lineCount": 1})
        equal(one(receipt["lines"]), {"skuId": w["sku"]["id"]})
    detail = reads["customer-detail"]["data"]
    equal(detail["customer"], {"id": w["customer"]["id"]})
    one([s for s in detail["selections"] if s["id"] == w["selection"]["id"]])
    before = one([p for p in reads["checker-catalog-before"]["data"]["proposals"] if p["id"] == w["proposal"]["id"]])
    equal(before, {"maker": ACTOR, "planId": w["approval"]["id"] if phase == "next-day" else None})
    if phase != "start":
        after = one([p for p in reads["checker-catalog-after"]["data"]["proposals"] if p["id"] == w["proposal"]["id"]])
        equal(after, {"planId": w["approval"]["id"], "checker": CHECKER})


def verify(folder, source, head, run_id, attempt):
    receipt = read(folder / "preparation-review.json")
    nonce = receipt["runId"]
    need(re.fullmatch(r"[0-9a-f]{32}", nonce) and folder.name == nonce, "owned nonce")
    equal(receipt, {"schema": "B01E3_OWNER_PREPARATION_V1", "source": source, "sourceHeadSha": head,
                    "workflowRunId": run_id, "workflowAttempt": attempt, "status": "CAPTURE_COMPLETE",
                    "ownerLotWriteAdmission": "DISABLED", "integratedLotJourney": "NOT_VERIFIED", "removed": True})
    need([s["phase"] for s in receipt["stages"]] == list(DATES), "phase inventory")
    originals = {t: {} for t in TENANTS}
    previous = None
    previous_sql = {}
    for stage in receipt["stages"]:
        phase = stage["phase"]
        need(stage == read(folder / (phase + "-stage.json")), "raw stage mismatch")
        equal(stage, {"businessDate": DATES[phase], "apiExited": True, "viteExited": True,
                      "oldCredentialStatuses": [] if phase == "start" else [401] * 4})
        need(re.fullmatch(r"http://(?:localhost|127\.0\.0\.1):\d+/?", stage["origin"]), "not loopback")
        need(stage["apiPid"] > 0 and stage["vitePid"] > 0 and stage["apiPid"] != stage["vitePid"], "host identity")
        need(stage["beforeDatabases"] == stage["afterDatabases"], "Stop changed DB identity")
        dbs = index(stage["beforeDatabases"], "tenant", TENANTS)
        need(len({d["databaseId"] for d in dbs.values()}) == 2 and len({d["name"] for d in dbs.values()}) == 2, "DB alias")
        for t, db in dbs.items():
            equal(db, {"owner": nonce, "nonce": nonce, "tenant": t, "sessionRunId": nonce, "boundTenant": t})
            need(db["databaseId"] > 0 and nonce in db["name"].lower() and db["createdAt"], "database identity")
        if previous is not None:
            need(stage["beforeDatabases"] == previous["afterDatabases"] and stage["origin"] == previous["origin"]
                 and stage["apiPid"] != previous["apiPid"] and stage["vitePid"] != previous["vitePid"], "persistent restart")
        browsers = index(stage["browser"], "tenant", TENANTS)
        sql_rows = index(stage["sql"], "tenant", TENANTS)
        for t in TENANTS:
            b, sql = browsers[t], sql_rows[t]
            need(b == read(folder / (phase + "-" + t + ".json")), "raw browser mismatch")
            need(sql == read(folder / (phase + "-" + t + "-sql.json")), "raw SQL mismatch")
            originals[t].update(check_writes(b, phase, t, nonce))
            check_sql(normalized_sql(sql), originals[t], t, phase)
            check_reads(b, phase, originals[t])
            if t in previous_sql:
                old = previous_sql[t]
                if phase == "resume":
                    # Only approval, quote and the checker receipt may change.
                    for k in old:
                        if k not in ("commands", "approvals", "quotes"):
                            need(old[k] == sql[k], "unexpected change after Resume: " + k)
                    need(all(c in sql["commands"] for c in old["commands"]), "original command changed")
                else:
                    need(old == sql, "NextDay changed original preparation records")
            previous_sql[t] = sql
        all_writes = [w for t in TENANTS for w in originals[t].values()]
        need(len({w["id"] for w in all_writes}) == len({w["commandId"] for w in all_writes}) == len(all_writes),
             "cross-tenant or repeated original identity")
        junit = list(ET.parse(folder / phase / "junit.xml").getroot().iter("testcase"))
        need(len(junit) == 2 and all(sum(t + ":" in c.attrib["name"] for c in junit) == 1 for t in TENANTS)
             and not any(c.find(tag) is not None for c in junit for tag in ("failure", "error", "skipped")),
             "Chromium JUnit inventory not 2/2 PASS")
        previous = stage


def main():
    args = tuple(os.environ[k] for k in ("GITHUB_SHA", "APP03_SOURCE_HEAD_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT"))
    receipts = list(Path("TestResults/b01e3-owner-preparation").glob("*/preparation-review.json"))
    need(len(receipts) == 1, "expected exactly one fresh owned preparation receipt")
    verify(receipts[0].parent, *args)
    print("B01E3 Owner preparation: 6/6 browser cases; 20 original writes; exact SQL/DB/phase checks. Lot-write remains disabled.")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, TypeError, OSError, ET.ParseError) as exc:
        sys.exit("Owner preparation gate FAILED: " + str(exc))
