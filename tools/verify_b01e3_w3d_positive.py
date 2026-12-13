"""Independent raw acceptance gate for W3D positive journeys (synthetic DEV only)."""
import json
import os
import re
import hashlib
from pathlib import Path
from datetime import datetime, timezone
from decimal import Decimal
from uuid import UUID
from xml.etree import ElementTree
import verify_b01e3_w3b as w3b

TENANTS = ("tenant-a", "tenant-b")
FIRST = datetime(2026, 11, 23, 2, tzinfo=timezone.utc)
SECOND = datetime(2026, 11, 24, 2, tzinfo=timezone.utc)
EMPTY = UUID(int=0)


def check(ok, label):
    if not ok:
        raise SystemExit("W3D positive raw gate: " + label)


def eqid(a, b):
    return UUID(a) == UUID(b)


def one(rows, label):
    check(len(rows) == 1, label + " cardinality")
    return rows[0]


def at(rows, key, value):
    return one([r for r in rows if r.get(key) and eqid(r[key], value)], key)


def inst(s):
    return datetime.fromisoformat(s.replace("Z", "+00:00")).astimezone(timezone.utc)


def num(value):
    return Decimal(str(value))


def provenance(d, root, schema):
    check(d["schema"] == schema and d["status"] == "COMPLETE" and d["removed"] is True,
          "complete owned receipt")
    check(d["runId"] == root.name and len(root.name) == 32 and UUID(root.name).int != 0,
          "owned nonce path")
    for k, env in (("source","GITHUB_SHA"),("sourceHeadSha","APP03_SOURCE_HEAD_SHA"),
                   ("workflowRunId","GITHUB_RUN_ID"),("workflowAttempt","GITHUB_RUN_ATTEMPT")):
        check(str(d[k]) == os.environ[env], "source provenance " + k)


def stock(s, rows, expected_main, vehicle, expected_vehicle, allocated):
    m = at(rows["balances"], "StockLocationId", s["warehouse"])
    v = at(rows["balances"], "StockLocationId", vehicle)
    check((m["OnHandBaseQuantity"], m["OnHandCostAmount"]) == (expected_main, expected_main*12000),
          "MAIN physical")
    check((v["OnHandBaseQuantity"], v["OnHandCostAmount"]) == (expected_vehicle, expected_vehicle*12000),
          "vehicle physical")
    p = one(rows["pool"], "pool")
    check((p["OnHandBaseQuantity"],p["AllocatedBaseQuantity"]) == (expected_main,allocated), "pool conservation")


def right(rows, identity, trip, kind, expected):
    r=at(rows["rights"],"Id",identity)
    check(eqid(r["TripId"],trip) and r["RightKind"]==kind and
          tuple(r[k] for k in ("GrantedBaseQuantity","ConsumedBaseQuantity","ReleasedBaseQuantity"))==expected,
          "right source and conservation")


def cash_and_ledger(rows, expected_cost, expected_ar):
    check(len(rows["cash"])==len(rows["offer"])==len(rows["acceptance"])==1,"exact cash inventory")
    cash, offer, accept=(rows[k][0] for k in ("cash","offer","acceptance"))
    check(cash["ReceivedAmount"]==cash["AppliedAmount"]==offer["OfferedAmount"]==accept["AcceptedAmount"]==40000
          and eqid(accept["OfferId"],offer["Id"]), "offer acceptance and receipt")
    total=lambda kind: sum(x["AmountDelta"] for x in rows["ledger"] if x["LedgerKind"]==kind)
    check(total("CUSTODY")==0 and total("FUND")==40000 and total("COGS")==expected_cost and total("AR")==expected_ar,
          "ledger balances")


def d4(rows, delivery, values, reconciled):
    src=at(rows["d4Source"],"DeliveryId",delivery["Id"])
    rec=at(rows["d4Receipt"],"DeliveryId",delivery["Id"])
    post=at(rows["d4Posting"],"SourceLineId",delivery["BusinessSourceLineId"])
    check(eqid(src["SourceLineId"],delivery["BusinessSourceLineId"]) and eqid(rec["SourceLineId"],src["SourceLineId"])
          and eqid(post["ReceiptId"],rec["Id"]) and post["Kind"]=="BASE" and post["Mapping"]=="DELIVERY",
          "D4 source / receipt / posting keys")
    fields=("Quantity","Gross","Ar","Cost")
    check(all(tuple(r[k] for k in fields)==values for r in (src,rec,post)), "D4 literal source amounts")
    lines=[x for x in rows["d4Report"] if eqid(x["SourceLineId"],src["SourceLineId"])]
    if not reconciled:
        check(not lines,"posting is not reconciliation")
        return None
    line=one(lines,"report line")
    check(line["Status"]=="RECONCILED_OK" and eqid(line["DeliveryId"],delivery["Id"])
          and eqid(line["ReceiptId"],rec["Id"]) and eqid(line["PostingId"],post["Id"]), "D4 report lineage")
    check(all(line["Expected"+k]==line["Actual"+k]==v and line["Diff"+k]==0 for k,v in zip(fields,values)),
          "D4 report expected/actual/diff")
    return line


def closure(rows, trip, status, count):
    c=at(rows["closure"],"TripId",trip)
    check(c["Status"]==status and c["OpenWorkCount"]==count and at(rows["trips"],"Id",trip)["Status"]==status,
          "durable closure")
    return c


def metric(browser, name, unit, field, identity, expected):
    owner=browser["reads"]["owner"]
    check(owner["tenantId"]==browser["tenant"],"owner scope")
    bucket=one([m for m in owner["metrics"] if m["metric"]==name and m["unit"]==unit],"owner "+name)
    rows=[r for r in bucket["sources"] if r.get(field) and eqid(r[field],identity)]
    check(rows and all(isinstance(r["value"],str) for r in rows) and sum(num(r["value"]) for r in rows)==expected,
          "owner source "+name)


def browser_receipt(p, root, mode, run):
    b=p["browser"]
    path=root/p["phase"]/p["subject"]["tenant"]
    check(p["pass"] is True and b==json.loads((path/"browser.json").read_text(encoding="utf-8")) and
          b["status"]=="PASS" and b["runId"]==run and b["tenant"]==p["subject"]["tenant"]
          and b["phase"]==p["phase"] and b["mode"]==mode and eqid(b["trip"],p["subject"]["trip"]),
          "standalone browser identity")
    cases=ElementTree.parse(path/"junit.xml").findall(".//testcase")
    check(len(cases)==1 and "W3D positive persistent operational journey" in cases[0].get("name","")
          and not any(cases[0].find(k) is not None for k in ("failure","error","skipped")), "Chromium JUnit")
    check(all(x["httpStatus"]==200 for x in b["calls"]), "actual browser mutations")
    expected_roles={"day1-settle":["SOURCE","CASHIER","RECEIVER","ACCOUNTANT"],
                    "day1-close":["RECONCILER","OPS","OWNER"],
                    "day2-deliver":["OPS","RECEIVER","SOURCE","RECEIVER","ACCOUNTANT"],
                    "day2-close":["RECONCILER","OPS","OWNER"],"nextday-read":["OPS"]}
    check([x["role"] for x in b["identities"]]==expected_roles[p["phase"]],"actual role context inventory")
    actors={"SOURCE":"c1-dev-sales","RECEIVER":"f05-receiver" if b["tenant"]=="tenant-a" else "c1-dev-sales",
            "CASHIER":"app03-cashier","ACCOUNTANT":"app03-d4-accountant","RECONCILER":"app03-d4-reconciler",
            "OPS":"app05-tenant-ops","OWNER":"app03-owner"}
    capability={"SOURCE":"sales","RECEIVER":"warehouse","CASHIER":"cashier","ACCOUNTANT":"accountant",
                "RECONCILER":"reconciler","OPS":"tripClose","OWNER":"owner"}
    routes={"SOURCE":"/work/delivery" if p["phase"]=="day2-deliver" else "/work/settlement",
            "RECEIVER":"/work/settlement","CASHIER":"/work/settlement","ACCOUNTANT":"/work/finance",
            "RECONCILER":"/work/finance","OPS":"/work/trip-close","OWNER":"/work/owner"}
    for x in b["identities"]:
        check(x["actorId"]==actors[x["role"]] and x["tenantId"]==b["tenant"] and x["sessionId"]==run
              and x["businessDate"]==("2026-11-24" if p["phase"].startswith("day2") or p["phase"]=="nextday-read" else "2026-11-23")
              and x["permissions"][capability[x["role"]]] is True
              and (x["route"]==routes[x["role"]] or (p["phase"]=="day2-deliver" and x["role"]=="RECEIVER" and x["route"]=="/work/load")),
              "live role scope")
    if p["phase"]=="day2-deliver":
        check([x["route"] for x in b["identities"] if x["role"]=="RECEIVER"]==["/work/load","/work/settlement"],"successor warehouse routes")
    check(p["peerBefore"]==p["peerAfter"], "peer raw SQL unchanged")
    return b


def call(b, suffix):
    return one([x for x in b["calls"] if x["path"].endswith(suffix)], "browser "+suffix)


REPLAY_TABLES = {
    "BusinessCommand","BusinessSource","BusinessSourceLine","LedgerEffect","Trip",
    "D3TripUnload","D3TripUnloadLine","D3BQuotaRelease","App05TripClosure",
    "App05TripCloseRejection","PhysicalStockBalance","StockRight","App03LotUnload",
    "d4accounting.Receipt","d4accounting.Posting","d4accounting.Journal",
    "d4app.AccountingReport","d4app.AccountingReportLine","d4app.AccountingCase","d4app.AccountingCorrection"
}


def verify_boundary_replay(p, b, mixed):
    phase = p["phase"]
    inventory = {
        "day1-settle": [("unload", ["replay"])],
        "day1-close": ([("follow-ups", ["replay","conflict","wrong-role","peer-tenant"])] if mixed else []) + [("close", ["replay"])],
        "day2-deliver": [(k, ["replay","conflict","wrong-role","peer-tenant"]) for k in
                         ("assign-successor","transfer-held","open-a-vehicle","load","deliver")] + [("unload", ["replay"])],
        "day2-close": [("close", ["replay"])],
        "nextday-read": []
    }[phase]
    expected = [(call(b, "/"+suffix)["path"], kind) for suffix, kinds in inventory for kind in kinds]
    check([(x["path"], x["kind"]) for x in b["recoveries"]] == expected, "exact phase recovery inventory")
    proof = p["replayProof"]
    if phase == "nextday-read":
        check(proof is None, "read-only phase has no replay")
        return
    close = phase.endswith("-close")
    original = call(b, "/close" if close else "/unload")
    replay = one([x for x in b["recoveries"] if x["path"] == original["path"]], "boundary browser replay")
    expected_outcome = original["response"] if close else dict(original["response"], replayed=True)
    role = "OPS" if close else "RECEIVER"
    check(original["httpStatus"] == 200 and (close or original["response"]["replayed"] is False)
          and replay["role"] == role and replay["httpStatus"] == 200
          and replay["request"] == original["request"] and replay["response"] == expected_outcome,
          "original browser replay outcome")
    check(proof["tenant"] == b["tenant"] and proof["phase"] == phase and proof["role"] == role
          and proof["path"] == original["path"] and proof["request"] == original["request"]
          and proof["httpStatus"] == 200 and proof["response"] == expected_outcome,
          "independent original replay envelope/outcome")
    before = proof["before"]
    check(len(before) == len(TENANTS)*len(REPLAY_TABLES)
          and {(r["tenant"], r["table"]) for r in before} == {(t,n) for t in TENANTS for n in REPLAY_TABLES}
          and all(type(r["rows"]) is int and r["rows"] >= 0
                  and re.fullmatch("[0-9A-Fa-f]{64}", r["sha256"]) for r in before)
          and before == proof["after"], "boundary replay protected SQL")


TRANSFER_TABLES = REPLAY_TABLES | {
    "App05ASuccessorCommand","App05ASuccessor","App05AHeldTransfer","App05AHeldTransferLot",
    "App05AHeldExecution","AReservation","F03Lot","F03LotHold","F03LotLoad","F03LotIssue",
    "TripManifest","TripManifestLine","StockPool","PhysicalStockMovement","CashReceipt",
    "CashHandoverOffer","CashHandoverAcceptance","ReceivableOpenItem","SaleDelivery"
}


def transfer_index(rows):
    keyed = {(r["tenant"],r["table"]):(r["rows"],r["sha256"]) for r in rows}
    check(len(rows)==len(keyed)==len(TENANTS)*len(TRANSFER_TABLES)
          and set(keyed)=={(t,n) for t in TENANTS for n in TRANSFER_TABLES}
          and all(type(n) is int and n>=0 and re.fullmatch("[0-9A-Fa-f]{64}",h) for n,h in keyed.values()),
          "downstream exact protected table inventory")
    return keyed


def verify_transfer_proof(p, b):
    proof=p["transferProof"]
    if p["phase"]!="day2-deliver":
        check(proof is None,"transfer proof only on mixed successor")
        return
    check(isinstance(proof,dict),"missing mixed successor transfer proof")
    original=call(b,"/transfer-held")
    req=original["request"]
    check(proof["tenant"]==b["tenant"] and proof["actor"]=="app05-tenant-ops"
          and eqid(proof["origin"],b["trip"]) and eqid(proof["destination"],b["nextTrip"])
          and proof["path"]==original["path"] and proof["request"]==req,
          "transfer fault scope and exact original envelope")
    check(proof["faultStatus"]==500 and proof["expectedFaultSqlNumber"]==51926,
          "controlled transfer precommit fault HTTP")
    witness = proof.get("faultWitness")
    command = UUID(req["commandId"])
    check(isinstance(witness, dict) and witness.get("kind") == "OWNED_SQL_SEQUENCE_TRIGGER_V1"
          and witness.get("runId") == b["runId"] and witness.get("tenant") == b["tenant"]
          and witness.get("actor") == "app05-tenant-ops" and witness.get("commandId") == str(command)
          and witness.get("sequence") == "dbo.W3DTransferFault_" + command.hex
          and witness.get("trigger") == "dbo.TR_W3DTransferFault_" + command.hex
          and type(witness.get("triggerPresent")) is int and witness["triggerPresent"] == 1
          and "beforeValue" in witness and witness["beforeValue"] is None
          and type(witness.get("afterValue")) is int and witness["afterValue"] == 1
          and witness.get("removed") is True, "observed exact precommit trigger firing and cleanup")
    before=transfer_index(proof["before"])
    check(before==transfer_index(proof["rolledBack"]) and proof["sqlBefore"]==proof["sqlRollback"],
          "transfer precommit rollback SQL")
    gate="APP02:EVENT:"+hashlib.sha256((b["tenant"]+"\x00APP05:app05-tenant-ops\x00"+UUID(req["commandId"]).hex).encode()).hexdigest().upper()
    waiters=proof["waiters"]
    check(proof["gate"]==gate and type(proof["holderSpid"]) is int and proof["holderSpid"]>0
          and len(waiters)==len(set(waiters))==2 and proof["holderSpid"] not in waiters
          and all(type(x) is int and x>0 for x in waiters),"directed concurrent SQL waiters")
    race=proof["race"]
    check(race==b["extras"]["transferRace"] and race["path"]==original["path"] and race["request"]==req
          and race["receipts"]==[dict(httpStatus=200,response=original["response"])]*2,
          "two original same-ID committed race responses")
    check(b["extras"]["transferLostAckRecovered"] is True and len(b["extras"]["transferHistory"])==1,
          "browser lost ACK and original recovery")
    h=b["extras"]["transferHistory"][0]
    check(h["kind"]=="A_TRANSFER_HELD" and h["status"]=="APPLIED"
          and eqid(h["tripId"],b["trip"]) and eqid(h["sourceId"],b["aLine"])
          and eqid(h["commandId"],req["commandId"]),"durable original history")
    committed=transfer_index(proof["committed"])
    t=b["tenant"]
    check(all(before[k]==committed[k] for k in before if k[0]!=t),"transfer race peer unchanged")
    changed={"App05ASuccessorCommand","App05AHeldTransfer","App05AHeldTransferLot"}
    for table in changed:
        check(committed[t,table][0]==before[t,table][0]+1,"one race effect "+table)
    check(all(before[k]==committed[k] for k in before if k[0]==t and k[1] not in changed),
          "transfer race no unrelated effects")
    a,z=proof["sqlBefore"],proof["sqlCommitted"]
    check(len(a["successorCommands"])==1 and len(z["successorCommands"])==2 and not a["transfer"] and not a["transferLots"]
          and len(z["transfer"])==len(z["transferLots"])==1 and not z["execution"],"exact committed pending transfer inventory")
    for field in ("confirm","closure","deliveries","ledger","pool","balances","rights","binding"):
        check(a[field]==z[field],"transfer race protected "+field)
    row=z["transfer"][0]; lot=z["transferLots"][0]
    rid=original["response"]["successorRightId"]
    check(eqid(row["SuccessorRightId"],rid) and eqid(lot["SuccessorRightId"],rid)
          and eqid(row["OriginalRightId"],b["aRight"]) and eqid(lot["OriginalRightId"],b["aRight"])
          and row["Returned"]==lot["Returned"]==3 and row["NeverLoaded"]==lot["NeverLoaded"]==0,
          "single source-bound transfer and lot")
    check(z["transfer"]==p["after"]["transfer"] and z["transferLots"]==p["after"]["transferLots"]
          and z["successorCommands"]==p["after"]["successorCommands"],
          "transfer and original journal immutable through successor delivery")
    check(proof["revoked"]==proof["restored"]==1 and proof["denied"]==403
          and committed==transfer_index(proof["afterRevoked"]) and z==proof["sqlAfterRevoked"],
          "live destination revocation after committed lost ACK")


def verify_downstream_roles(p, b):
    phase=p["phase"]
    expected={
        "day1-settle":[("accept","app03-cashier","cashier"),("post","app03-d4-accountant","accountant")],
        "day1-close":[("reconcile","app03-d4-reconciler","reconciler")],
        "nextday-read":[],
        "day2-deliver":[("load","f05-receiver" if b["tenant"]=="tenant-a" else "c1-dev-sales","warehouse"),
                        ("deliver","c1-dev-sales","sales"),("post","app03-d4-accountant","accountant")],
        "day2-close":[("reconcile","app03-d4-reconciler","reconciler")]
    }[phase]
    proofs=p["liveRevocations"]
    check(len(proofs)==len(expected),"exact current-role revocation inventory")
    for proof,(suffix,actor,role) in zip(proofs,expected):
        original=call(b,"/"+suffix)
        check(proof["tenant"]==b["tenant"] and proof["phase"]==phase and proof["actor"]==actor
              and proof["role"]==role and proof["path"]==original["path"] and proof["request"]==original["request"],
              "current-role revocation original envelope")
        check(proof["revoked"]==proof["restored"]==1 and proof["denied"]==403
              and transfer_index(proof["before"])==transfer_index(proof["after"])
              and proof["sqlBefore"]==proof["sqlAfter"],"current-role denial no effects")


def recovery_matrix(b, suffix, changed, expected_code):
    original=call(b,suffix)
    rs=[x for x in b["recoveries"] if x["path"]==original["path"]]
    check([r["kind"] for r in rs]==["replay","conflict","wrong-role","peer-tenant"],"recovery matrix "+suffix)
    check([r["httpStatus"] for r in rs]==[200,409,403,403],"recovery status "+suffix)
    check([r["role"] for r in rs]==["OPS","OPS","RECEIVER","PEER_OPS"],"recovery role "+suffix)
    check(rs[0]["request"]==rs[2]["request"]==rs[3]["request"]==original["request"] and
          rs[0]["response"]==original["response"],"original request/response replay "+suffix)
    check(rs[1]["request"]==dict(original["request"],**changed) and rs[1]["response"]["code"]==expected_code,
          "changed payload rejected "+suffix)
    return original


def operational_recovery(b, suffix, role, changed):
    original=call(b,suffix)
    rs=[x for x in b["recoveries"] if x["path"]==original["path"]]
    check([x["kind"] for x in rs]==["replay","conflict","wrong-role","peer-tenant"],"operational recovery matrix "+suffix)
    check([x["httpStatus"] for x in rs]==[200,409,403,403],"operational recovery status "+suffix)
    check([x["role"] for x in rs]==[role,role,"OPS","PEER_"+role],"operational recovery role "+suffix)
    check(rs[0]["request"]==rs[2]["request"]==rs[3]["request"]==original["request"]
          and rs[0]["response"]==dict(original["response"],replayed=True),"operational exact replay "+suffix)
    check(rs[1]["request"]==dict(original["request"],**changed) and rs[1]["response"]["status"]=="CONFLICT",
          "operational changed body "+suffix)
    return original


def verify_successor_journal(moved, before, b2, tenant):
    # Keep per-command scope separate from the two-tenant W3B preparation
    # receipt. Check the durable journal, not just the browser result IDs.
    assign_call=recovery_matrix(b2,"/assign-successor",{"quantity":2},"COMMAND_PAYLOAD_CONFLICT")
    transfer_call=recovery_matrix(b2,"/transfer-held",{"quantity":2},"COMMAND_PAYLOAD_CONFLICT")
    check(len(moved["successorCommands"])==2 and not before["successorCommands"],"exact durable successor command journal")
    for successor_call,kind in ((assign_call,"A_ASSIGN_SUCCESSOR"),(transfer_call,"A_TRANSFER_HELD")):
        request=successor_call["request"]
        response=successor_call["response"]
        journal=at(moved["successorCommands"],"CommandId",request["commandId"])
        check(journal["TenantId"]==tenant and journal["ActorId"]=="app05-tenant-ops" and journal["Applied"] is True,
              "successor original command journal")
        stored=json.loads(journal["Receipt"])
        scope=stored.pop("_scope")
        check(scope["kind"]==kind and eqid(scope["trip"],b2["trip"]) and
              eqid(scope["line"],b2["aLine"]) and eqid(scope["destination"],request["destinationTripId"]),
              "durable successor command scope")
        fields={"bindingId","quantity"} if kind=="A_ASSIGN_SUCCESSOR" else {"bindingId","quantity","successorRightId","neverLoaded","returned"}
        check(set(stored)==fields and all(stored[k]==response[k] for k in fields),"durable successor receipt body")
    return assign_call,transfer_call


def verify(root, mode):
    mixed=mode=="mixed"
    d=json.loads((root/"positive-review.json").read_text(encoding="utf-8"))
    provenance(d,root,"B01E3_W3D_POSITIVE_V1")
    check(d["mode"]==mode and d["failure"] is None,"arm mode")
    subjects={s["tenant"]:s for s in d["subjects"]}
    check(len(d["subjects"])==2 and set(subjects)==set(TENANTS),"tenant inventory")
    wroot=root/"w3b-preparation"
    preparation_receipt=json.loads((wroot/"w3b-review.json").read_text(encoding="utf-8-sig"))
    provenance(preparation_receipt,root,"B01E3_W3B_PRODUCT_V1")
    check(preparation_receipt["positiveMode"]==mode,"W3A positive preparation mode")
    w3b.verify_browser_files(preparation_receipt,wroot)
    check(all(preparation_receipt[k]==d[k] for k in ("source","sourceHeadSha","workflowRunId","workflowAttempt","runId")),
          "W3A same-session provenance")
    phase_names=["day1-settle","day1-close","day2-deliver","day2-close"] if mixed else ["day1-settle","day1-close","nextday-read"]
    phase_keys=[(t,p) for p in phase_names for t in TENANTS]
    check([(p["subject"]["tenant"],p["phase"]) for p in d["phases"]]==phase_keys,"exact phase inventory/order")
    phases={(p["subject"]["tenant"],p["phase"]):p for p in d["phases"]}
    browsers={k:browser_receipt(p,root,mode,d["runId"]) for k,p in phases.items()}
    for k,p in phases.items():
        verify_boundary_replay(p,browsers[k],mixed)
        verify_transfer_proof(p,browsers[k])
        if p["phase"] == "day2-deliver":
            raw_fault = json.loads((root / p["phase"] / p["subject"]["tenant"] /
                                    "transfer-fault-witness.json").read_text(encoding="utf-8"))
            check(raw_fault == dict(faultStatus=p["transferProof"]["faultStatus"],
                                    witness=p["transferProof"]["faultWitness"]),
                  "standalone observed fault witness")
        verify_downstream_roles(p,browsers[k])
    clock_names=["day1-cutoff","nextday","day2-cutoff"] if mixed else ["day1-cutoff","nextday"]
    check([c["name"] for c in d["clocks"]]==clock_names,"clock inventory")
    clocks={c["name"]:c for c in d["clocks"]}
    from datetime import timedelta
    onehour=timedelta(hours=1)
    expected_clocks=[(FIRST,FIRST+onehour),(FIRST+onehour,SECOND)]
    if mixed: expected_clocks.append((SECOND,SECOND+onehour))
    for c,(a,b) in zip(d["clocks"],expected_clocks):
        check(inst(c["before"])==a and inst(c["published"])==inst(c["retry"])==inst(c["sameDay"])==b,"durable clock transition")
        if c["name"]!="nextday": check(c["beforeState"]==c["afterState"],"intraday clock no business mutation")
    ps,stops,dbs=d["processes"],d["stops"],d["databases"]
    count=7 if mixed else 6
    interrupted=one(preparation_receipt["cutoffInterruptions"],"controlled cutoff interruption")
    check(interrupted["day"]=="2026-11-23" and inst(interrupted["before"])==FIRST
          and inst(interrupted["manifestUtc"])==inst(interrupted["published"])==FIRST+onehour
          and inst(interrupted["clockFileBeforeResume"])==FIRST
          and interrupted["resumedApiPid"]==ps[3]["apiPid"] and interrupted["resumedVitePid"]==ps[3]["vitePid"],
          "manifest ahead of clock file and actual Resume recovery")
    check(len(ps)==len(stops)==len(dbs)==count and [p["action"] for p in ps]==["Start"]+["Resume"]*(count-1)
          and [p["qualified"] for p in ps]==[False]+[True]*(count-1),"persistent host inventory")
    check(len({p[k] for p in ps for k in ("apiPid","vitePid")})==2*count and
          all(p["apiPid"]==s["apiPid"] and p["vitePid"]==s["vitePid"] and s["apiExited"] and s["viteExited"]
              for p,s in zip(ps,stops)),"actual process Stop/Resume")
    check(all(x==dbs[0] for x in dbs) and len(dbs[0])==2 and
          {x["boundTenant"] for x in dbs[0]}==set(TENANTS) and
          len({x["databaseId"] for x in dbs[0]})==2 and
          all(x["owner"]==x["nonce"]==d["runId"] for x in dbs[0]),"same owned DB identities")
    for t,s in subjects.items():
        for p in phase_names: check(phases[t,p]["subject"]==s,"stable subject")
        sale=one([x for x in preparation_receipt["browsers"] if x["tenant"]==t and x["phase"]=="sell"],"W3B sale")
        check(eqid(sale["trip"],s["trip"]) and eqid(sale["sourceId"],s["saleSource"])
              and sale["outcome"]["status"]=="APPLIED" and sale["outcome"]["outcomeCode"]=="B01E3_W3A_POSTED","W3A original")
        settle=phases[t,"day1-settle"]
        b=browsers[t,"day1-settle"]
        pre,post=settle["before"],settle["after"]
        check(len(pre["deliveries"])==len(post["deliveries"])==1 and pre["deliveries"]==post["deliveries"],"immutable original B sale")
        delivery=one(post["deliveries"],"B delivery")
        check(eqid(delivery["BusinessSourceId"],s["saleSource"]) and delivery["RightKind"]=="B" and
              (delivery["BaseQuantity"],delivery["PayableAmount"],delivery["CostAmount"])==(2,40000,24000),"B source amounts")
        loads=pre["loads"]
        check(sum(r["Quantity"] for r in loads if r["RightKind"]=="B")==4 and
              sum(r["Quantity"] for r in loads if r["RightKind"]=="A")== (3 if mixed else 0),"actual mixed manifest load")
        check(all(eqid(r["TripId"],s["trip"]) for r in loads),"same vehicle trip")
        stock(s,pre,3 if mixed else 6,s["vehicle"],5 if mixed else 2,1)
        stock(s,post,8,s["vehicle"],0,3 if mixed else 0)
        right(post,s["right"],s["trip"],"B",(5,2,3))
        release=one(post["release"],"B quota release")
        check((release["ReleasedBaseQuantity"],release["NeverLoadedBaseQuantity"])==(3,1),"never-loaded quota")
        br=at(post["returns"],"StockRightId",s["right"])
        check((br["BaseQuantity"],br["CostAmount"])==(2,24000),"B returned physical")
        bl=one([r for r in post["lotReturns"] if eqid(r["StockRightId"],s["right"])],"B lot return")
        check(bl["Quantity"]==2 and bl["Code"]==("LATE" if mixed else "EARLY"),"FEFO exact B returned lot")
        check(eqid(br["TripUnloadId"],call(b,"/unload")["response"]["sourceId"]) and
              eqid(br["TripUnloadId"],release["TripUnloadId"]),"D3 original source")
        if mixed:
            right(post,s["aRight"],s["trip"],"A",(3,0,0))
            ar=at(post["returns"],"StockRightId",s["aRight"])
            al=one([r for r in post["lotReturns"] if eqid(r["StockRightId"],s["aRight"])],"A returned lot")
            check((ar["BaseQuantity"],ar["CostAmount"],al["Quantity"],al["Code"])==(3,36000,3,"EARLY"),"A returned HELD")
            conf=one(post["confirm"],"A confirmation")
            check((conf["ConfirmedBaseQuantity"],conf["UnitPriceSnapshot"],conf["TermsDaysSnapshot"])==(3,18000,7)
                  and eqid(conf["AOrderId"],s["aOrder"]) and eqid(conf["AOrderLineId"],s["aLine"])
                  and eqid(conf["ConfirmBusinessSourceId"],s["aConfirm"]), "frozen A terms")
        else: check(not post["confirm"] and len(post["rights"])==1 and len(post["returns"])==1,"B-only arm")
        cash_and_ledger(post,24000,0)
        ar_b=at(post["ar"],"SaleDeliveryId",delivery["Id"])
        check(ar_b["OutstandingAmount"]==0 and ar_b["OriginalAmount"]==ar_b["AppliedAmount"]==40000,"B AR zero")
        check(len(post["d4Source"])==len(post["d4Receipt"])==len(post["d4Posting"])==1,"original B finance inventory")
        d4(post,delivery,(2,40000,0,24000),False)
        check(post==clocks["day1-cutoff"]["beforeState"][t]==clocks["day1-cutoff"]["afterState"][t]
              ==phases[t,"day1-close"]["before"],"same-day persistent source continuity")
        closed=phases[t,"day1-close"]["after"]
        browser=browsers[t,"day1-close"]
        check(closed["deliveries"]==post["deliveries"] and closed["confirm"]==post["confirm"],"immutable origin source")
        line=d4(closed,delivery,(2,40000,0,24000),True)
        report=call(browser,"/reconcile")["response"]
        check(report["report"]["status"]=="RECONCILED_OK" and len(report["lines"])==1
              and eqid(report["report"]["id"],line["ReportId"]) and eqid(report["lines"][0]["sourceLineId"],line["SourceLineId"]),
              "nonempty real reconciliation")
        c=closure(closed,s["trip"],"CLOSED_WITH_OPEN_CASES" if mixed else "CLOSED",int(mixed))
        check(eqid(c["ClosureId"],call(browser,"/close")["response"]["closureId"])
              and eqid(c["HandoffId"],br["TripUnloadId"]),"original closure lineage")
        check(inst(c["ClosedAt"])==FIRST+onehour,"original-day close clock")
        ui=browser["extras"]["ownerUi"]
        check(ui["metric"]=="ar-b" and eqid(ui["delivery"],delivery["Id"]) and delivery["Id"].lower() in ui["rowText"].lower()
              and ui["valueText"].removeprefix("Giá trị").strip()=="0 VND","actual B owner drilldown")
        if mixed:
            assign=one(closed["assignments"],"A assignment")
            original_assign=recovery_matrix(browser,"/follow-ups",{"nextAction":"Khác nội dung gốc"},"COMMAND_PAYLOAD_CONFLICT")
            check(eqid(assign["CommandId"],original_assign["request"]["commandId"]) and
                  eqid(assign["FollowUpId"],original_assign["response"]["followUpId"]),"assignment original command")
            check(assign["SourceKind"]=="A_REMAINDER" and eqid(assign["SourceId"],s["aLine"])
                  and assign["Assignee"]=="app05-assignee" and assign["DueAt"]
                  and eqid(assign["FollowUpId"],browser["extras"]["followUpId"]),"assignee/deadline")
        else: check(not closed["assignments"],"B-only no open work")
        stock(s,closed,8,s["vehicle"],0,3 if mixed else 0)
        metric(browser,"ar-b","VND","relatedId",delivery["Id"],0)
        metric(browser,"cogs","VND","relatedId",delivery["Id"],24000)
        metric(browser,"b-quota","EA","id",s["right"],0)
        metric(browser,"custody","VND","relatedId",s["trip"],0)
        metric(browser,"fund","VND","relatedId",s["trip"],40000)
        after_next=clocks["nextday"]["afterState"][t]
        check(closed==clocks["nextday"]["beforeState"][t] and after_next["confirm"]==closed["confirm"]
              and after_next["closure"]==closed["closure"] and after_next["deliveries"]==closed["deliveries"],
              "NextDay original immutable")
        expected_code="DEV-20261124-B" if mixed else "DEV-20261124-A"
        next_trip=one([r for r in after_next["trips"] if r["Code"]==expected_code],"successor trip")
        if mixed:
            check(not eqid(next_trip["VehicleLocationId"],s["vehicle"]) and
                  not any(eqid(x["StockLocationId"],next_trip["VehicleLocationId"])
                          for k in ("openings","balances") for x in after_next[k]),
                  "new successor vehicle SKU opening genuinely absent")
        check(not eqid(next_trip["Id"],s["trip"]) and next_trip["BusinessDate"][:10]=="2026-11-24","new business day")
        if not mixed:
            final=phases[t,"nextday-read"]
            check(final["before"]==after_next==final["after"] and
                  eqid(browsers[t,"nextday-read"]["reads"]["original"]["closure"]["closureId"],c["ClosureId"]),"B-only read original")
            witness=browsers[t,"nextday-read"]["extras"]["nextDayRead"]
            check(witness["visible"] is True and eqid(witness["closureId"],c["ClosureId"]),"fresh browser original closure")
            continue
        p2=phases[t,"day2-deliver"]
        check(p2["before"]==after_next,"day2 same DB continuity")
        moved=p2["after"]
        b2=browsers[t,"day2-deliver"]
        assign_call,transfer_call=verify_successor_journal(moved,p2["before"],b2,t)
        opening_call=operational_recovery(b2,"/open-a-vehicle","RECEIVER",{"confirmed":False})
        load_call=call(b2,"/load")
        load_line=one(load_call["request"]["lines"],"original successor load line")
        operational_recovery(b2,"/load","RECEIVER",{"lines":[dict(load_line,quantity="2")]})
        delivery_call=operational_recovery(b2,"/deliver","SOURCE",{"quantity":"2"})
        transfer=one(moved["transfer"],"HELD transfer")
        execution=one(moved["execution"],"HELD execution")
        binding=one(moved["binding"],"successor binding")
        nr=execution["RightId"]
        check(eqid(opening_call["request"]["tripId"],next_trip["Id"]) and
              eqid(opening_call["request"]["rightId"],nr) and opening_call["request"]["confirmed"] is True and
              eqid(load_line["rightId"],nr) and num(load_line["quantity"])==3 and
              num(delivery_call["request"]["quantity"])==3,"successor opening/load/delivery request scope")
        opened=at(moved["openings"],"StockLocationId",next_trip["VehicleLocationId"])
        check(opened["SnapshotCode"].startswith("APP03-A-VEHICLE-") and
              opened["BaseQuantity"]==opened["CostAmount"]==0,"explicit zero successor opening")
        check(eqid(binding["BindingId"],b2["extras"]["binding"]) and eqid(binding["OriginTripId"],s["trip"])
              and eqid(binding["DestinationTripId"],next_trip["Id"]) and eqid(binding["OrderLineId"],s["aLine"])
              and eqid(binding["ConfirmSourceId"],s["aConfirm"]) and eqid(transfer["OriginalRightId"],s["aRight"])
              and eqid(transfer["SuccessorRightId"],nr) and eqid(execution["OriginalRightId"],s["aRight"])
              and eqid(execution["BindingId"],binding["BindingId"]) and eqid(nr,b2["extras"]["successorRight"]),
              "source-bound successor transfer execution")
        check(len(moved["rights"])==3,"three original/successor rights")
        right(moved,s["aRight"],s["trip"],"A",(3,0,3))
        right(moved,s["right"],s["trip"],"B",(5,2,3))
        right(moved,nr,next_trip["Id"],"A",(3,3,0))
        stock(s,moved,5,next_trip["VehicleLocationId"],0,0)
        a=at(moved["deliveries"],"TripId",next_trip["Id"])
        check(len(moved["deliveries"])==2 and at(moved["deliveries"],"Id",delivery["Id"])==delivery and
              a["RightKind"]=="A" and (a["BaseQuantity"],a["PayableAmount"],a["CostAmount"])==(3,54000,36000)
              and eqid(a["App05OriginTripId"],s["trip"]) and eqid(a["App05BindingId"],binding["BindingId"])
              and eqid(a["App05HeldExecutorId"],nr) and eqid(a["AOrderId"],s["aOrder"]) and eqid(a["AOrderLineId"],s["aLine"])
              and eqid(a["BusinessSourceId"],call(b2,"/deliver")["response"]["sourceId"]), "A successor delivery source")
        a_load=one([l for l in moved["loads"] if eqid(l["StockRightId"],nr)],"A successor load lot")
        a_issue=one([l for l in moved["lotIssues"] if eqid(l["DeliveryId"],a["Id"])],"A successor lot issue")
        check(a_load["Quantity"]==a_issue["Quantity"]==3 and a_load["Code"]==a_issue["Code"]=="EARLY"
              and eqid(a_load["LotId"],a_issue["LotId"]) and eqid(a_load["LotId"],al["LotId"]),"A retained lot")
        ar_a=at(moved["ar"],"SaleDeliveryId",a["Id"])
        check((ar_a["OriginalAmount"],ar_a["AppliedAmount"],ar_a["OutstandingAmount"])==(54000,0,54000)
              and ar_a["DueBusinessDate"][:10]=="2026-12-01","frozen seven-day AR")
        cash_and_ledger(moved,60000,54000)
        d4(moved,delivery,(2,40000,0,24000),True)
        d4(moved,a,(3,54000,54000,36000),False)
        check(moved["confirm"]==closed["confirm"] and moved["closure"]==closed["closure"] and
              b2["reads"]["original"]["currentOpenWorkCount"]==0,"A fulfilled original work")
        check(moved==clocks["day2-cutoff"]["beforeState"][t]==clocks["day2-cutoff"]["afterState"][t]
              ==phases[t,"day2-close"]["before"],"second-day cutoff no changes")
        final=phases[t,"day2-close"]["after"]
        end=browsers[t,"day2-close"]
        final_line=d4(final,a,(3,54000,54000,36000),True)
        report=call(end,"/reconcile")["response"]
        check(len(report["lines"])==1 and eqid(report["report"]["id"],final_line["ReportId"]),"A nonempty D4 report")
        successor_closed=closure(final,next_trip["Id"],"CLOSED",0)
        check(len(final["closure"])==2 and at(final["closure"],"TripId",s["trip"])==c and
              eqid(successor_closed["ClosureId"],call(end,"/close")["response"]["closureId"])
              and inst(successor_closed["ClosedAt"])==SECOND+onehour,"successor close and immutable original")
        check(final["confirm"]==closed["confirm"] and final["deliveries"]==moved["deliveries"],"final source immutability")
        stock(s,final,5,next_trip["VehicleLocationId"],0,0)
        cash_and_ledger(final,60000,54000)
        metric(end,"cogs","VND","relatedId",a["Id"],36000)
        metric(end,"ar-a","VND","relatedId",a["Id"],54000)
        ui=end["extras"]["ownerUi"]
        check(ui["metric"]=="ar-a" and eqid(ui["delivery"],a["Id"]) and a["Id"].lower() in ui["rowText"].lower()
              and ui["valueText"].removeprefix("Giá trị").strip()=="54.000 VND","actual A owner drilldown")
    return d["runId"]


def main(root=Path("TestResults/b01e3-w3d-positive")):
    runs=[]
    for mode in ("b-only","mixed"):
        p=one(list((root/mode).glob("*/positive-review.json")),mode+" owned receipt")
        runs.append(verify(p.parent,mode))
    check(len(set(runs))==2,"distinct positive run nonces")
    print("W3D positive: B-only and fully mixed both tenants, actual D4, original closure and NextDay successor SQL/browser gates.")


if __name__=="__main__":
    main()
