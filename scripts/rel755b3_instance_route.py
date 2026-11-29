"""Non-official, fail-closed instance route feasibility receipts."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re

PARENT = "2e8723d5de2e0a9222b4d92499f18ac9aac962d4"
SCOPE = "PREMERGE_EARLY_STARTUP_DIAGNOSTIC_ONLY_NOT_OFFICIAL"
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
    check(r["schema"] == "REL755B3_INSTANCE_ROUTE_V1" and r["scope"] == SCOPE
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


def load(path):
    check(path.is_file() and not path.is_symlink() and path.stat().st_size <= 524288, "receipt-file")
    return json.loads(path.read_bytes())

def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def summarize(root, identity):
    inventory, invalid = [], []
    names = {f"rel755b3-{identity['runId']}-{identity['runAttempt']}-{a}-{i}": (a,i) for a,i in CELLS}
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
            inventory.append(dict(arm=cell[0],iteration=cell[1],status=status,phase=r.get("phase"),
                                  failure=r.get("failure"),cleanupFailure=r.get("cleanupFailure"),
                                  originalPhysicalBytes=(((r.get("originalVolume") or {}).get("sector")) or {}).get("maxPhysicalBytes"),
                                  targetPhysicalBytes=(((r.get("targetVolume") or {}).get("sector")) or {}).get("maxPhysicalBytes"),
                                  routeSha256=sha(p/"route.json"),bootstrapSha256=h,earlyStartup=startup))
        except (ValueError,TypeError,KeyError,AttributeError,OSError) as exc:
            reason = str(exc) if type(exc) is ValueError and re.fullmatch("[a-z-]+",str(exc)) else "malformed-receipt"
            invalid.append(dict(arm=cell[0],iteration=cell[1],reason=reason))
    ready = sum(x["status"] == "READY" for x in inventory)
    complete = sum(bool((x.get("earlyStartup") or {}).get("evidenceComplete")) for x in inventory)
    return dict(schema="REL755B3_SUMMARY_V1",scope=SCOPE,parentSha=PARENT,**identity,
                planned=4,valid=len(inventory),ready=ready,evidenceComplete=complete,officialEligible=False,causalRemediationProven=False,
                disposition="EARLY_STARTUP_EVIDENCE_CAPTURED" if complete==4 and not invalid else "INCOMPLETE_OR_FAILED",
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
    return 0 if summary["disposition"] == "EARLY_STARTUP_EVIDENCE_CAPTURED" and summary["ready"] == 4 else 1

if __name__ == "__main__":
    raise SystemExit(main())
