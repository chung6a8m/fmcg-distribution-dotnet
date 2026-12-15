"""Independent literal/lineage check of E4 CASE-work service candidate receipts."""
import argparse
from collections import Counter
from decimal import Decimal
from datetime import datetime
import hashlib
import json
import os
from pathlib import Path
import re
import uuid

MODES = ("CashOnlyB", "MixedAB")
TENANTS = ("tenant-a", "tenant-b")
FINANCIAL = dict(ledgerRows=19, custody=40000, fund=40000, acceptance=1, receipts=2,
                 arRows=2, outstanding=0, stockQty=6, stockCost=72000)
STAGES = (
    ("before", 1, None, None), ("denied", 1, None, None),
    ("proposed", 2, 1, "new"), ("proposal-lookup", 2, 1, "replay"),
    ("proposal-replay", 2, 1, "replay"), ("proposal-conflict", 2, 1, "conflict"),
    ("approved", 3, 2, "new"), ("approval-lookup", 3, 2, "replay"),
    ("approval-replay", 3, 2, "replay"), ("approval-conflict", 3, 2, "conflict"),
    ("revoked", 3, None, None), ("old-day", 3, None, None),
    ("changed-marker", 3, None, None), ("restored", 3, None, None),
)


def require(ok, message):
    if not ok:
        raise ValueError(message)


def guid(value):
    require(isinstance(value, str), "GUID string required")
    parsed = uuid.UUID(value)
    require(parsed.int != 0 and str(parsed) == value, "noncanonical or empty GUID")
    return parsed


def flags(row, names):
    require(all(row.get(n) is True for n in names.split()), "missing positive/denial witness")


def financial(raw):
    row = json.loads(raw, parse_float=Decimal)
    require(row.keys() == FINANCIAL.keys() and
            all(type(v) in (int, Decimal) for v in row.values()) and row == FINANCIAL,
            "literal financial/stock state")


def outcome(actual, history, case, kind):
    if kind is None:
        require(actual is None, "unexpected command result")
        return
    expected = dict(status="APPLIED", code=history["kind"], commandId=history["commandId"],
                    caseId=case, actionId=history["actionId"], replayed=kind=="replay")
    if kind == "conflict":
        expected.update(status="CONFLICT", code="COMMAND_PAYLOAD_CONFLICT", actionId=None, replayed=False)
    require(actual == expected and type(actual.get("replayed")) is bool, "exact command result tuple")


def payload_hash(h, case, trip):
    # System.Text.Json default positional record, known ASCII fixture inputs.
    value = dict(CommandId=h["commandId"], TripId=trip, CaseId=case,
                 Kind=h["kind"], ParentId=h["parentId"], Reason=h["reason"],
                 EvidenceRef=h["evidenceRef"])
    return hashlib.sha256(json.dumps(value, separators=(",", ":"), ensure_ascii=True).encode()).hexdigest().upper()


def verify(r, source, checkout, run, attempt, signed=False):
    require(r.get("schema") == ("B01E4_SIGNED_CASE_HTTP_SQL_V1" if signed else "B01E4_CASE_WORK_CANDIDATE_SQL_V2") and
            r.get("scope") == ("SIGNED_HTTP_ROUTE_SQL_CANDIDATE_ONLY" if signed else "SERVICE_SQL_CANDIDATE_ONLY") and r.get("productAdmission") == "NOT_ADMITTED"
            and r.get("complete") is True, "complete V2 service-only receipt")
    require((r["sourceHeadSha"], r["workflowSha"], r["runId"], r["attempt"]) ==
            (source, checkout, run, attempt), "exact source/checkout/run/attempt")
    require(re.fullmatch(r"[a-f0-9]{32}", r["fixtureNonce"]) and r["tenant"] in TENANTS
            and r["mode"] in MODES, "nonce and scope")
    a, b, w, f = r["steps"]
    require([x["stage"] for x in (a,b,w,f)] == ["binding","binding","work","fences"] and
            (a["tenant"], b["tenant"]) == TENANTS, "exact step inventory")
    for x in (a,b):
        flags(x, "valid strippedDenied prepOnlyDenied wrongModeDenied wrongSourceDenied wrongTenantDenied")
    flags(w, "preparationDenied broadRoleDenied peerDenied wrongRoleDenied wrongTripDenied replayVerified conflictVerified")
    flags(f, "makerScopeRevoked checkerRoleRevoked oldDayDenied changedMarkerDenied")
    require(re.fullmatch(r"[0-9A-F]{64}", f["peerBefore"]) and f["peerBefore"] == f["peerAfter"], "peer digest")
    financial(f["financialBefore"]); financial(f["financialAfter"])
    trip, case = w["trip"], w["caseId"]
    t = guid(trip); guid(case)
    h = w["history"]
    require(len(h)==3 and w["state"]=="RECOUNT_APPROVED_NOT_RECEIVED", "three-action unaccepted CASE")
    require([x["kind"] for x in h]==["REPORT","PROPOSE_RECOUNT","APPROVE_RECOUNT"] and
            [x["actorId"] for x in h]==["w3c-assignee","trial-case-maker-"+t.hex,"trial-case-checker-"+t.hex]
            and [x["parentId"] for x in h]==[None,h[0]["actionId"],h[1]["actionId"]]
            and w["reportId"]==h[0]["actionId"], "actor and parent lineage")
    require([x["reason"] for x in h]==["Independent investigation evidence","Candidate independent recount proposal",
            "Candidate independent recount approval"] and
            [x["evidenceRef"] for x in h]==["W3C-investigation","E4-candidate-proposal","E4-candidate-approval"]
            and all(x["recordedAt"]=="2026-11-23T01:00:00+00:00" for x in h), "immutable original evidence")
    cmds={guid(x["commandId"]) for x in h}; actions={guid(x["actionId"]) for x in h}
    require(len(cmds)==len(actions)==3, "distinct commands/actions")
    outcome(w["proposed"],h[1],case,"new"); outcome(w["approved"],h[2],case,"new")
    cps=r["checkpoints"]
    require([x["stage"] for x in cps]==[x[0] for x in STAGES], "exact ordered checkpoint inventory")
    full=cps[-1]["actions"]; original=cps[0]["original"]
    require(len(full)==3 and len(original)==1, "direct SQL row inventory")
    o=original[0]
    require((o["tenant"],o["caseId"],o["tripId"],o["sourceKind"],o["assignee"],o["countedBy"],o["evidenceRef"]) ==
            (r["tenant"],case,trip,"CASH_HANDOVER_DISCREPANCY","w3c-assignee","b01b-cashier","W3C-count-proof"),
            "original CASE scope")
    guid(o["offerId"])
    require(o["offeredAmount"]==40000 and o["countedAmount"]==(0 if r["tenant"]=="tenant-a" else 41000)
            and all(type(o[k]) is int and o[k]==0 for k in ("postingLines","acceptances","recounts")), "mismatch remains open/nonposting")
    require(datetime.fromisoformat(o["dueAt"]) > datetime.fromisoformat(o["recordedAt"]), "CASE due date")
    require(all(type(x["eventNo"]) is int and x["eventNo"]>0 for x in full) and
            full[0]["eventNo"] < full[1]["eventNo"] < full[2]["eventNo"], "event order")
    for row, action in zip(full,h):
        require(all(row[k]==action[k] for k in ("actionId","commandId","actorId","kind","parentId","reason","evidenceRef"))
                and row["payloadHash"]==payload_hash(action,case,trip), "SQL action row and payload hash")
    for cp, (_,n,i,kind) in zip(cps,STAGES):
        financial(cp["financial"])
        require(cp["original"]==original and cp["actions"]==full[:n], "immutable CASE and action prefix")
        outcome(cp["result"],h[i] if i is not None else None,case,kind)
    if signed:
        verify_http(r,w,cps)
    return cmds,actions,case,trip


# Independent exact HTTP inventory; correlate actual response to raw SQL.
HTTP_STEPS = (
    ("maker","list",200,"before"), ("prep","list",401,None),
    ("broad","list",403,None), ("peer","list",403,None),
    ("checker","proposal",403,None), ("maker","wrong-post",403,None),
    ("maker","wrong-lookup",403,None), ("maker","proposal",200,"proposed"),
    ("maker","proposal-lookup",200,"proposal-lookup"), ("maker","proposal",200,"proposal-replay"),
    ("maker","proposal-conflict",409,"proposal-conflict"), ("checker","list",200,"proposed"),
    ("maker","approval",403,None), ("checker","approval",200,"approved"),
    ("checker","approval-lookup",200,"approval-lookup"), ("checker","approval",200,"approval-replay"),
    ("checker","approval-conflict",409,"approval-conflict"), ("checker","list",200,"approved"),
    ("maker","list",403,None), ("maker","proposal-lookup",403,None), ("maker","proposal",403,None),
    ("checker","list",403,None), ("checker","approval-lookup",403,None), ("checker","approval",403,None),
    ("maker","proposal-lookup",403,None), ("checker","approval",403,None),
    ("checker","approval-lookup",403,None), ("maker","proposal",403,None),
    ("checker","list",200,"restored"),
)
PREFIX="/api/synthetic/app02d3/case-work"


def http_identity(r,w,who):
    h=w["history"]
    tenant=r["tenant"]
    actor=h[2 if who=="checker" else 1]["actorId"]
    purpose={"checker":"trial_case_work_checker","maker":"trial_case_work_maker",
             "prep":"trial_case_maker","broad":"cashier_supervisor","peer":"trial_case_work_maker"}[who]
    if who=="peer":
        tenant="tenant-b" if tenant=="tenant-a" else "tenant-a"
    return tenant,actor,purpose


def http_shape(w,what,wrong_trip=None):
    h=w["history"]
    if what=="list": return "GET",PREFIX,None
    trip=w["trip"]; case=w["caseId"]
    action=h[2 if what.startswith("approval") else 1]
    if what.startswith("wrong-"):
        guid(wrong_trip); require(wrong_trip!=trip,"wrong-trip witness")
        trip=wrong_trip
    if what.endswith("lookup"):
        return "GET",f"{PREFIX}/{trip}/{case}/commands/{action['commandId']}",None
    payload={k:action[k] for k in ("commandId","kind","parentId","reason","evidenceRef")}
    payload.update(tripId=trip,caseId=case)
    if what=="proposal-conflict": payload["reason"]="Changed original payload"
    if what=="approval-conflict": payload["evidenceRef"]="Changed original approval"
    return "POST",PREFIX+"/actions",payload


def verify_http(r,w,cps):
    h=w["history"]
    require(r["issued"]==[dict(tenant=r["tenant"],trip=w["trip"],actorId=h[i]["actorId"],
        roleCode=role,purpose=purpose) for i,role,purpose in
        ((1,"cashier_supervisor","trial_case_work_maker"),(2,"case_checker","trial_case_work_checker"))],
        "exact selected credentials (no bearer)")
    rows=r["httpRequests"]
    require(len(rows)==len(HTTP_STEPS),"exact HTTP inventory")
    cpmap={x["stage"]:x for x in cps}
    for row,(who,what,status,stage) in zip(rows,HTTP_STEPS):
        require(set(row)=={"tenant","actorId","purpose","method","route","input","status","body"},
                "HTTP receipt fields")
        require((row["tenant"],row["actorId"],row["purpose"])==http_identity(r,w,who)
                and type(row["status"]) is int and row["status"]==status,"HTTP identity/status")
        wrong=None
        if what=="wrong-post": wrong=row["input"]["tripId"]
        elif what=="wrong-lookup": wrong=row["route"].removeprefix(PREFIX+"/").split("/")[0]
        require((row["method"],row["route"],row["input"])==http_shape(w,what,wrong),"HTTP method/path/payload")
        body=row["body"]
        if status in (401,403):
            require(body is None,"denial body")
        elif what=="list":
            cp=cpmap[stage]
            require(isinstance(body,list) and len(body)==1,"only scoped CASE")
            item=body[0]; original=item["original"]; sql=cp["original"][0]
            require(all(original[k]==sql[k] for k in ("caseId","tripId","offerId","offeredAmount",
                "countedAmount","countedBy","evidenceRef","assignee")) and original["acceptanceId"] is None
                and item["recounts"]==[] and item["history"]==h[:len(cp["actions"])],"HTTP list/SQL lineage")
            require(item["canReport"] is False and item["canPropose"] is (stage=="before")
                    and item["canApprove"] is (stage=="proposed"),"HTTP role action state")
            if stage in ("approved","restored"):
                require(item["state"]==w["state"],"approval remains not received")
        else:
            require(body==cpmap[stage]["result"],"HTTP outcome/SQL checkpoint")


def verify_all(rows, source, checkout, run, attempt, signed=False):
    require(len(rows)==4 and Counter((r["mode"],r["tenant"]) for r in rows)==Counter(
        (m,t) for m in MODES for t in TENANTS) and len({r["fixtureNonce"] for r in rows})==4, "four distinct fixture arms")
    results=[verify(r,source,checkout,run,attempt,signed=signed) for r in rows]
    require(len(set.union(*(x[0] for x in results)))==12 and len(set.union(*(x[1] for x in results)))==12
            and len({x[2] for x in results})==len({x[3] for x in results})==4, "cross-fixture identity reuse")


def main():
    p=argparse.ArgumentParser();p.add_argument("--source",required=True);args=p.parse_args()
    paths=sorted(Path("tests/FmcgDms.Api.Tests/bin/Release").glob(
        "**/TestResults/LAB-E02/b01e4-case-work-candidate-*.json"))
    rows=[json.loads(p.read_text(encoding="utf-8-sig"),parse_float=Decimal) for p in paths]
    verify_all(rows,args.source,os.environ["GITHUB_SHA"],os.environ["GITHUB_RUN_ID"],os.environ["GITHUB_RUN_ATTEMPT"])
    print("B01E.4 CASE work candidate: 4/4 arms, 56 ordered SQL checkpoints, 576 literal financial cells, 12 original action hashes. NOT admission.")
    signed_paths=sorted(Path("tests/FmcgDms.Api.Tests/bin/Release").glob(
        "**/TestResults/LAB-E02/b01e4-case-work-signed-http-*.json"))
    signed_rows=[json.loads(p.read_text(encoding="utf-8-sig"),parse_float=Decimal) for p in signed_paths]
    verify_all(signed_rows,args.source,os.environ["GITHUB_SHA"],os.environ["GITHUB_RUN_ID"],
               os.environ["GITHUB_RUN_ATTEMPT"],signed=True)
    require(len({r["fixtureNonce"] for r in rows+signed_rows})==8,"service/HTTP fixture reuse")
    print("B01E.4 positive signed CASE: 4/4 distinct arms, 116 real HTTP exchanges, 56 ordered SQL checkpoints. NOT admission.")


if __name__=="__main__":
    main()
