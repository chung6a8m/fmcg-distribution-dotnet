"""Source-bound, fail-closed client trace inventory; raw proxy/API log review remains required."""
import hashlib
import json
import math
import os
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from verify_dev_http_evidence import read_owned, require, utc
from verify_app00a_jobs import load_json

NONCE = re.compile(r"[0-9a-f]{32}\Z")
POLICIES = {"windows-2022": (20348, "Legacy15", "15.0"), "windows-2025": (26100, "Win2025LocalDb17", "17.0")}
FIELDS = ("source","runId","id","route","tenant","apiPid","vitePid","direction","casePhase","ordinal")
STAGES = {"ticket-created","start-receipt-enter","start-receipt-exit","begin-return","send-enter","send-task-return","send-complete","send-fault","read-enter","read-exit","json-enter","json-exit","observation-lock-enter","observation-lock-acquired","observation-lock-exit","assertion-enter","assertion-exit","end-enter","end-receipt-enter","end-receipt-exit","end-return"}
NET = {"net-"+x for x in ("RequestStart","RequestStop","RequestFailed","RequestLeftQueue","RequestHeadersStart","RequestHeadersStop","ResponseHeadersStart","ResponseHeadersStop","ResponseContentStart","ResponseContentStop")}

def inspect_trace(q, p, mode):
    require(q["schema"]=="REL755C7_CLIENT_V1" and all(q[k]==p[k] for k in FIELDS)
            and q["mode"]==mode and q["outcome"]==p["outcome"] and q["status"]==p["status"]
            and type(q["clientPid"]) is int and q["clientPid"]>0, "traceIdentity")
    t=q["trace"]
    rows=t["rows"]
    require(type(rows) is list and 0<len(rows)<=128 and type(t["dropped"]) is int and t["dropped"]>=0
            and type(t["unboundProcessCallbacksDuringWindow"]) is int and t["unboundProcessCallbacksDuringWindow"]>=0,"traceBound")
    phases={}
    net={}
    prior=-1
    for row in rows:
        stage=row["phase"]
        x=row["elapsedMs"]
        require(stage in STAGES|NET and type(x) in (int,float) and math.isfinite(x) and 0<=x<1800000 and prior<=x, "traceOrder")
        utc(row["utc"])
        for key in ("thread","pending","threads","completed","gen0","gen1","gen2"):
            require(type(row[key]) is int and row[key]>=0,"processCounter")
        prior=x
        if stage in NET: net.setdefault(stage,[]).append(x)
        else:
            require(stage not in phases,"duplicatePhase")
            phases[stage]=x
    mandatory=["ticket-created","start-receipt-enter","start-receipt-exit","begin-return","send-enter","end-enter","end-receipt-enter","end-receipt-exit","end-return"]
    if p["outcome"]=="RESPONSE_PARSED":
        mandatory += ["send-task-return","send-complete","read-enter","read-exit","json-enter","json-exit"]
        mandatory += ["assertion-enter","assertion-exit"] if p["route"]=="C1_SESSION" else ["observation-lock-enter","observation-lock-acquired","observation-lock-exit"]
    transport_failure = p["outcome"] in ("HTTP_TIMEOUT","HTTP_TRANSPORT_FAILURE")
    if transport_failure:
        mandatory += ["send-task-return","send-fault"]
    missing=[k for k in mandatory if k not in phases]
    order=["ticket-created","start-receipt-enter","start-receipt-exit","begin-return","send-enter","send-task-return","send-complete","send-fault","read-enter","read-exit","json-enter","json-exit","assertion-enter","assertion-exit","observation-lock-enter","observation-lock-acquired","observation-lock-exit","end-enter","end-receipt-enter","end-receipt-exit","end-return"]
    actual=[phases[k] for k in order if k in phases]
    require(actual==sorted(actual) and not ("send-complete" in phases and "send-fault" in phases),"phaseOrder")
    intervals={}
    for name,a,b in (("begin","ticket-created","begin-return"),("startReceipt","start-receipt-enter","start-receipt-exit"),("preSend","begin-return","send-enter"),("send","send-enter","send-complete"),("sendFault","send-enter","send-fault"),("read","read-enter","read-exit"),("json","json-enter","json-exit"),("lockWait","observation-lock-enter","observation-lock-acquired"),("lockHeld","observation-lock-acquired","observation-lock-exit"),("endReceipt","end-receipt-enter","end-receipt-exit")):
        intervals[name]=phases[b]-phases[a] if a in phases and b in phases else None
    # EventSource is a best-effort execution-context witness, never fabricate connection attribution.
    required_net = ()
    if p["outcome"] == "RESPONSE_PARSED":
        required_net = ("net-RequestStart","net-ResponseHeadersStop","net-ResponseContentStop","net-RequestStop")
    elif transport_failure:
        required_net = ("net-RequestStart","net-RequestFailed","net-RequestStop")
    transport_complete = bool(required_net) and all(len(net.get(k,[])) == 1 for k in required_net)
    if transport_complete:
        sequence = [net[k][0] for k in required_net]
        terminal = "send-fault" if transport_failure else "send-complete"
        transport_complete = (sequence == sorted(sequence) and "send-enter" in phases and terminal in phases
                              and phases["send-enter"] <= sequence[0] <= sequence[-1] <= phases[terminal])
        if not transport_failure and "net-RequestFailed" in net:
            transport_complete = False
    return dict(id=p["id"],route=p["route"],tenant=p["tenant"],direction=p["direction"],outcome=p["outcome"],
                intervals=intervals,missing=missing,dropped=t["dropped"],transportComplete=transport_complete,net=net,
                attribution=t.get("transport",[]), attributionDropped=t.get("transportDropped",0),
                unboundStream=t.get("unboundStreamCallbacksDuringWindow",0))

def attribution_gaps(t, arm):
    rows=t["attribution"]
    require(isinstance(rows,list) and len(rows)<=256 and type(t["attributionDropped"]) is int and t["attributionDropped"]>=0 and type(t["unboundStream"]) is int and t["unboundStream"]>=0,"attributionBound")
    stages={"event-ConnectionEstablished","event-ConnectionClosed","event-ConnectStart","event-ConnectStop","event-ConnectFailed","event-RequestHeadersStart","event-RequestLeftQueue","event-ResponseHeadersStart","event-ResponseHeadersStop","stream-write-start","stream-read-start","stream-read-issued","stream-read-task-terminal","stream-read-complete","stream-read-fault","scheduler-enqueue","scheduler-run","scheduler-rejected"}
    prev=-1
    for x in rows:
        require(x["phase"] in stages and type(x["elapsedMs"]) in (int,float) and math.isfinite(x["elapsedMs"]) and prev<=x["elapsedMs"]<1800000 and x["elapsedMs"]>=0,"attributionTime")
        utc(x["utc"])
        prev=x["elapsedMs"]
        for k in ("connectionId","streamId","operation","bytes"):
            require(x[k] is None or type(x[k]) is int and x[k]>=0,"attributionNumber")
        q=x["queueMs"]
        require(q is None or type(q) in (int,float) and math.isfinite(q) and q>=0,"queueDuration")
        require(x["synchronous"] is None or type(x["synchronous"]) is bool,"syncFlag")
        require(x["probe"] in (None,"send-enter","request-headers-stop","read-pending"),"probe")
    gaps=[]
    if t["attributionDropped"]: gaps.append("attributionOverflow")
    # Missing evidence on a failed request is a gap, not proof that a phase ran.
    if t["outcome"] in ("RESPONSE_PARSED","HTTP_TIMEOUT","HTTP_TRANSPORT_FAILURE",
                        "CALLER_CANCELLED","CANCELLED_UNKNOWN","HTTP_STATUS_FAILURE",
                        "RESPONSE_PROCESSING_FAILURE") and t["route"]!="LOCAL_DROP_ACK":
        if not any(x["phase"]=="event-RequestHeadersStart" and type(x["connectionId"]) is int for x in rows): gaps.append("connectionUnbound")
        if arm=="transport":
            writes={x["streamId"] for x in rows if x["phase"]=="stream-write-start"}
            reads={x["streamId"] for x in rows if x["phase"]=="stream-read-start"}
            if t["outcome"]=="RESPONSE_PARSED":
                # Preserve the successful response's original positive-byte witness gate.
                reads &= {x["streamId"] for x in rows if x["phase"]=="stream-read-complete" and (x["bytes"] or 0)>0}
            if not ((writes & reads)-{None}): gaps.append("streamUnbound")
            operations={}
            for x in rows:
                if x["phase"].startswith("stream-read-"):
                    key=(x["streamId"],x["operation"])
                    if None in key: gaps.append("readIdentityUnbound"); continue
                    operations.setdefault(key,{}).setdefault(x["phase"],[]).append(x)
            pending_read=False
            for op in operations.values():
                start=op.get("stream-read-start",[])
                issued=op.get("stream-read-issued",[])
                terminal=op.get("stream-read-task-terminal",[])
                ended=op.get("stream-read-complete",[])+op.get("stream-read-fault",[])
                if len(start)!=1 or len(ended)!=1 or len(issued)>1 or len(terminal)>1:
                    gaps.append("readLifecycleIncomplete")
                elif ended[0]["elapsedMs"]<start[0]["elapsedMs"] or (issued and not start[0]["elapsedMs"]<=issued[0]["elapsedMs"]<=ended[0]["elapsedMs"]):
                    gaps.append("readLifecycleOrder")
                if len(issued)==1 and issued[0]["synchronous"] is False:
                    pending_read=True
                    if len(terminal)!=1 or terminal[0]["elapsedMs"]<issued[0]["elapsedMs"]: gaps.append("readTerminalUnobserved")
                    elif len(ended)==1 and terminal[0]["elapsedMs"]>ended[0]["elapsedMs"]:
                        # This race is possible; no positive dispatch latency can be inferred.
                        gaps.append("readTerminalAfterContinuation")
            probes=["send-enter","request-headers-stop"]
            if pending_read or any(x["phase"]=="scheduler-enqueue" and x["probe"]=="read-pending" for x in rows): probes.append("read-pending")
            for probe in probes:
                enqueued=[x["elapsedMs"] for x in rows if x["phase"]=="scheduler-enqueue" and x["probe"]==probe]
                ran=[x["elapsedMs"] for x in rows if x["phase"]=="scheduler-run" and x["probe"]==probe]
                if len(enqueued)!=1 or len(ran)!=1 or ran[0]<enqueued[0]: gaps.append("schedulerUnobserved:"+probe)
    return gaps

SQL_ROUTES={"C1_SESSION","C1_SHIP_TO","C2_SESSION","C2_DRAFT","C2_CONFIRM","C2_RESERVE","D2_POST","D2_LOOKUP"}
SQL_SCHEMAS={"REL755C8_SQL_TRACE_V1","REL755C8_SQL_ABORT_V1","REL755C8_SQL_COMPLETION_V1"}

def inspect_sql(row, p):
    require(row["schema"] in SQL_SCHEMAS and row["id"]==p["id"] and row["route"]==p["route"] and row["apiPid"]==p["apiPid"],"sqlRequestIdentity")
    if row["schema"]=="REL755C8_SQL_COMPLETION_V1":
        require(row["row"]["stage"]=="response-on-completed","completionStage")
        return []
    stages=[]
    prior=-1
    require(type(row["truncated"]) is bool and isinstance(row["rows"],list) and 0<len(row["rows"])<=80,"sqlBound")
    for event in row["rows"]:
        x=event["elapsedMs"]
        require(type(x) in (int,float) and math.isfinite(x) and prior<=x<1800000 and x>=0,"sqlTime")
        utc(event["utc"])
        require(event["kind"] in ("phase","fault") and isinstance(event["stage"],str),"sqlStage")
        if event["spid"] is not None:
            require(type(event["spid"]) is int and event["spid"]>0 and event["tenant"] == p["tenant"] and event["tenant"] in ("tenant-a","tenant-b") and
                re.fullmatch(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}",event["connectionId"] or ""),"sqlOwnedConnection")
        prior=x
        stages.append(event["stage"])
    require(stages[0]=="request-start","sqlStart")
    gaps=[]
    if row["truncated"]: gaps.append("sqlTruncated")
    if row["schema"]=="REL755C8_SQL_ABORT_V1":
        require(row["last"]["kind"]=="abort" and row["last"]["elapsedMs"]>=prior,"abortSnapshot")
        return gaps
    if p["outcome"]=="RESPONSE_PARSED" and p["status"]==200 and p["route"]!="C2_SESSION":
        if "ownership-verified" not in stages or "connection-ready" not in stages: gaps.append("sqlOwnershipMissing")
        if p["route"]!="D2_LOOKUP" and not {"commit-complete","replay-commit-complete"}.intersection(stages): gaps.append("sqlCommitMarkerMissing")
    return gaps

def read_sql_capture_records(root, path, count):
    # An API process can exit without handling any allowlisted request. Only
    # its validated zero-count EOF receipt authorizes a genuinely empty file.
    require(type(count) is int and 0 <= count <= 2048, "sqlCaptureCount")
    data = read_owned(root, path, limit=17*1024*1024, allow_empty=count==0)
    if count == 0:
        require(data == b"", "sqlCaptureCount")
        return []
    records = [load_json(line) for line in data.decode("utf-8-sig").splitlines()]
    require(len(records)==count, "sqlCaptureCount")
    return records


def verify(root, expected):
    def raw(p, limit=2*1024*1024):
        return read_owned(root, Path(p), limit=limit)
    def read(p):
        return load_json(raw(p).decode("utf-8-sig"))
    cell = read("TestResults/rel755c8-cell.json")
    require(cell["schema"] == "REL755C8_CELL_V1" and cell["scope"] == "NONOFFICIAL_DIAGNOSTIC_ONLY" and
            all(cell.get(k) == v for k, v in expected.items()), "cell")
    result = dict(schema="REL755C8_VERIFICATION_V1", **expected, officialEligible=False,
                  scenarioOutcome=cell["scenarioOutcome"], bootstrapOutcome=cell["bootstrapOutcome"],
                  status="INCOMPLETE", correlation="REQUIRES_INDEPENDENT_RAW_LOG_REVIEW")
    if cell["bootstrapOutcome"] != "success":
        return dict(result, status="BOOTSTRAP_NOT_READY")
    leaf = cell["bootstrapReceipt"]
    require(re.fullmatch(r"bootstrap-[0-9a-f]{32}\.json", leaf), "bootstrapLeaf")
    boot=read("TestResults/LocalDbBootstrap/" + leaf)
    build, policy, version = POLICIES[cell["os"]]
    require(cell["build"] == build and cell["policy"] == policy and
            boot["sourceHeadSha"] == cell["sourceHead"] and boot["workflowSha"] == cell["checkout"] and
            boot["runId"] == cell["run"] and boot["runAttempt"] == cell["attempt"] and
            boot["status"] == "READY" and boot["mode"] == "COLD" and
            boot["imageVersion"] == cell["imageVersion"] and
            re.fullmatch(re.escape(version)+r"\.[0-9]+\.[0-9]+", boot["engineVersion"]), "bootstrap")
    if policy == "Win2025LocalDb17":
        require(boot["compatibilityPolicy"] == policy and boot["runnerBuild"] == build and
                boot["installedVersions"] == [boot["engineVersion"]] and
                boot["selectedVersion"] == boot["engineVersion"], "candidateEngine")
    result["engineVersion"] = boot["engineVersion"]

    gaps, pairs, traces = [], [], []
    folders=[x for x in (root/"TestResults/app02d2").glob("*") if NONCE.fullmatch(x.name)]
    if len(folders)!=1: return dict(result,status="SCENARIO_NOT_RUN_OR_INCOMPLETE")
    folder=folders[0]
    rel=folder.relative_to(root)
    source,run_id=cell["checkout"],folder.name
    result["fixtureRunId"]=run_id
    mode="deferred"
    require(cell["mode"] in ("phases","transport"),"arm")
    starts={p.name:p for p in folder.glob("d2-peer-*-*-start.json") if re.fullmatch(r"d2-peer-.+-[0-9a-f]{32}-start\.json",p.name)}
    ends={p.name:p for p in folder.glob("d2-peer-*-*-end.json") if re.fullmatch(r"d2-peer-.+-[0-9a-f]{32}-end\.json",p.name)}
    seen=set()
    for name,p in sorted(starts.items()):
        a=read(p.relative_to(root))
        end=name.removesuffix("-start.json")+"-end.json"
        if end not in ends:
            gaps.append("missingEnd:"+a["id"])
            continue
        b=read(ends.pop(end).relative_to(root))
        require(a["schema"]==b["schema"]=="D2_PEER_CLIENT_V1" and a["phase"]=="start" and b["phase"]=="end"
                and all(a[k]==b[k] for k in FIELDS+("startedUtc",)) and a["source"]==source and a["runId"]==run_id
                and NONCE.fullmatch(a["id"]) and a["id"] not in seen and a["timeoutMs"]==b["timeoutMs"]==3000
                and utc(a["startedUtc"])<=utc(b["endedUtc"]),"clientPair")
        seen.add(a["id"])
        pairs.append(b)
        pth=rel/f'rel755c7-{a["direction"]}-{a["id"]}.json'
        if not (root/pth).is_file(): gaps.append("missingTrace:"+a["id"]); continue
        trace=inspect_trace(read(pth),b,mode)
        traces.append(trace)
        if trace["missing"] or trace["dropped"]: gaps.append("incompleteTrace:"+a["id"])
        if b["outcome"] in ("RESPONSE_PARSED","HTTP_TIMEOUT","HTTP_TRANSPORT_FAILURE") and not trace["transportComplete"]: gaps.append("transportUnboundOrIncomplete:"+a["id"])
    if ends: gaps.append("orphanEnd")
    trace_files=list(folder.glob("rel755c7-*-*.json"))
    trace_files=[p for p in trace_files if not p.name.endswith("-flush.json")]
    if len(trace_files)!=len(traces): gaps.append("orphanTrace")
    scopes={p["direction"] for p in pairs}
    flushes=list(folder.glob("rel755c7-*-flush.json"))
    flushed=set()
    for f in flushes:
        row=read(f.relative_to(root))
        scope=row["direction"]
        require(row["schema"]=="REL755C7_FLUSH_V1" and row["source"]==source and row["runId"]==run_id and
                row["mode"]==mode and scope not in flushed and type(row["dropped"]) is int and row["dropped"]>=0,"flush")
        flushed.add(scope)
        count=sum(p["direction"]==scope for p in pairs)
        if row["dropped"] or row["traceCount"]!=count or row["deferredCount"]!=(2*count if mode=="deferred" else 0): gaps.append("flushIncomplete:"+scope)
    if scopes-flushed: gaps.append("missingFlush")
    for t in traces:
        gaps.extend(g+":"+t["id"] for g in attribution_gaps(t,cell["mode"]))
    sql_pairs={p["id"]:p for p in pairs if p["route"] in SQL_ROUTES}
    capture_files=list(folder.glob("rel755c8-api-*-capture.json"))
    sql_rows={}
    sql_captures=[]
    for path in capture_files:
        capture=read(path.relative_to(root))
        cid=capture["captureId"]
        require(capture["schema"]=="REL755C8_API_CAPTURE_V1" and capture["source"]==source and capture["runId"]==run_id and
            NONCE.fullmatch(cid) and path.name==f"rel755c8-api-{cid}-capture.json" and capture["eof"] is True and
            type(capture["apiPid"]) is int and capture["apiPid"]>0 and type(capture["dropped"]) is int and capture["dropped"]>=0,"sqlCapture")
        records=read_sql_capture_records(root, rel/f"rel755c8-api-{cid}.ndjson", capture["count"])
        sql_captures.append(capture)
        if capture["dropped"]: gaps.append("sqlCaptureDropped:"+cid)
        for row in records:
            require(row["apiPid"]==capture["apiPid"],"sqlCapturePid")
            ident=row["id"]
            if ident not in sql_pairs:
                gaps.append("sqlOrphan:"+ident)
                continue
            key=(ident,row["schema"])
            require(key not in sql_rows,"duplicateSqlWitness")
            sql_rows[key]=row
            gaps.extend(g+":"+ident for g in inspect_sql(row,sql_pairs[ident]))
    for ident,p in sql_pairs.items():
        if (ident,"REL755C8_SQL_TRACE_V1") not in sql_rows:
            gaps.append(("sqlAbortOnly:" if (ident,"REL755C8_SQL_ABORT_V1") in sql_rows else "sqlNotObserved:")+ident)
    result.update(clientPairs=len(pairs),traces=traces,gaps=gaps,flushScopes=sorted(flushed),
        sqlCaptureCount=len(sql_captures),sqlWitnessCount=len(sql_rows),sqlAborts=sum(schema=="REL755C8_SQL_ABORT_V1" for _,schema in sql_rows),
        sqlAttribution="REQUIRES_INDEPENDENT_RAW_JOB_LOG_REVIEW")
    if (folder/"sql-review.json").exists():
        sql=read(rel/"sql-review.json")
        require(sql["source"]==source and sql["runId"]==run_id,"sqlSource")
        result.update(cases=len(sql["cases"]),passedCases=sum(c["status"]=="PASS" for c in sql["cases"]))
    if cell["scenarioOutcome"]!="success": return dict(result,status="SCENARIO_FAILED_OR_NOT_RUN")
    require(result.get("cases")==result.get("passedCases")==36 and
        sum(len(c["comparisons"]) for c in sql["cases"])==1860 and
        all(c["comparisons"] and all(x["expected"]==x["actual"] and x["diff"] is None for x in c["comparisons"]) for c in sql["cases"]), "sqlOracle")
    junit=raw(Path("web/test-results-app02d2")/run_id/"junit.xml")
    require(b"<!DOCTYPE" not in junit.upper() and b"<!ENTITY" not in junit.upper(),"xml")
    j=ET.fromstring(junit)
    require(j.tag=="testsuites" and j.get("tests")=="12" and all(j.get(k)=="0" for k in ("failures","errors","skipped")) and
            len(j.findall("./testsuite/testcase"))==12 and hashlib.sha256(junit).hexdigest()==sql["browserReportSha256"].lower(),"browser")
    canonical=[p for p in pairs if not p["direction"].startswith("early-")]
    if len(canonical)!=218 or len([p for p in canonical if p["direction"]=="initial" and p["route"]=="C1_SESSION"])!=2:
        gaps.append("canonicalClientInventory")
    expected_scopes={f"early-{code}-{slot}" for code in ("D2-UPGRADE","D2-02","D2-03","D2-04","D2-05","D2-06","D2-17") for slot in ("A","B")}
    actual_scopes={p["direction"] for p in pairs if p["direction"].startswith("early-")}
    if actual_scopes!=expected_scopes: gaps.append("earlyScopes")
    for scope in expected_scopes:
        actual=[p for p in pairs if p["direction"]==scope]
        for route in ("C1_SHIP_TO","C2_DRAFT","C2_CONFIRM","C2_RESERVE"):
            if sum(p["route"]==route for p in actual)!=1: gaps.append("earlyRoute:"+scope+":"+route)
        if scope.startswith("early-D2-05-") and sum(p["route"]=="D2_POST" for p in actual)!=1: gaps.append("earlyOrigin:"+scope)
        startup=read(rel/f"d2-peer-{scope}-startup.json")
        require(startup==dict(schema="REL755C8_CLIENT_ONLY_V1",source=source,runId=run_id,direction=scope,externalObservers=0),"earlyClientOnly")
    if len([p for p in pairs if p["route"]=="LOCAL_DROP_ACK" and p["outcome"]=="HTTP_TRANSPORT_FAILURE"])!=2: gaps.append("localAckInventory")
    return dict(result,status="SCENARIO_PASS_DIAGNOSTICS_INCOMPLETE" if gaps else "SCENARIO_PASS_RAW_REVIEW_PENDING")

def main():
    expected=dict(zip(("sourceHead","baseSha","checkout","run","attempt","scenario","os","mode"),
        (os.environ[k] for k in ("SOURCE_HEAD","BASE_SHA","GITHUB_SHA","GITHUB_RUN_ID","GITHUB_RUN_ATTEMPT","SCENARIO","EXPECTED_OS","RECEIPT_MODE"))))
    try: result=verify(Path.cwd(),expected)
    except (OSError,ValueError,TypeError,KeyError,AttributeError,IndexError,ET.ParseError) as ex:
        result=dict(schema="REL755C8_VERIFICATION_V1",**expected,officialEligible=False,status="EVIDENCE_REJECTED",errorType=type(ex).__name__)
    with Path("TestResults/rel755c8-verification.json").open("x",encoding="utf-8") as f: json.dump(result,f,indent=2)
    print(result["status"])
    return 0 if result["status"]=="SCENARIO_PASS_RAW_REVIEW_PENDING" else 1

if __name__=="__main__": sys.exit(main())
