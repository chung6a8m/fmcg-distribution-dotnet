"""Fail-closed review of real W3C browser receipts and independently read SQL rows."""
import json
import os
from uuid import UUID
from pathlib import Path
from xml.etree import ElementTree

def check(ok, message):
    if not ok:
        raise SystemExit("W3C raw gate: " + message)

def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))

def sql_id(value):
    return str(UUID(value)) if value is not None else None

def index(rows, key, expected):
    result = {key(row): row for row in rows}
    check(len(result) == len(rows) == len(expected) and set(result) == set(expected), "inventory " + str(expected))
    return result

def verify_tab_witness(record, resolve, tenant, run_id, trip, offer, case):
    # Preserve the original per-tab HTTP requirement, strengthened to actual
    # allowlisted, completed-response scope. A header-only 200 is insufficient.
    actors = {"cashier-first": "app03-cashier", "cashier-second": "app03-cashier",
              "cashier-resume": "app03-cashier", "REPORT": "app05-assignee",
              "PROPOSE_RECOUNT": "w3c-product-maker", "APPROVE_RECOUNT": "w3c-product-checker"}
    def captured(raw, tab, endpoint, predicate):
        return any(x["tab"] == tab and x["endpoint"] == endpoint and x["status"] == 200
                   and x.get("bodyState") == "captured" and x.get("failure") is None
                   and isinstance(x.get("body"), dict) and predicate(x["body"]) for x in raw["reads"])
    def offer_scope(body):
        return body.get("tripId") == trip and body.get("pendingOfferId") == offer and body.get("pendingOfferAmount") == 40000
    for raw, tab in [(record, "cashier-first"), (record, "cashier-second"), (resolve, "cashier-resume"),
                     *[(resolve, k) for k in ("REPORT", "PROPOSE_RECOUNT", "APPROVE_RECOUNT")]]:
        cashier = tab.startswith("cashier-")
        check(captured(raw, tab, "session", lambda b: b.get("tenantId") == tenant
                       and b.get("actorId") == actors[tab] and b.get("sessionId") == run_id
                       and (b.get("cashier") is True if cashier else b.get("caseWork") is True)),
              "scoped browser session " + tab)
        if cashier:
            check(captured(raw, tab, "queue", lambda b: isinstance(b.get("matches"), list)
                           and len(b["matches"]) == 1 and offer_scope(b["matches"][0])), "scoped browser queue " + tab)
            check(captured(raw, tab, "report", lambda b: offer_scope(b)
                           and (b.get("caseId") == case if tab == "cashier-resume"
                                else b.get("caseId") is None and b.get("canAccept") is True
                                and b.get("cashDiscrepancyEnabled") is True and b.get("assigneePresent") is True)),
                  "scoped browser report " + tab)
        else:
            flag = {"REPORT": "canReport", "PROPOSE_RECOUNT": "canPropose", "APPROVE_RECOUNT": "canApprove"}[tab]
            check(captured(raw, tab, "work", lambda b: isinstance(b.get("matches"), list)
                           and len([m for m in b["matches"] if m.get("caseId") == case and m.get("tripId") == trip
                                    and m.get("offerId") == offer and m.get(flag) is True]) == 1),
                  "scoped browser case work " + tab)
    for raw, checkpoints in [(record, {("cashier-first", "ready"), ("cashier-second", "ready")}),
                             (resolve, {("cashier-resume", "resumed"), ("cashier-resume", "approved")})]:
        dom = index(raw.get("dom", []), lambda x: (x["tab"], x["checkpoint"]), checkpoints)
        for (_, phase), row in dom.items():
            check(row.get("passed") is True and "error" not in row and row.get("regionCount") == 1
                  and row.get("roleMatches") == 1 and row.get("reportVisible") is True and row.get("loading") is False,
                  "committed trip UI " + phase)
            selects = row.get("selects", [])
            check(len(selects) == 1 and selects[0].get("targetCount") == 1 and selects[0].get("selectedValue") == trip
                  and selects[0].get("optionValues", []).count(trip) == 1, "native selected trip " + phase)
            if phase == "ready":
                check(row.get("offerVisible") is True and row.get("countEnabled") is True
                      and selects[0].get("disabled") is False, "count-ready UI")
            elif phase == "approved":
                check(row.get("caseVisible") is True and row.get("recountEnabled") is True
                      and selects[0].get("disabled") is False, "approved recount UI")
            else:
                check(row.get("caseVisible") is True and row.get("recoveryVisible") is True, "resumed original UI")


def main(root=Path("TestResults/b01e3-w3c")):
    files = list(root.glob("*/w3c-review.json"))
    check(len(files) == 1, "one current owned report required")
    path = files[0]
    d = read(path)
    check(d["schema"] == "B01E3_W3C_PRODUCT_V1" and d["status"] == "COMPLETE" and d["removed"], "completion and cleanup")
    for key, env in [("source","GITHUB_SHA"),("sourceHeadSha","APP03_SOURCE_HEAD_SHA"),("workflowRunId","GITHUB_RUN_ID"),("workflowAttempt","GITHUB_RUN_ATTEMPT")]:
        check(str(d[key]) == os.environ[env], "identity " + key)
    check(d["runId"] == path.parent.name, "owned report directory")
    tenants = {"tenant-a","tenant-b"}
    phases = {"record","resolve"}
    browsers = index(d["browsers"],lambda b:(b["tenant"],b["phase"]),{(t,p) for t in tenants for p in phases})
    names = {p+"-"+t for t in tenants for p in phases}
    check({p.stem for p in path.parent.glob("record-*.json")} | {p.stem for p in path.parent.glob("resolve-*.json")} == names, "standalone receipt inventory")
    check({p.parent.name for p in path.parent.glob("*/junit.xml")} == names, "JUnit inventory")
    sql = index(d["sql"],lambda s:(s["tenant"],s["phase"]),{(t,p) for t in tenants for p in ("before","recorded","resumed","resolved")})
    offers = index(d["offers"],lambda o:o["tenant"],tenants)
    reads = index(d["cashierReads"],lambda r:(r["tenant"],r["kind"]),{(t,k) for t in tenants for k in ("identity","queue","report")})
    check(len(d["processes"]) == len(d["stops"]) == len(d["databases"]) == 4, "four real host stages")
    check([p["action"] for p in d["processes"]] == ["Start","Resume","Resume","Resume"], "host stage order")
    check([p["qualified"] for p in d["processes"]] == [False,True,True,True], "ordinary profile qualification")
    check(len({p[k] for p in d["processes"] for k in ("apiPid","vitePid")}) == 8 and all(p[k]>0 for p in d["processes"] for k in ("apiPid","vitePid")), "distinct process PIDs")
    check(all(p["apiPid"]==s["apiPid"] and p["vitePid"]==s["vitePid"] for p,s in zip(d["processes"],d["stops"])), "Stop process linkage")
    check(all(s["apiExited"] and s["viteExited"] for s in d["stops"]), "actual Stop")
    check(all(x == d["databases"][0] for x in d["databases"]), "database identity stable")
    dbs = index(d["databases"][0],lambda x:x["boundTenant"],tenants)
    check(len({x["databaseId"] for x in dbs.values()}) == 2 and all(x["owner"] == x["nonce"] == d["runId"] for x in dbs.values()),"physical two-tenant ownership")
    denied = index(d["denials"],lambda x:(x["tenant"],x["role"]),{(t,r) for t in tenants for r in ("CASHIER","ASSIGNEE","MAKER","CHECKER")})
    check(all(x["status"] == 401 for x in denied.values()),"old host tokens rejected")
    peers = index(d["peers"],lambda x:(x["tenant"],x["phase"]),{(t,p) for t in tenants for p in phases})
    unchanged_tables={"StockPool","StockRight","BQuota","PhysicalStockOpening","PhysicalStockBalance","PhysicalStockMovement","TripManifest","TripManifestLine","F03Lot","F03LotHold","F03LotLoad","F03LotIssue","SaleDelivery","DeliveryStockIssue","ReceivableOpenItem","CashReceipt","ReceiptAllocation","D2ShipToBinding","VerifiedCashEvidence","CashHandoverOffer"}
    tables=unchanged_tables | {"BusinessSource","BusinessSourceLine","BusinessCommand","LedgerEffect","CashHandoverAcceptance","CashierCountEvidence","B01E3CashDiscrepancy","B01E3CashDiscrepancyAction","B01E3CashDiscrepancyRecount"}
    for (tenant,phase),x in peers.items():
        check(x["before"] == x["after"],"peer unchanged")
        check(len(x["before"])==len(tables) and {row["table"] for row in x["before"]}==tables
              and all(row["tenant"] in tenants-{tenant} and len(row["sha256"])==64 and row["rows"]>=0 for row in x["before"]),"complete peer evidence")
    for t in tenants:
        offer = offers[t]
        offer_id = offer["response"]["sourceId"]
        trip = offer["trip"]
        check(offer["request"]["offeredAmount"] == 40000 and offer["request"]["tripId"] == trip and offer["response"]["status"] == "APPLIED" and offer["response"]["outcomeCode"] == "CASH_HANDOVER_OFFERED" and offer["response"]["replayed"] is False, "actual custody offer")
        ident,queue,report=[reads[t,k] for k in ("identity","queue","report")]
        check(all(x["status"]==200 and x["failureType"] is None and x["trip"]==trip and x["offer"]==offer_id for x in (ident,queue,report)),"signed cashier preflight responses")
        i=ident["body"]
        check(i["tenantId"]==t and i["actorId"]=="app03-cashier" and i["sessionId"]==d["runId"] and "cashier" in i["roles"],"signed cashier identity")
        matches=[x for x in queue["body"] if x["tripId"]==trip]
        check(len(matches)==1 and matches[0]["pendingOfferId"]==offer_id and matches[0]["pendingOfferAmount"]==40000,"assigned queue offer")
        q=report["body"]
        check(q["tripId"]==trip and q["pendingOfferId"]==offer_id and q["pendingOfferAmount"]==40000 and q["canAccept"] is True and q["cashDiscrepancyEnabled"] is True and "app05-assignee" in q["cashDiscrepancyAssignees"],"count-enabled report")
        for p in phases:
            row = browsers[t,p]
            name = p+"-"+t
            check(read(path.parent/(name+".json")) == row and row["status"] == "PASS", "standalone browser "+name)
            check(row["runId"] == d["runId"] and row["trip"] == trip and row["offer"] == offer_id, "browser scope "+name)
            cases=ElementTree.parse(path.parent/name/"junit.xml").findall(".//testcase")
            check(len(cases)==1 and cases[0].get("name") == "W3C ordinary cashier and independent case-work through persistent DEV" and not any(cases[0].find(tag) is not None for tag in ("failure","error","skipped")), "real Chromium JUnit "+name)
        r,z = browsers[t,"record"],browsers[t,"resolve"]
        for raw,tab,endpoints in [(r,"cashier-first",("session","queue","report")),(r,"cashier-second",("session","queue","report")),(z,"cashier-resume",("session","queue","report"))]+[(z,k,("session","work")) for k in ("REPORT","PROPOSE_RECOUNT","APPROVE_RECOUNT")]:
            check(all(any(x["tab"]==tab and x["endpoint"]==endpoint and x["status"]==200 for x in raw["reads"]) for endpoint in endpoints),"browser real scoped GETs "+tab)
        body=json.loads(r["requestJson"])
        check(r["posts"]==2 and r["lookups"]==0 and r["secondTab"] and r["requestJson"]==r["replayJson"],"lost ACK and exact second-tab replay")
        check(z["posts"]==0 and z["lookups"]==1 and r["caseId"]==z["caseId"] and r["requestJson"]==z["requestJson"],"Stop/Resume original")
        case=r["caseId"]
        verify_tab_witness(r, z, t, d["runId"], trip, offer_id, case)
        check(body["offerId"]==offer_id and body["tripId"]==trip and body["expectedOfferedAmount"]==40000 and body["countedAmount"]==(0 if t=="tenant-a" else 41000) and body["counted"] is True and body["assignee"]=="app05-assignee","actual original count")
        for outcome,replayed in ((r["outcome"],False),(r["replay"],True),(z["lookup"],True)):
            check(outcome["status"]=="APPLIED" and outcome["sourceId"]==case and outcome["outcomeCode"]=="CASH_HANDOVER_DISCREPANCY_RECORDED" and outcome["replayed"] is replayed,"original result")
        b,c,s,f=[sql[t,p] for p in ("before","recorded","resumed","resolved")]
        check(all(x["trip"]==trip for x in (b,c,s,f)),"SQL trip")
        check(b["cases"]==b["actions"]==b["recounts"]==b["effects"]==[], "initial CASE inventory")
        check(len(c["cases"])==1 and c["cases"]==s["cases"]==f["cases"] and c["actions"]==s["actions"]==c["recounts"]==s["recounts"]==c["effects"]==s["effects"]==[],"immutable original across restart")
        original=c["cases"][0]
        check(sql_id(original["CaseId"])==case and sql_id(original["OfferId"])==offer_id and original["CommandId"]==body["commandId"] and original["OfferedAmount"]==40000 and original["CountedAmount"]==body["countedAmount"] and original["EvidenceRef"]==body["evidenceRef"] and original["Assignee"]==body["assignee"] and original["CountedBy"]=="app03-cashier" and original["CountedBy"]==body["producerId"] and original["postingLines"]==0, "SQL original lineage")
        check(original["TenantId"]==t and sql_id(original["TripId"])==trip and original["SourceKind"]=="CASH_HANDOVER_DISCREPANCY" and original["SourceNumber"]==body["sourceNumber"] and original["SourceActor"]==body["producerId"] and original["OutcomeCode"]=="CASH_HANDOVER_DISCREPANCY_RECORDED","original business source lineage")
        inventories=[index(x["unchanged"],lambda row:row["table"],unchanged_tables) for x in (b,c,s,f)]
        check(all(inv==inventories[0] for inv in inventories),"unchanged stock/quota/AR/receipt/offer row images")
        check(all(row["tenant"]==t and len(row["sha256"])==64 and row["rows"]>=0 for row in inventories[0].values()),"target invariant scope")
        check(b["financial"]==c["financial"]==s["financial"],"nonposting CASE/replay/resume")
        before=b["financial"]
        check(before["custody"]==40000 and before["fund"]==0 and before["acceptance"]==0 and before["verifiedCounts"]==0 and before["receipts"]==1,"literal opening")
        check(len(z["actions"])==len(f["actions"])==3 and len(f["recounts"])==1,"forward events")
        parent=None
        for raw,event,kind,actor in zip(z["actions"],f["actions"],("REPORT","PROPOSE_RECOUNT","APPROVE_RECOUNT"),("app05-assignee","w3c-product-maker","w3c-product-checker")):
            q,o=raw["request"],raw["response"]
            check(q["kind"]==kind==event["Kind"] and o["status"]=="APPLIED" and o["replayed"] is False and o["actionId"]==sql_id(event["ActionId"]) and q["commandId"]==sql_id(event["CommandId"]) and q["caseId"]==sql_id(event["CaseId"])==case and q["parentId"]==sql_id(event["ParentId"])==parent and q["reason"]==event["Reason"] and q["evidenceRef"]==event["EvidenceRef"] and event["ActorId"]==actor,"independent ordered work")
            parent=o["actionId"]
        q,o=z["recount"]["request"],z["recount"]["response"]
        count=40000 if t=="tenant-a" else 39999
        proof=f["recounts"][0]
        exact=t=="tenant-a"
        code="CASH_HANDOVER_ACCEPTED" if exact else "CASH_HANDOVER_RECOUNT_MISMATCH_RECORDED"
        check(q["caseId"]==sql_id(proof["CaseId"])==case and q["offerId"]==sql_id(proof["OfferId"])==offer_id and q["approvalId"]==sql_id(proof["ApprovalId"])==parent and q["commandId"]==proof["CommandId"] and q["countedAmount"]==proof["CountedAmount"]==count and q["expectedOfferedAmount"]==proof["OfferedAmount"]==40000 and q["evidenceRef"]==proof["EvidenceRef"] and q["counted"] is True and q["producerId"]==proof["CountedBy"]=="app03-cashier" and o["sourceId"]==sql_id(proof["SourceId"]) and o["outcomeCode"]==proof["OutcomeCode"]==code and o["replayed"] is False,"actual recount and raw lineage")
        check(o["status"]=="APPLIED" and proof["TenantId"]==t and sql_id(proof["TripId"])==trip and proof["SourceNumber"]==q["sourceNumber"] and proof["SourceActor"]==q["producerId"] and proof["SourceKind"]==("CASH_HANDOVER_ACCEPT" if exact else "CASH_HANDOVER_RECOUNT_MISMATCH"),"recount business source lineage")
        expected=dict(before)
        if exact:
            expected.update(custody=0,fund=40000,ledgerRows=before["ledgerRows"]+2,acceptance=1,verifiedCounts=1)
            check(proof["AcceptedAmount"]==40000 and proof["AcceptanceEvidence"]==proof["VerifiedCountRef"] and proof["postingLines"]==1 and proof["VerificationStatus"]=="VERIFIED" and proof["VerifiedAmount"]==40000 and proof["VerifiedBy"]=="app03-cashier","exact verified count")
            check([(x["LedgerKind"],x["AmountDelta"],x["QuantityDelta"]) for x in f["effects"]]==[("CUSTODY",-40000,0),("FUND",40000,0)] and all(sql_id(x["SourceId"])==o["sourceId"] for x in f["effects"]),"exact two source-bound effects")
        else:
            check(proof["AcceptedAmount"] is None and proof["VerifiedCountRef"] is None and proof["postingLines"]==0 and proof["VerificationStatus"] is None and f["effects"]==[],"mismatch nonposting")
        check(f["financial"]==expected,"exact final financial and unchanged stock/AR "+t)
    print("W3C: 4 real Chromium receipts, 8 physical SQL snapshots, independent disposition, exact/mismatch recount, original recovery and 8 stale-token denials verified.")

if __name__ == "__main__":
    main()
