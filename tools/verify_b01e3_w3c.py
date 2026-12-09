"""Fail-closed review of real W3C browser receipts and independently read SQL rows."""
import json
import os
from pathlib import Path
from xml.etree import ElementTree

def check(ok, message):
    if not ok:
        raise SystemExit("W3C raw gate: " + message)

def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))

def index(rows, key, expected):
    result = {key(row): row for row in rows}
    check(len(result) == len(rows) == len(expected) and set(result) == set(expected), "inventory " + str(expected))
    return result

def main():
    files = list(Path("TestResults/b01e3-w3c").glob("*/w3c-review.json"))
    check(len(files) == 1, "one current owned report required")
    path = files[0]
    d = read(path)
    check(d["schema"] == "B01E3_W3C_PRODUCT_V1" and d["status"] == "COMPLETE" and d["removed"], "completion and cleanup")
    for key, env in [("source","GITHUB_SHA"),("sourceHeadSha","APP03_SOURCE_HEAD_SHA"),("workflowRunId","GITHUB_RUN_ID"),("workflowAttempt","GITHUB_RUN_ATTEMPT")]:
        check(str(d[key]) == os.environ[env], "identity " + key)
    tenants = {"tenant-a","tenant-b"}
    phases = {"record","resolve"}
    browsers = index(d["browsers"],lambda b:(b["tenant"],b["phase"]),{(t,p) for t in tenants for p in phases})
    sql = index(d["sql"],lambda s:(s["tenant"],s["phase"]),{(t,p) for t in tenants for p in ("before","recorded","resumed","resolved")})
    offers = index(d["offers"],lambda o:o["tenant"],tenants)
    check(len(d["processes"]) == len(d["stops"]) == len(d["databases"]) == 4, "four real host stages")
    check([p["action"] for p in d["processes"]] == ["Start","Resume","Resume","Resume"], "host stage order")
    check([p["qualified"] for p in d["processes"]] == [False,True,True,True], "ordinary profile qualification")
    check(len({p["apiPid"] for p in d["processes"]}) == len({p["vitePid"] for p in d["processes"]}) == 4, "distinct process PIDs")
    check(all(s["apiExited"] and s["viteExited"] for s in d["stops"]), "actual Stop")
    check(all(x == d["databases"][0] for x in d["databases"]), "database identity stable")
    dbs = index(d["databases"][0],lambda x:x["boundTenant"],tenants)
    check(len({x["databaseId"] for x in dbs.values()}) == 2 and all(x["owner"] == x["nonce"] == d["runId"] for x in dbs.values()),"physical two-tenant ownership")
    denied = index(d["denials"],lambda x:(x["tenant"],x["role"]),{(t,r) for t in tenants for r in ("CASHIER","ASSIGNEE","MAKER","CHECKER")})
    check(all(x["status"] == 401 for x in denied.values()),"old host tokens rejected")
    peers = index(d["peers"],lambda x:(x["tenant"],x["phase"]),{(t,p) for t in tenants for p in phases})
    check(all(x["before"] and x["before"] == x["after"] and all(row["tenant"] != x["tenant"] for row in x["before"]) for x in peers.values()),"peer unchanged")
    for t in tenants:
        offer = offers[t]
        offer_id = offer["response"]["sourceId"]
        trip = offer["trip"]
        check(offer["request"]["offeredAmount"] == 40000 and offer["response"]["status"] == "APPLIED", "actual custody offer")
        for p in phases:
            row = browsers[t,p]
            name = p+"-"+t
            check(read(path.parent/(name+".json")) == row and row["status"] == "PASS", "standalone browser "+name)
            check(row["runId"] == d["runId"] and row["trip"] == trip and row["offer"] == offer_id, "browser scope "+name)
            cases=ElementTree.parse(path.parent/name/"junit.xml").findall(".//testcase")
            check(len(cases)==1 and not any(cases[0].find(tag) is not None for tag in ("failure","error","skipped")), "real Chromium JUnit "+name)
        r,z = browsers[t,"record"],browsers[t,"resolve"]
        body=json.loads(r["requestJson"])
        check(r["posts"]==2 and r["lookups"]==0 and r["secondTab"] and r["requestJson"]==r["replayJson"],"lost ACK and exact second-tab replay")
        check(z["posts"]==0 and z["lookups"]==1 and r["caseId"]==z["caseId"] and r["requestJson"]==z["requestJson"],"Stop/Resume original")
        case=r["caseId"]
        check(body["offerId"]==offer_id and body["tripId"]==trip and body["expectedOfferedAmount"]==40000 and body["countedAmount"]==(0 if t=="tenant-a" else 41000) and body["counted"] is True and body["assignee"]=="app05-assignee","actual original count")
        for outcome,replayed in ((r["outcome"],False),(r["replay"],True),(z["lookup"],True)):
            check(outcome["status"]=="APPLIED" and outcome["sourceId"]==case and outcome["outcomeCode"]=="CASH_HANDOVER_DISCREPANCY_RECORDED" and outcome["replayed"] is replayed,"original result")
        b,c,s,f=[sql[t,p] for p in ("before","recorded","resumed","resolved")]
        check(all(x["trip"]==trip for x in (b,c,s,f)),"SQL trip")
        check(b["cases"]==b["actions"]==b["recounts"]==b["effects"]==[], "initial CASE inventory")
        check(len(c["cases"])==1 and c["cases"]==s["cases"]==f["cases"] and c["actions"]==s["actions"]==c["recounts"]==s["recounts"]==c["effects"]==s["effects"]==[],"immutable original across restart")
        original=c["cases"][0]
        check(original["CaseId"]==case and original["OfferId"]==offer_id and original["CommandId"]==body["commandId"] and original["OfferedAmount"]==40000 and original["CountedAmount"]==body["countedAmount"] and original["EvidenceRef"]==body["evidenceRef"] and original["Assignee"]==body["assignee"] and original["postingLines"]==0, "SQL original lineage")
        check(b["financial"]==c["financial"]==s["financial"],"nonposting CASE/replay/resume")
        before=b["financial"]
        check(before["custody"]==40000 and before["fund"]==0 and before["acceptance"]==0 and before["verifiedCounts"]==0 and before["receipts"]==1,"literal opening")
        check(len(z["actions"])==len(f["actions"])==3 and len(f["recounts"])==1,"forward events")
        parent=None
        for raw,event,kind,actor in zip(z["actions"],f["actions"],("REPORT","PROPOSE_RECOUNT","APPROVE_RECOUNT"),("app05-assignee","w3c-product-maker","w3c-product-checker")):
            q,o=raw["request"],raw["response"]
            check(q["kind"]==kind==event["Kind"] and o["status"]=="APPLIED" and o["replayed"] is False and o["actionId"]==event["ActionId"] and q["commandId"]==event["CommandId"] and q["caseId"]==event["CaseId"]==case and q["parentId"]==event["ParentId"]==parent and q["reason"]==event["Reason"] and q["evidenceRef"]==event["EvidenceRef"] and event["ActorId"]==actor,"independent ordered work")
            parent=o["actionId"]
        q,o=z["recount"]["request"],z["recount"]["response"]
        count=40000 if t=="tenant-a" else 39999
        proof=f["recounts"][0]
        exact=t=="tenant-a"
        code="CASH_HANDOVER_ACCEPTED" if exact else "CASH_HANDOVER_RECOUNT_MISMATCH_RECORDED"
        check(q["caseId"]==proof["CaseId"]==case and q["offerId"]==proof["OfferId"]==offer_id and q["approvalId"]==proof["ApprovalId"]==parent and q["commandId"]==proof["CommandId"] and q["countedAmount"]==proof["CountedAmount"]==count and q["expectedOfferedAmount"]==proof["OfferedAmount"]==40000 and q["evidenceRef"]==proof["EvidenceRef"] and q["counted"] is True and o["sourceId"]==proof["SourceId"] and o["outcomeCode"]==proof["OutcomeCode"]==code and o["replayed"] is False,"actual recount and raw lineage")
        expected=dict(before)
        if exact:
            expected.update(custody=0,fund=40000,ledgerRows=before["ledgerRows"]+2,acceptance=1,verifiedCounts=1)
            check(proof["AcceptedAmount"]==40000 and proof["AcceptanceEvidence"]==proof["VerifiedCountRef"] and proof["postingLines"]==1,"exact verified count")
            check([(x["LedgerKind"],x["AmountDelta"],x["QuantityDelta"]) for x in f["effects"]]==[("CUSTODY",-40000,0),("FUND",40000,0)],"exact two effects")
        else:
            check(proof["AcceptedAmount"] is None and proof["VerifiedCountRef"] is None and proof["postingLines"]==0 and f["effects"]==[],"mismatch nonposting")
        check(f["financial"]==expected,"exact final financial and unchanged stock/AR "+t)
    print("W3C: 4 real Chromium receipts, 8 physical SQL snapshots, independent disposition, exact/mismatch recount, original recovery and 8 stale-token denials verified.")

if __name__ == "__main__":
    main()
