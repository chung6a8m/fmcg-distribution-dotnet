"""Non-official, fail-closed instance route feasibility receipts."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re

PARENT = "eea240c3d6d4547814eb1b6d9a86cff54eab67ff"
SCOPE = "PREMERGE_STARTUP_TAIL_DIAGNOSTIC_ONLY_NOT_OFFICIAL"
ARMS = ("control", "instance-mount")
CELLS = [(a, i) for a in ARMS for i in (1, 2)]
DBS = ("master", "model", "msdb", "tempdb")
FLAGS = ("createdNewDisk", "newDiskVerified", "formatVerified", "mountAttempted",
         "mountVerified", "childRouteVerified", "mountRemoved")

def check(ok, code):
    if not ok:
        raise ValueError(code)

def volume(v):
    check(v["status"] == "OK" and re.fullmatch("[a-f0-9]{64}", v["volumeIdentitySha256"]), "volume")
    s = v["sector"]
    fields = tuple(s[k] for k in ("logicalBytes", "physicalAtomicityBytes",
                                  "physicalPerformanceBytes", "effectiveAtomicityBytes", "maxPhysicalBytes"))
    l,a,p,e,m = fields
    check(s["status"] == "OK" and all(type(x) is int and 512 <= x <= 1048576 and not x & (x-1) for x in fields)
          and l <= min(a,p,e) and e <= a and m == max(a,p), "sector")
    return v["volumeIdentitySha256"], fields

def validate(r, b, h, cell, identity):
    check(r["schema"] == "REL755B8_INSTANCE_ROUTE_V1" and r["scope"] == SCOPE
          and r["parentSha"] == PARENT and (r["arm"],r["iteration"]) == cell
          and type(r["iteration"]) is int and r["osBuild"] == 20348
          and all(r[k] == v for k,v in identity.items()), "identity")
    if b is not None:
        check(r["bootstrapSha256"] == h and all(b[k] == v for k,v in identity.items()), "bootstrap-binding")
    else:
        check(r["bootstrapSha256"] is None, "missing-bootstrap")
    if r["disposition"] == "INCOMPLETE":
        check(bool(r.get("failure") or r.get("cleanupFailure")), "missing-failure")
        return "INCOMPLETE"
    check(r["disposition"] in ("READY","BOOTSTRAP_FAILED") and r["phase"] == "COMPLETE"
          and not r["failure"] and not r["cleanupFailure"] and r["selectedVersion"] == "15.0.4382.1"
          and re.fullmatch("[0-9.]{1,32}",r["imageVersion"])
          and all(r[k] is True for k in ("coldVerified","coldAfterRouting","localAppDataUnchanged",
                                         "originalDirectoryRestored","cleanupVerified"))
          and r["engineDisposition"] in ("STOPPED","NOT_CREATED"), "cleanup-or-cold-proof")
    original,target,after = (volume(r[k]) for k in ("originalVolume","targetVolume","targetVolumeAfter"))
    check(target == after, "geometry-changed")
    treatment = cell[0] == "instance-mount"
    check(all(r[k] is treatment for k in FLAGS), "route-flags")
    if treatment:
        check(target[0] != original[0] and target[1][0] in (512,4096) and target[1][-1] in (512,4096)
              and r["diskDisposition"] == "ATTACHED_UNTIL_VM_DISPOSAL", "treatment-volume")
    else:
        check(target == original and r["diskDisposition"] == "NOT_CREATED", "control-volume")
    check(b is not None and b["schemaVersion"] == "CI_LOCALDB_BOOTSTRAP_V1" and b["mode"] == "COLD"
          and b["instance"] == "MSSQLLocalDB" and b["job"] == "sample"
          and b["deadlineSeconds"] == 60 and b["requireWarm"] is False
          and b["selectedVersion"] == r["selectedVersion"] and b["imageVersion"] == r["imageVersion"]
          and sum(x["stage"] == "create" for x in b["attempts"]) == 1
          and r["bootstrapStatus"] == b["status"], "bootstrap-contract")
    if r["disposition"] == "BOOTSTRAP_FAILED":
        check(b["status"] == "FAILED" and bool(b["failure"]) and r["systemFilesVerified"] is False, "bootstrap-failure")
        return "BOOTSTRAP_FAILED"
    check(b["status"] == "READY" and b["failure"] is None and b["engineVersion"] == r["selectedVersion"]
          and r["engineDisposition"] == "STOPPED" and r["systemFilesVerified"] is True, "ready-proof")
    rows = r["systemFiles"]
    check(8 <= len(rows) <= 32 and all(set(x) == {"database","volumeIdentitySha256","resolvedPathVerified"}
          and x["database"] in DBS and x["volumeIdentitySha256"] == target[0]
          and x["resolvedPathVerified"] is True for x in rows)
          and all(sum(x["database"] == db for x in rows) >= 2 for db in DBS), "system-file-proof")
    return "READY"


from datetime import datetime
FILE_NAMES = ("parent","instance","master.mdf","mastlog.ldf","model.mdf","modellog.ldf","msdbdata.mdf","msdblog.ldf","model_msdbdata.mdf","model_msdblog.ldf","model_replicatedmaster.mdf","model_replicatedmaster.ldf","tempdb.mdf","templog.ldf","error.log","error1.log","error2.log")
def stamp(s):
    t = datetime.fromisoformat(s.replace("Z","+00:00"))
    check(t.utcoffset() is not None, "timestamp")
    return t

def early(r):
    e = r["earlyStartup"]
    check(e["schema"] == "REL755B3_EARLY_STARTUP_V1", "early-schema")
    start, boot, end = (stamp(e[k]) for k in ("windowStartUtc","bootstrapEndUtc","windowEndUtc"))
    check(start <= boot <= end and (end-start).total_seconds() <= 90 and (end-boot).total_seconds() <= 10, "early-window")
    check(e["eventStatus"] in ("OK","UNAVAILABLE","CURSOR_RESET","TRUNCATED_OR_GAP")
          and e["traceStatus"] in ("OK","UNAVAILABLE","TRUNCATED"), "early-status")
    check(len(e["events"]) <= 257 and len(e["processEvents"]) <= 32, "early-cap")
    if e["eventStatus"] == "OK":
        check(type(e["eventCursor"]) is int and type(e["eventEndCursor"]) is int
              and 0 <= e["eventEndCursor"]-e["eventCursor"] == e["eventScanned"] <= 256, "event-cursor")
    seen = set()
    for event in e["events"]:
        check(set(event) == {"recordId","utc","family","eventId","level","providerPid","messageStatus","codes"}
              and event["family"] in ("LOCALDB","ENGINE","APP_ERROR","WER")
              and start <= stamp(event["utc"]) <= end
              and type(event["recordId"]) is int and e["eventCursor"] < event["recordId"] <= e["eventEndCursor"]
              and event["recordId"] not in seen and type(event["eventId"]) is int, "event-record")
        seen.add(event["recordId"])
        codes = event["codes"]
        check(set(codes) == {"sql","os","hex"} and all(type(x) is int and x >= 0 for x in codes["sql"]+codes["os"])
              and all(re.fullmatch("0x[0-9a-f]{8}",x) for x in codes["hex"]), "event-code")
    starts = set()
    stops = set()
    for event in e["processEvents"]:
        check(set(event) == {"kind","utc","pid","parentPid","exitStatus"} and start <= stamp(event["utc"]) <= end
              and type(event["pid"]) is int and event["pid"] > 0, "process-event")
        if event["kind"] == "Start":
            check(event["pid"] not in starts and event["exitStatus"] is None and type(event["parentPid"]) is int, "process-start")
            starts.add(event["pid"])
        else:
            check(event["kind"] == "Stop" and event["pid"] not in stops and event["parentPid"] is None
                  and type(event["exitStatus"]) is int and 0 <= event["exitStatus"] <= 4294967295, "process-stop")
            stops.add(event["pid"])
    for phase in ("before","after"):
        rows = e[phase]
        check(e[phase+"Status"] in ("OK","UNAVAILABLE","NOT_RUN"), "file-phase-status")
        if e[phase+"Status"] != "OK":
            check(not rows, "partial-file-inventory")
            continue
        check([x["name"] for x in rows] == list(FILE_NAMES), "file-inventory")
        for x in rows:
            check(x["state"] in ("PRESENT","MISSING","UNSAFE_DIRECT"), "file-state")
            if x["state"] == "PRESENT":
                check(type(x["sameFinalPath"]) is bool, "file-route")
                if x["sameFinalPath"]:
                    hashes = [x[p]["FinalPathSha256"] for p in ("directAttributes","logicalAttributes")]
                    check(all(re.fullmatch("[a-f0-9]{64}",h) for h in hashes) and hashes[0]==hashes[1], "file-path-digest")
                    for p in ("direct","logical"):
                        a=x[p]
                        check(type(a["read"]) is int and type(a["write"]) is int and a["attributes"]["Win32"] == 0
                              and a["acl"]["status"] in ("OK","UNAVAILABLE"), "file-access")
                if x["name"] == "parent" and r["arm"] == "instance-mount":
                    check(x["mountObject"] is not None, "mount-object")
    before = e["before"]
    after = e["after"]
    check(all(x["state"] == "MISSING" for x in before[1:]), "early-cold")
    if before and r["arm"]=="instance-mount":
        check(before[0]["state"]=="PRESENT", "mount-parent-missing")
    present = {x["name"]:x for x in after if x["state"] == "PRESENT"}
    bootstrap_files={x["file"]:x for x in r["filesAfter"]}
    check(set(bootstrap_files)==set(FILE_NAMES)-{"parent","instance","tempdb.mdf","templog.ldf"}, "bootstrap-file-inventory")
    log_present = bootstrap_files["error.log"]["status"]=="PRESENT"
    if r["disposition"]=="READY":
        check(log_present and all(bootstrap_files[n]["status"]=="PRESENT" for n in FILE_NAMES[2:8]), "ready-file-inventory")
    access_difference = [x["name"] for x in e["before"]+after if x["state"]=="PRESENT" and
                         (not x["sameFinalPath"] or any(x[p][k] != x[q][k] for p,q in [("direct","logical")] for k in ("read","write")))]
    event_complete = e["eventStatus"] == "OK" and all(x["messageStatus"] == "OK" for x in e["events"])
    process_complete = e["traceStatus"] == "OK" and bool(starts) and stops <= starts and (r["disposition"]=="READY" or starts==stops)
    mount_complete = r["arm"] != "instance-mount" or (bool(before) and before[0].get("mountObject",{}).get("attributes",{}).get("ReparseTag")==2684354563 and before[0].get("sameFinalPath") is True)
    files_complete = e["beforeStatus"]==e["afterStatus"]=="OK" and mount_complete and all(x["state"] != "UNSAFE_DIRECT" for x in e["before"]+after) and all(
        not x["sameFinalPath"] or all(x[p]["acl"]["status"]=="OK" for p in ("direct","logical"))
        for x in e["before"]+after if x["state"]=="PRESENT")
    return dict(eventStatus=e["eventStatus"],traceStatus=e["traceStatus"],eventCount=len(e["events"]),
                startedPids=sorted(starts),stoppedPids=sorted(stops),exitStatuses=[x["exitStatus"] for x in e["processEvents"] if x["kind"]=="Stop"],
                errorLogPresent=log_present,errorLogPresentAfterStop="error.log" in present,accessDifference=sorted(set(access_difference)),
                numericEventCodes=[dict(family=x["family"],eventId=x["eventId"],codes=x["codes"]) for x in e["events"]],
                evidenceComplete=event_complete and process_complete and files_complete)



def native(r, identity):
    n = r["nativeIo"]
    if n is None:
        return dict(complete=False,status=r["nativeCaptureStatus"],failedOpens=[],engineExits=[],logs=[])
    keys={"schema","nonce","arm","iteration","sourceHeadSha","workflowSha","runId","runAttempt","status","hresult","errorStage","errorKind",
          "sessionId","captureStartUtc","readyUtc","bootstrapEndUtc","captureEndUtc","armed","stopSeen","stopped","drained",
          "eventsLost","sourceEventsLost","canaryPaired","canaryCollisions","engineOverflow","holdOverflow","openOverflow","irpCollisions",
          "outsideScopeCreates","engines","opens","desiredAccessAvailable","routeCanaryAnchor","aliasForms","routeCanaries","coverage","outsideFamilies","prelog","startup","tail"}
    check(set(n)==keys and n["schema"]=="REL755B8_NATIVE_IO_V1" and re.fullmatch("[a-f0-9]{32}",n["nonce"])
          and (n["arm"],n["iteration"])==(r["arm"],r["iteration"]) and all(n[k]==v for k,v in identity.items()),"native-identity")
    check(n["errorStage"] is None or n["errorStage"] in ("SESSION_CREATE","ENABLE_KERNEL","ATTACH_SOURCE","PROCESS_CONSUMER","POLL_AND_CANARY","CAPTURE_WINDOW","STOP_AND_DRAIN"),"error-stage")
    check(n["errorKind"] is None or re.fullmatch("[A-Za-z][A-Za-z0-9]{0,63}Exception",n["errorKind"]),"error-kind")
    check(n["status"] in ("OK","PARTIAL","UNAVAILABLE") and n["status"]==r["nativeCaptureStatus"]
          and n["desiredAccessAvailable"] is False,"native-status")
    start,end=stamp(n["captureStartUtc"]),stamp(n["captureEndUtc"])
    check(start<=end and (end-start).total_seconds()<=120, "native-window")
    ready=stamp(n["readyUtc"]) if n["readyUtc"] else None
    boot=stamp(n["bootstrapEndUtc"]) if n["bootstrapEndUtc"] else None
    if ready and boot:
        check(start<=ready<=boot<=end and (boot-ready).total_seconds()<=70, "native-bootstrap-window")
    forms={"DOS","GUID","DEVICE","OTHER"}
    check(n["routeCanaryAnchor"] in ("EXACT_PARENT","ANCESTOR") and
          (r["arm"]!="instance-mount" or n["routeCanaryAnchor"]=="EXACT_PARENT") and
          set(n["aliasForms"])=={"DOS","GUID","DEVICE"} and len(n["aliasForms"])==3, "route-aliases")
    canaries=n["routeCanaries"]
    check([x["requested"] for x in canaries]==["LOGICAL","DIRECT","GUID"],"canary-inventory")
    for x in canaries:
        check(set(x)=={"requested","paired","observedForms"} and type(x["paired"]) is bool and
              len(x["observedForms"])==len(set(x["observedForms"])) and set(x["observedForms"]) <= forms and
              bool(x["observedForms"])==x["paired"],"canary-proof")
    check(n["canaryPaired"]==all(x["paired"] for x in canaries),"canary-binding")
    check(len(n["engines"])<=16 and len(n["opens"])<=8704, "native-cap")
    pids={}
    exits=[]
    for e in n["engines"]:
        check(set(e)=={"pid","startUtc","parentPid","stopUtc","etwExitStatus","handleMatchCount","handle"}
              and type(e["pid"]) is int and e["pid"]>0 and e["pid"] not in pids
              and start<=stamp(e["startUtc"])<=end and type(e["handleMatchCount"]) is int,"native-engine")
        pids[e["pid"]]=e
        if e["stopUtc"]:
            check(stamp(e["startUtc"])<=stamp(e["stopUtc"])<=end and type(e["etwExitStatus"]) is int
                  and 0<=e["etwExitStatus"]<=0xffffffff,"etw-exit")
        else: check(e["etwExitStatus"] is None,"etw-exit-missing")
        h=e["handle"]
        if h is not None:
            check(set(h)=={"pid","creationUtc","status","exitCode","exitUtc","win32"} and h["pid"]==e["pid"]
                  and e["handleMatchCount"]==1 and abs((stamp(h["creationUtc"])-stamp(e["startUtc"])).total_seconds())<=0.5
                  and h["status"] in ("EXITED","RUNNING","UNAVAILABLE"),"handle-identity")
            if h["status"]=="EXITED":
                check(type(h["exitCode"]) is int and 0<=h["exitCode"]<=0xffffffff and stamp(h["creationUtc"])<=stamp(h["exitUtc"])<=end,
                      "handle-exit")
                if e["etwExitStatus"] is not None: check(e["etwExitStatus"]==h["exitCode"],"exit-disagreement")
            else: check(h["exitCode"] is None and h["exitUtc"] is None,"handle-not-exited")
        else: check(e["handleMatchCount"]!=1,"missing-handle")
        exits.append(dict(pid=e["pid"],etwExitStatus=e["etwExitStatus"],handle=h))
    failed=[]
    for i,o in enumerate(n["opens"],1):
        check(set(o)=={"sequence","pid","startUtc","family","createOptions","shareAccess","createDisposition","fileAttributes","desiredAccess","endUtc","ntStatus","pathForm"}
              and o["sequence"]==i and o["pid"] in pids and o["family"] in (*FILE_NAMES[2:],"INSTANCE","OTHER_IN_INSTANCE")
              and o["pathForm"] in forms and o["desiredAccess"] is None and all(type(o[k]) is int and 0<=o[k]<=0xffffffff for k in ("createOptions","shareAccess","createDisposition","fileAttributes")),
              "native-open")
        engine=pids[o["pid"]]
        check(stamp(engine["startUtc"])<=stamp(o["startUtc"])<=end and (not engine["stopUtc"] or stamp(o["startUtc"])<=stamp(engine["stopUtc"])), "open-pid-window")
        if o["ntStatus"] is not None:
            check(type(o["ntStatus"]) is int and 0<=o["ntStatus"]<=0xffffffff and stamp(o["startUtc"])<=stamp(o["endUtc"])<=end,"open-end")
            if o["ntStatus"] & 0x80000000: failed.append(o)
        else: check(o["endUtc"] is None,"unpaired-end")
    from collections import Counter
    retained=Counter((o["pid"],o["family"]) for o in n["opens"])
    retained_status=Counter((o["pid"],o["family"],o["ntStatus"]) for o in n["opens"] if o["ntStatus"] is not None)
    coverage={}
    for b in n["coverage"]:
        key=(b["pid"],b["family"])
        check(set(b)=={"pid","family","started","paired","retained","omitted","unpaired","statuses"} and
              key not in coverage and b["pid"] in pids and b["family"] in (*FILE_NAMES[2:],"INSTANCE","OTHER_IN_INSTANCE") and
              all(type(b[k]) is int and b[k]>=0 for k in ("started","paired","retained","omitted","unpaired")) and
              b["started"]>0 and b["retained"]==min(32,b["started"])==retained[key] and
              b["started"]==b["retained"]+b["omitted"]==b["paired"]+b["unpaired"] and len(b["statuses"])<=32,"coverage-bucket")
        counts={}
        for st in b["statuses"]:
            check(set(st)=={"ntStatus","count"} and type(st["ntStatus"]) is int and 0<=st["ntStatus"]<=0xffffffff and
                  st["ntStatus"] not in counts and type(st["count"]) is int and st["count"]>0,"coverage-status")
            counts[st["ntStatus"]]=st["count"]
        check(sum(counts.values())<=b["paired"] and (n["openOverflow"]!=0 or sum(counts.values())==b["paired"]) and
              all(counts.get(status,0)>=count for (pid,family,status),count in retained_status.items() if (pid,family)==key),"coverage-accounting")
        coverage[key]=b
    check(len(coverage)<=272 and set(retained)==set(coverage),"coverage-inventory")
    outside={}
    for x in n["outsideFamilies"]:
        key=(x["pid"],x["family"],x["pathForm"])
        check(set(x)=={"pid","family","pathForm","count"} and key not in outside and x["pid"] in pids and
              x["family"] in (*FILE_NAMES[2:],"OTHER") and x["pathForm"] in forms and type(x["count"]) is int and x["count"]>0,"outside-family")
        outside[key]=x["count"]
    check(len(outside)<=1024 and sum(outside.values())==n["outsideScopeCreates"],"outside-accounting")
    logs=r["logOpenErrors"]
    check([x["name"] for x in logs]==["error.log","error1.log","error2.log"],"log-inventory")
    for log in logs:
        check(set(log)=={"name","status","bytesRead","rows","hresult"} and type(log["bytesRead"]) is int and 0<=log["bytesRead"]<=65536
              and len(log["rows"])<=64,"log-shape")
        for row in log["rows"]:
            check(set(row)=={"sql","severity","state","line","fileFamily","osError","detailStatus"} and row["sql"] in (17204,5120)
                  and row["fileFamily"] in (*FILE_NAMES[2:],"OUTSIDE_OR_UNKNOWN") and row["detailStatus"] in ("PARSED","UNMATCHED")
                  and (row["osError"] is None or type(row["osError"]) is int and 0<=row["osError"]<=0xffffffff)
                  and (row["detailStatus"]=="PARSED")== (row["osError"] is not None),"log-row")
    engine_ok=bool(pids) and all(e["handle"] is not None and
        (e["handle"]["status"]=="EXITED" or r["disposition"]=="READY" and e["handle"]["status"]=="RUNNING") for e in pids.values())
    complete=(n["status"]=="OK" and ready is not None and boot is not None and
        all(n[k] is True for k in ("armed","canaryPaired","stopSeen","stopped","drained")) and
        all(n[k]==0 for k in ("eventsLost","sourceEventsLost","canaryCollisions","engineOverflow","holdOverflow","openOverflow","irpCollisions")) and
        engine_ok and any(b["family"] in FILE_NAMES[2:] and b["paired"]>0 for b in coverage.values()) and
        all(b["unpaired"]==0 for b in coverage.values()) and all(o["ntStatus"] is not None for o in n["opens"]) and
        all(x["status"] in ("OK","MISSING") and all(y["detailStatus"]=="PARSED" for y in x["rows"]) for x in logs))
    prelog = validate_prelog(n, pids, start, end)
    from rel755b8_startup_attribution import validate_startup
    prelog["complete"] = prelog["complete"] and n["status"]=="OK" and engine_ok and all(n[k] is True for k in ("armed","canaryPaired","stopSeen","stopped","drained")) and all(n[k]==0 for k in ("eventsLost","sourceEventsLost","canaryCollisions","engineOverflow","holdOverflow"))
    startup = validate_startup(n, pids, start, end, prelog)
    from rel755b8_tail import validate_tail
    tail = validate_tail(n, pids, start, end, ready, startup)
    return dict(complete=complete,status=n["status"],prelog=prelog,startup=startup,tail=tail,canaryPaired=n["canaryPaired"],eventsLost=n["eventsLost"],
                sourceEventsLost=n["sourceEventsLost"],openCount=len(n["opens"]),paired=sum(x["ntStatus"] is not None for x in n["opens"]),
                failedOpens=failed,engineExits=exits,logs=logs,outsideScopeCreates=n["outsideScopeCreates"],
                routeCanaryAnchor=n["routeCanaryAnchor"],routeCanaries=canaries,aliasForms=n["aliasForms"],coverage=n["coverage"],outsideFamilies=n["outsideFamilies"],
                totalCreates=sum(b["started"] for b in coverage.values()),totalPaired=sum(b["paired"] for b in coverage.values()),
                sampledOut=sum(b["omitted"] for b in coverage.values()))


def validate_prelog(n, engines, start, end):
    p=n["prelog"]
    counters=("processOverflow","overflow","collisions","rawUnavailable","objectOverflow","objectReuse","bridged","bridgeChanged","bridgeWithoutCreate","bridgeUnknownName")
    check(set(p)=={"schema","negativeCanary","processes","groups",*counters} and p["schema"]=="REL755B8_PRELOG_V1"
          and all(type(p[k]) is int and p[k]>=0 for k in counters)
          and p["bridgeChanged"]<=p["bridged"] and p["bridgeUnknownName"]<=p["bridged"],"prelog-shape")
    processes={}
    for e in p["processes"]:
        check(set(e)=={"pid","parentPid","role","relation","startUtc","stopUtc","exitCode"} and type(e["pid"]) is int and e["pid"]>0 and e["pid"] not in processes
              and type(e["parentPid"]) is int and start<=stamp(e["startUtc"])<=end
              and e["role"] in ("LAUNCHER","ENGINE","LOCALDB_TOOL","OTHER_DESCENDANT") and e["relation"] in ("ROOT","DESCENDANT","SESSION_ONLY"),"prelog-process")
        if e["stopUtc"] is not None:
            check(stamp(e["startUtc"])<=stamp(e["stopUtc"])<=end and type(e["exitCode"]) is int and 0<=e["exitCode"]<=0xffffffff,"prelog-exit")
        else: check(e["exitCode"] is None,"prelog-exit-missing")
        processes[e["pid"]]=e
    roots=[e for e in processes.values() if e["relation"]=="ROOT"]
    check(1<=len(processes)<=128 and len(roots)==1 and roots[0]["role"]=="LAUNCHER" and roots[0]["parentPid"]==0,"prelog-root")
    for e in processes.values():
        if e["relation"]=="DESCENDANT":
            parent=processes.get(e["parentPid"])
            check(parent is not None and parent["pid"]!=e["pid"] and parent["relation"]!="SESSION_ONLY" and stamp(parent["startUtc"])<=stamp(e["startUtc"])
                  and (parent["stopUtc"] is None or stamp(parent["stopUtc"])>=stamp(e["startUtc"])),"prelog-lineage")
        elif e["relation"]=="SESSION_ONLY": check(e["role"] in ("ENGINE","LOCALDB_TOOL"),"prelog-session")
    epids={e["pid"] for e in processes.values() if e["role"]=="ENGINE"}
    engine_binding=epids==set(engines) and all(processes[pid]["startUtc"]==e["startUtc"] and processes[pid]["stopUtc"]==e["stopUtc"] and processes[pid]["exitCode"]==e["etwExitStatus"] for pid,e in engines.items())
    keys=set(); total=paired=engine_creates=engine_system=engine_log=0
    scopes={"INSTANCE","ROUTE_VOLUME","OUTSIDE","UNKNOWN"}; families={*FILE_NAMES[2:],"INSTANCE","OTHER_IN_INSTANCE","OTHER"}
    forms={"DOS","GUID","DEVICE","OTHER"}
    for g in p["groups"]:
        check(set(g)=={"pid","raw","normalized","started","paired","unpaired","firstCreateUtc","lastCreateUtc","firstFailureUtc","statuses"}
              and g["pid"] in processes and all(type(g[k]) is int and g[k]>=0 for k in ("started","paired","unpaired")) and g["started"]>0
              and g["started"]==g["paired"]+g["unpaired"],"prelog-group")
        key=[g["pid"]]
        for label in ("raw","normalized"):
            c=g[label]
            check(set(c)=={"scope","family","form"} and c["scope"] in scopes and c["family"] in families and c["form"] in forms,"prelog-classification")
            check(c["scope"]=="INSTANCE" or c["family"] not in ("INSTANCE","OTHER_IN_INSTANCE"),"prelog-classification-scope")
            key.extend((c["scope"],c["family"],c["form"]))
        check(tuple(key) not in keys,"prelog-duplicate");keys.add(tuple(key))
        e=processes[g["pid"]]
        check(stamp(e["startUtc"])<=stamp(g["firstCreateUtc"])<=stamp(g["lastCreateUtc"])<=end
              and (e["stopUtc"] is None or stamp(g["lastCreateUtc"])<=stamp(e["stopUtc"])),"prelog-window")
        seen=set(); count=0; failure=False
        for st in g["statuses"]:
            check(set(st)=={"ntStatus","count"} and type(st["ntStatus"]) is int and 0<=st["ntStatus"]<=0xffffffff and st["ntStatus"] not in seen
                  and type(st["count"]) is int and st["count"]>0,"prelog-status")
            seen.add(st["ntStatus"]);count+=st["count"];failure |= bool(st["ntStatus"]&0x80000000)
        check(len(seen)<=64 and count<=g["paired"] and (p["overflow"] or count==g["paired"]),"prelog-accounting")
        check((g["firstFailureUtc"] is not None)==failure or p["overflow"]>0,"prelog-failure")
        if g["firstFailureUtc"]: check(stamp(g["firstCreateUtc"])<=stamp(g["firstFailureUtc"])<=end,"prelog-failure-window")
        total+=g["started"];paired+=g["paired"]
        if g["pid"] in epids:
            engine_creates+=g["started"]
            if any(g[k]["scope"] in ("INSTANCE","ROUTE_VOLUME") and g[k]["family"] in FILE_NAMES[2:-3] for k in ("raw","normalized")):engine_system+=g["started"]
            if any(g[k]["scope"] in ("INSTANCE","ROUTE_VOLUME") and g[k]["family"] in FILE_NAMES[-3:] for k in ("raw","normalized")):engine_log+=g["started"]
    check(len(keys)<=2048,"prelog-cap")
    neg=p["negativeCanary"]
    check(set(neg)=={"win32","rows","overflow"} and (neg["win32"] is None or neg["win32"]==2) and type(neg["overflow"]) is int and neg["overflow"]>=0 and len(neg["rows"])<=32,"negative-canary")
    negative_paired=False
    for row in neg["rows"]:
        check(set(row)=={"pathForm","startUtc","endUtc","ntStatus"} and row["pathForm"] in forms and start<=stamp(row["startUtc"])<=end,"negative-row")
        if row["ntStatus"] is not None:
            check(type(row["ntStatus"]) is int and 0<=row["ntStatus"]<=0xffffffff and stamp(row["startUtc"])<=stamp(row["endUtc"])<=end,"negative-status")
            negative_paired |= row["ntStatus"] in (0xc0000034,0xc000000f)
        else: check(row["endUtc"] is None,"negative-unpaired")
    ready=stamp(n["readyUtc"]) if n["readyUtc"] else None
    negative_ok=neg["win32"]==2 and negative_paired and neg["overflow"]==0 and ready is not None and all(
        row["ntStatus"] in (0xc0000034,0xc000000f) and row["endUtc"] is not None and stamp(row["endUtc"])<=ready for row in neg["rows"])
    from rel755b8_startup_attribution import reconcile_ledgers
    reconciliation=reconcile_ledgers(n,epids)
    complete=engine_binding and bool(epids) and engine_creates>0 and total==paired and negative_ok and reconciliation["matches"] and all(p[k]==0 for k in ("processOverflow","overflow","collisions","rawUnavailable","objectOverflow"))
    return dict(complete=complete,engineBinding=engine_binding,totalCreates=total,totalPaired=paired,engineCreates=engine_creates,
                engineSystemFileCreates=engine_system,engineLogCreates=engine_log,negativeCanaryPaired=negative_ok,reconciliation=reconciliation,
                processes=p["processes"],groups=p["groups"],negativeCanary=neg,**{k:p[k] for k in counters})

def load(path):
    check(path.is_file() and not path.is_symlink() and path.stat().st_size <= 8388608, "receipt-file")
    return json.loads(path.read_bytes())

def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def summarize(root, identity):
    inventory, invalid = [], []
    names = {f"rel755b8-{identity['runId']}-{identity['runAttempt']}-{a}-{i}": (a,i) for a,i in CELLS}
    if root.is_dir() and set(p.name for p in root.iterdir()) - names.keys():
        invalid.append(dict(reason="unexpected-artifact"))
    for name,cell in names.items():
        p = root / name
        try:
            check(p.is_dir() and not p.is_symlink() and {f.name for f in p.iterdir()} in
                  ({"route.json"},{"route.json","bootstrap.json"}), "missing-or-unexpected-inventory")
            r = load(p/"route.json")
            bp = p/"bootstrap.json"
            b = load(bp) if bp.exists() else None
            h = sha(bp) if b is not None else None
            status = validate(r,b,h,cell,identity)
            startup = early(r) if status != "INCOMPLETE" else None
            witness = native(r,identity) if status != "INCOMPLETE" else dict(complete=False,status=r.get("nativeCaptureStatus"),setupIncomplete=True)
            inventory.append(dict(arm=cell[0],iteration=cell[1],status=status,phase=r.get("phase"),
                                  failure=r.get("failure"),cleanupFailure=r.get("cleanupFailure"),
                                  originalPhysicalBytes=(((r.get("originalVolume") or {}).get("sector")) or {}).get("maxPhysicalBytes"),
                                  targetPhysicalBytes=(((r.get("targetVolume") or {}).get("sector")) or {}).get("maxPhysicalBytes"),
                                  routeSha256=sha(p/"route.json"),bootstrapSha256=h,earlyStartup=startup,nativeIo=witness))
        except (ValueError,TypeError,KeyError,AttributeError,OSError) as exc:
            reason = str(exc) if type(exc) is ValueError and re.fullmatch("[a-z-]+",str(exc)) else "malformed-receipt"
            invalid.append(dict(arm=cell[0],iteration=cell[1],reason=reason))
    ready = sum(x["status"] == "READY" for x in inventory)
    complete = sum(bool((x.get("nativeIo") or {}).get("complete")) for x in inventory)
    return dict(schema="REL755B8_SUMMARY_V1",scope=SCOPE,parentSha=PARENT,**identity,
                planned=4,valid=len(inventory),ready=ready,evidenceComplete=complete,
                prelogComplete=sum(bool((x.get("nativeIo") or {}).get("prelog",{}).get("complete")) for x in inventory),
                startupWitnessComplete=sum(bool((x.get("nativeIo") or {}).get("startup",{}).get("complete")) for x in inventory),
                tailWitnessComplete=sum(bool((x.get("nativeIo") or {}).get("tail",{}).get("complete")) for x in inventory),
                registryCategoryComplete=sum(bool((x.get("nativeIo") or {}).get("tail",{}).get("registryCategoryComplete")) for x in inventory),
                officialEligible=False,causalRemediationProven=False,
                disposition="STARTUP_AND_SYSTEM_FILE_EVIDENCE_CAPTURED" if complete==4 and all((x.get("nativeIo") or {}).get("prelog",{}).get("complete") for x in inventory) and all((x.get("nativeIo") or {}).get("startup",{}).get("complete") for x in inventory) and all((x.get("nativeIo") or {}).get("tail",{}).get("complete") for x in inventory) and not invalid else "INCOMPLETE_OR_FAILED",
                cells=inventory,invalid=invalid)

def main():
    parser=argparse.ArgumentParser()
    parser.add_argument("--root",required=True,type=Path)
    parser.add_argument("--output",required=True,type=Path)
    args=parser.parse_args()
    identity=dict(sourceHeadSha=os.environ["REL75_SOURCE_SHA"],workflowSha=os.environ["GITHUB_SHA"],
                  runId=os.environ["GITHUB_RUN_ID"],runAttempt=os.environ["GITHUB_RUN_ATTEMPT"])
    check(all(re.fullmatch("[a-f0-9]{40}",identity[k]) for k in ("sourceHeadSha","workflowSha"))
          and all(re.fullmatch("[0-9]{1,20}",identity[k]) for k in ("runId","runAttempt")), "run-identity")
    summary=summarize(args.root,identity)
    args.output.parent.mkdir(parents=True,exist_ok=True)
    with args.output.open("x",encoding="utf-8") as f:
        json.dump(summary,f,indent=2)
    print(summary["disposition"], f'{summary["ready"]}/4 READY')
    return 0 if summary["disposition"] == "STARTUP_AND_SYSTEM_FILE_EVIDENCE_CAPTURED" and summary["ready"] == 4 else 1

if __name__ == "__main__":
    raise SystemExit(main())
