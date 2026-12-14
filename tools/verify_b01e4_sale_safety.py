"""Independent literal B01E.4 ordinary sale safety gate. Not Owner admission."""
import argparse
from collections import Counter
from decimal import Decimal
import json
import os
from pathlib import Path
import re
import uuid

TENANTS = ("tenant-a", "tenant-b")
COLUMNS = ["mainQty","mainValue","vehicleQty","vehicleValue","quotaGranted","quotaConsumed","quotaReleased",
           "saleRows","cashRows","cashReceived","cashApplied","arOutstanding","lotIssued","writerCount",
           "custody","fund","cogs","pricingRows"]
LOADED = [6,72000,4,48000,5,0,0,0,0,0,0,0,0,0,0,0,0,0]
SOLD = [6,72000,2,24000,5,2,0,1,1,40000,40000,0,2,1,40000,0,24000,1]
START = "2026-11-23T01:00:00.0000000Z"
EXPIRY = "2026-11-23T03:00:00.0000000Z"
LABELS = {
    "missing-price":"APP03_B_PRICE_PLAN_REQUIRED",
    "non-b-price":"APP03_B_PRICE_PLAN_REQUIRED",
    "wrong-customer":"CUSTOMER_SHIPTO_OR_SKU_NOT_ELIGIBLE",
    "expired-price":"APP03_B_PRICE_PLAN_REQUIRED",
    "uncounted":"B01E3_W3A_CASH_COUNT_INVALID",
    "mixed-currency":"B01E3_W3A_CASH_COUNT_INVALID",
    "short-cash":"APP03_B_EXACT_CASH_REQUIRED",
    "over-cash":"APP03_B_EXACT_CASH_REQUIRED",
    "wrong-shipto":"CUSTOMER_SHIPTO_OR_SKU_NOT_ELIGIBLE",
    "wrong-selection":"D2_SHIPTO_SELECTION_INVALID",
    "other-trip-address":"B01E3_W3A_ADDRESS_PROVENANCE_INVALID",
    "missing-manifest":"B_LOADED_RIGHT_NOT_FOUND",
    "right-as-manifest":"B_LOADED_RIGHT_NOT_FOUND",
    "foreign-trip-manifest":"B_LOADED_RIGHT_NOT_FOUND",
    "excess-quota":"B_QUOTA_INSUFFICIENT",
    "fractional":"APP03_B_UNSUPPORTED_INPUT",
    "legacy-reference":"B01E3_W3A_EVIDENCE_SCOPE_INVALID",
}
INPUT_FIELDS = {"producerId","commandId","sourceNumber","tripId","customerId","shipToSnapshotId","selectionId",
                "outletId","tripManifestLineId","skuId","baseQuantity","countedCashAmount","currency","counted"}
GUID_FIELDS = ("tripId","customerId","shipToSnapshotId","selectionId","tripManifestLineId","skuId")


def require(ok, message):
    if not ok:
        raise ValueError(message)


def guid(value):
    require(isinstance(value,str),"GUID missing")
    g=uuid.UUID(value)
    require(g.int != 0 and str(g)==value,"GUID not canonical")
    return g


def command(value):
    require(isinstance(value,str) and re.fullmatch("[a-f0-9]{32}",value) and int(value,16)>0,"command ID")
    return value


def literal(value, expected):
    return type(value) in (int, Decimal) and value==expected


def cells(actual, expected):
    require(isinstance(actual,list) and len(actual)==len(expected)
            and all(literal(a,b) for a,b in zip(actual,expected)),"literal SQL cells")
    return len(expected)


def digest(a,b):
    require(isinstance(a,str) and re.fullmatch("[A-F0-9]{64}",a) and a==b,"protected SQL digest drift")


def counts(before,after,delta):
    require(isinstance(before,list) and isinstance(after,list) and len(before)==len(after)==2
            and all(type(x) is int and x>=0 for x in before+after)
            and after==[x+delta for x in before],"command/scope row count delta")


def input_shape(value):
    require(isinstance(value,dict) and set(value)==INPUT_FIELDS,"input inventory")
    require(value["producerId"]=="b01b-sales" and value["outletId"] is None,"ordinary writer input scope")
    command(value["commandId"])
    require(isinstance(value["sourceNumber"],str) and value["sourceNumber"] and len(value["sourceNumber"])<=80,"source number")
    for k in GUID_FIELDS:
        guid(value[k])
    require(type(value["baseQuantity"]) in (int,Decimal) and type(value["countedCashAmount"]) in (int,Decimal)
            and type(value["counted"]) is bool and isinstance(value["currency"],str),"input scalar types")


def expected_input(label, original, scope, actual):
    expected=dict(original,commandId=actual["commandId"],sourceNumber=actual["sourceNumber"])
    changes={
        "missing-price":dict(customerId=scope["alternate"],selectionId=scope["altSelection"],shipToSnapshotId=scope["altShipTo"]),
        "non-b-price":dict(customerId=scope["alternate"],selectionId=scope["altSelection"],shipToSnapshotId=scope["altShipTo"]),
        "wrong-customer":dict(customerId=scope["alternate"]),
        "uncounted":dict(counted=False), "mixed-currency":dict(currency="USD"),
        "short-cash":dict(countedCashAmount=39999), "over-cash":dict(countedCashAmount=40001),
        "other-trip-address":dict(shipToSnapshotId=scope["otherShipTo"],selectionId=scope["otherSelection"]),
        "right-as-manifest":dict(tripManifestLineId=scope["right"]),
        "foreign-trip-manifest":dict(tripId=scope["otherTrip"],shipToSnapshotId=scope["otherShipTo"],selectionId=scope["otherSelection"]),
        "excess-quota":dict(baseQuantity=5,countedCashAmount=100000),
        "fractional":dict(baseQuantity=Decimal("0.5"),countedCashAmount=10000),
    }
    expected.update(changes.get(label,{}))
    unknown={"wrong-shipto":"shipToSnapshotId","wrong-selection":"selectionId","missing-manifest":"tripManifestLineId"}
    if label in unknown:
        key=unknown[label]
        require(actual[key] not in {original[k] for k in GUID_FIELDS}
                and actual[key] not in {scope[k] for k in ("alternate","altSelection","altShipTo","right","otherTrip","otherShipTo","otherSelection")},
                "negative reference is not distinct")
        expected[key]=actual[key]
    require(actual==expected,"negative changed the wrong input")


def outcome(value,status,code,reason,source,replayed):
    require(isinstance(value,dict) and value.get("status")==status and value.get("outcomeCode")==code
            and "reasonCode" in value and value["reasonCode"]==reason
            and "sourceId" in value and value["sourceId"]==source and value.get("replayed") is replayed,
            "original outcome disposition")


def journal(value,status,code,reason,trip,source):
    require(isinstance(value,dict) and value.get("status")==status and value.get("outcomeCode")==code
            and "reasonCode" in value and value["reasonCode"]==reason and value.get("tripId")==trip
            and "sourceId" in value and value["sourceId"]==source,"durable journal scope/disposition")


RECOVERY_STAGES = ("posted","lookup","replay","conflict","revoked","revoked-lookup","revoked-replay","restored")


def verify_recovery_checkpoints(receipt, recovery):
    rows = receipt.get("recoveryCheckpoints")
    require(isinstance(rows,list) and all(isinstance(row,dict) for row in rows)
            and tuple(row.get("stage") for row in rows)==RECOVERY_STAGES,
            "exact recovery checkpoint inventory")
    for row in rows:
        stage = row["stage"]
        expected_full = recovery["revokedBefore"] if stage.startswith("revoked") else recovery["beforeRecovery"]
        digest(row["fullDigest"],expected_full)
        digest(row["effectDigest"],rows[0]["effectDigest"])
        counts(row["counts"],recovery["countsAfter"],0)
    # Bind individual terminal observations to the previously required fields.
    digest(rows[3]["fullDigest"],recovery["afterRecovery"])
    digest(rows[6]["fullDigest"],recovery["revokedAfter"])


def verify(receipt,source,checkout,run,attempt):
    require(receipt.get("schema")=="B01E4_ORDINARY_SALE_SAFETY_V1"
            and receipt.get("scopeKind")=="SERVICE_SQL_QUALIFICATION_ONLY" and receipt.get("complete") is True,
            "incomplete or wrong qualification scope")
    require((receipt.get("sourceHeadSha"),receipt.get("workflowSha"),receipt.get("runId"),receipt.get("attempt"))
            ==(source,checkout,run,attempt),"source/run/attempt")
    require(receipt.get("tenant") in TENANTS and re.fullmatch("[a-f0-9]{32}",receipt.get("fixtureNonce","")),
            "tenant/nonce")
    require(receipt.get("columns")==COLUMNS,"SQL column inventory")
    scope=receipt["scope"]; original=scope["original"]
    input_shape(original)
    require(original["counted"] is True and original["currency"]=="VND"
            and literal(original["baseQuantity"],2) and literal(original["countedCashAmount"],40000),"original valid sale")
    scoped_guids=[original[k] for k in GUID_FIELDS]+[scope[k] for k in
        ("alternate","altSelection","altShipTo","right","otherTrip","otherShipTo","otherSelection")]
    require(len({guid(x) for x in scoped_guids})==len(scoped_guids),"scope identities overlap")
    ids={original["commandId"]}; sources={original["sourceNumber"]}
    negatives=receipt["negatives"]
    require([x.get("label") for x in negatives]==list(LABELS),"exact ordered negative inventory")
    peer=None; previous_counts=None; total=0; price_cells=0
    for row in negatives:
        label=row["label"]; inp=row["input"]; input_shape(inp)
        require(inp["commandId"] not in ids and inp["sourceNumber"] not in sources,"reused negative identity")
        ids.add(inp["commandId"]); sources.add(inp["sourceNumber"])
        expected_input(label,original,scope,inp)
        require(row["atUtc"]==(EXPIRY if label=="expired-price" else START),"business clock scope")
        expected_prices={"missing-price":[0,0,0],"non-b-price":[1,0,0],"expired-price":[2,1,0]}.get(label,[2,1,1])
        price_cells+=cells(row["priceFacts"],expected_prices)
        total+=cells(row["before"],LOADED)+cells(row["after"],LOADED)
        counts(row["beforeCounts"],row["afterCounts"],1)
        if previous_counts is not None:
            require(row["beforeCounts"]==previous_counts,"unexpected command/scope between probes")
        previous_counts=row["afterCounts"]
        digest(row["beforeDigest"],row["afterDigest"]); digest(row["peerBefore"],row["peerAfter"])
        if peer is None: peer=row["peerBefore"]
        require(row["peerBefore"]==peer,"peer drift across probes")
        reason=LABELS[label]; legacy=label=="legacy-reference"
        require(row["legacy"] is legacy,"legacy lane marker")
        code=row["outcome"].get("outcomeCode")
        require(code=="REJECTED" if legacy else code=="B01E3_W3A_REJECTED","lane-specific outcome code")
        outcome(row["outcome"],"REJECTED",code,reason,None,False)
        outcome(row["replay"],"REJECTED",code,reason,None,True)
        if legacy:
            require(row["lookup"] is None,"legacy result appeared in W3A lookup")
        else:
            outcome(row["lookup"],"REJECTED",code,reason,None,True)
        journal(row["journal"],"REJECTED",code,reason,inp["tripId"],None)
    faults=receipt["faults"]
    require([(x.get("label"),x.get("table"),x.get("observedError")) for x in faults]==[
        ("writer-count","VerifiedCashEvidence",51998),("receipt-allocation","ReceiptAllocation",51999)],
        "exact observed rollback boundaries")
    for row in faults:
        require(row["commandId"]==original["commandId"] and row["triggerRemoved"] is True
                and row["lookupMissing"] is True and row["journalMissing"] is True,"rollback identity/cleanup")
        total+=cells(row["before"],LOADED)+cells(row["after"],LOADED)
        counts(row["beforeCounts"],row["afterCounts"],0)
        require(row["beforeCounts"]==previous_counts,"fault changed durable counts")
        for a,b in (("fullBefore","fullAfter"),("effectBefore","effectAfter"),("peerBefore","peerAfter")):
            digest(row[a],row[b])
        require(row["peerBefore"]==peer,"rollback peer drift")
    r=receipt["recovery"]; posted=r["source"]; guid(posted)
    require(r["commandId"]==original["commandId"],"recovery changed original ID")
    total+=cells(r["before"],LOADED)+cells(r["after"],SOLD)
    counts(r["countsBefore"],r["countsAfter"],1)
    require(r["countsBefore"]==previous_counts,"unexpected durable journal before recovery")
    for key,replayed in (("committed",False),("lookup",True),("replay",True)):
        outcome(r[key],"APPLIED","B01E3_W3A_POSTED",None,posted,replayed)
    journal(r["journal"],"APPLIED","B01E3_W3A_POSTED",None,original["tripId"],posted)
    outcome(r["conflict"],"CONFLICT","CONFLICT","IDEMPOTENCY_PAYLOAD_MISMATCH",None,False)
    require(r["lookupDenied"] is True and r["replayDenied"] is True,"current role authority")
    for a,b in (("beforeRecovery","afterRecovery"),("revokedBefore","revokedAfter"),("peerBefore","peerAfter")):
        digest(r[a],r[b])
    require(r["peerBefore"]==peer,"recovery peer drift")
    verify_recovery_checkpoints(receipt,r)
    require(total==720 and price_cells==51 and len(ids)==18,"literal completeness")
    return total,price_cells,ids


def main():
    p=argparse.ArgumentParser();p.add_argument("--source",required=True);args=p.parse_args()
    checkout,run,attempt=(os.environ[k] for k in ("GITHUB_SHA","GITHUB_RUN_ID","GITHUB_RUN_ATTEMPT"))
    paths=sorted(Path("tests/FmcgDms.Api.Tests/bin/Release").glob("**/TestResults/LAB-E02/b01e4-ordinary-sale-safety-tenant-*.json"))
    require(len(paths)==2,"exactly two sale safety receipts required")
    receipts=[json.loads(p.read_text(encoding="utf-8-sig"),parse_float=Decimal) for p in paths]
    require(Counter(x["tenant"] for x in receipts)==Counter(TENANTS)
            and len({x["fixtureNonce"] for x in receipts})==2,"tenant/nonce inventory")
    results=[verify(x,args.source,checkout,run,attempt) for x in receipts]
    require(sum(x[0] for x in results)==1440 and sum(x[1] for x in results)==102
            and len(results[0][2]|results[1][2])==36
            and len({x["recovery"]["source"] for x in receipts})==2,"two-tenant completeness")
    print("B01E.4 ordinary sale: 34 denials, 4 rollback boundaries, 2 service recoveries; 1440 SQL cells + 102 price facts. NOT admission.")


if __name__=="__main__":
    main()
