"""REL-75.5B experiment only: no acceptance, causal or remediation decision."""
from __future__ import annotations
import argparse, collections, hashlib, json, os, re
from pathlib import Path
import rel75_localdb_matrix as legacy
import rel755_localdb_matrix as native

PARENT="f66415729e3b6d0f5cc0e4298bc0c8be821b0498"
ARMS=("control","compatible-volume")
COUNT=12
PREFIX="rel755b"

def plan():
    return [{"arm":a,"iteration":i} for i in range(1,COUNT+1) for a in ARMS]

def require(x,code):
    if not x: raise ValueError(code)

def same_volume(a,b):
    return bool(a and b and all(a[k]==b[k] for k in ("rootDrive","volumeIdentitySha256",*native.SECTOR_KEYS)))

def inspect_cell(path,arm,i,identity):
    require(path.is_dir() and not path.is_symlink(),"ARTIFACT_LAYOUT")
    require({x.name for x in path.iterdir()} in ({"intervention.json","native"},{"intervention.json"}),"ARTIFACT_LAYOUT")
    t=native.read_native(path/"intervention.json")
    source,workflow,run,attempt=identity
    require((t["schema"],t["scope"],t["parentSha"],t["sourceHeadSha"],t["workflowSha"],t["runId"],t["runAttempt"],t["arm"],t["iteration"])==
        ("REL755B_SECTOR_INTERVENTION_V1","PREMERGE_EXPERIMENT_ONLY",PARENT,source,workflow,run,attempt,arm,i),"IDENTITY")
    require(t["osBuild"]==20348 and native.time_ms(t["startedUtc"])<=native.time_ms(t["completedUtc"]),"CONTEXT")
    original=native.volume(t["originalVolume"],before=True)
    target=native.volume(t["targetVolume"],before=True)
    row={"arm":arm,"iteration":i,"status":"INCOMPLETE","observationComplete":False,"originalVolume":original,
         "targetVolume":target,"sampleStatus":t["sampleStatus"],"setupDisposition":t["disposition"],
         "phase":t["phase"],"failure":t["failure"] if isinstance(t["failure"],str) and legacy.LABEL.fullmatch(t["failure"]) else None,
         "folderRestored":t["folderRestored"] is True}
    if t["sampleSha256"] is None or t["nativeSha256"] is None: return row
    d=path/"native"
    for name,key in (("sample.json","sampleSha256"),("native.json","nativeSha256")):
        p=d/name
        require(p.is_file() and not p.is_symlink() and p.stat().st_size<=524288 and hashlib.sha256(p.read_bytes()).hexdigest()==t[key],"INTERVENTION_DIGEST")
    obs=native.inspect_cell(d,"win22-auto",i,identity)
    row["native"]=obs; row["sampleStatus"]=obs["status"]
    if t["disposition"]!="OBSERVED": return row
    require(t["failure"] is None and t["phase"]=="COMPLETE" and all(t[k] is True for k in ("folderRestored","childFolderVerified","originalFolderUnchanged")),"INTERVENTION_GUARDS")
    require(t["selectedVersion"]==obs["selectedVersion"]=="15.0.4382.1" and t["imageVersion"]==obs["imageVersion"],"ENGINE_IMAGE_BINDING")
    require(obs["nativeEvidenceComplete"] and same_volume(target,obs["sectorBefore"]) and same_volume(target,obs["sectorAfter"]) and original and target,"ACTUAL_VOLUME_BINDING")
    keys=("createdNewDisk","newDiskVerified","formatVerified","folderRedirected")
    if arm=="control":
        require(same_volume(original,target) and all(t[k] is False for k in keys) and t["diskDisposition"]=="NOT_CREATED","CONTROL_MUTATED")
    else:
        require(original["volumeIdentitySha256"]!=target["volumeIdentitySha256"] and target["maxPhysicalBytes"] in (512,4096) and all(t[k] is True for k in keys) and t["diskDisposition"]=="ATTACHED_UNTIL_VM_DISPOSAL","TREATMENT_NOT_APPLIED")
    require(t["sampleStatus"]==obs["status"],"ORIGINAL_OUTCOME_MISMATCH")
    if obs["status"]=="READY":
        files=t["systemFiles"]
        require(t["captureStatus"]=="OK" and t["captureExitCode"]==0 and t["systemFilesVerified"] is True and isinstance(files,list) and 8<=len(files)<=32,"READY_WITHOUT_SYSTEM_FILE_PROOF")
        require(all(set(f)=={"database","volumeIdentitySha256"} and f["volumeIdentitySha256"]==target["volumeIdentitySha256"] for f in files),"SYSTEM_FILE_VOLUME_MISMATCH")
        counts=collections.Counter(f["database"] for f in files)
        require(set(counts)=={"master","model","msdb","tempdb"} and all(n>=2 for n in counts.values()),"SYSTEM_FILE_INVENTORY")
        row["systemFileCounts"]=dict(counts)
    elif obs["status"]=="BOOTSTRAP_FAILED":
        require(t["captureStatus"]=="COMMAND_FAILED" and t["captureExitCode"]==1 and t["systemFilesVerified"] is False and not t["systemFiles"],"FAILURE_DISPOSITION")
    else: return row
    row.update(status=obs["status"],observationComplete=True)
    return row

def stratify(rows):
    groups={}
    for row in rows:
        if not row.get("observationComplete"): continue
        v=row["originalVolume"]
        key=(row["native"]["imageVersion"],row["native"]["selectedVersion"],*(v[k] for k in native.SECTOR_KEYS))
        counts=groups.setdefault(key,collections.Counter())
        counts[f'{row["arm"]}:{row["status"]}']+=1
        if row["arm"]=="control" and row["status"]=="BOOTSTRAP_FAILED" and any(s[0] in (5173,5178,5179) for s in row["native"]["sqlSignatures"]):
            counts["control:sector_or_file_signature"]+=1
    strata=[{"imageVersion":k[0],"engineVersion":k[1],"originalGeometry":dict(zip(native.SECTOR_KEYS,k[2:])),"counts":dict(v)}
            for k,v in sorted(groups.items(),key=lambda x:str(x[0]))]
    support=any(max(s["originalGeometry"]["physicalAtomicityBytes"],s["originalGeometry"]["physicalPerformanceBytes"])>4096 and
        s["counts"].get("control:sector_or_file_signature",0)>0 and s["counts"].get("compatible-volume:READY",0)>0 for s in strata)
    return strata,"MATCHED_STRATUM_SUPPORTS_CANDIDATE" if support else "INSUFFICIENT_MATCHED_GT4K_EVIDENCE"

def summarize(root,identity):
    source,workflow,run,attempt=identity
    require(legacy.SHA.fullmatch(source) and legacy.SHA.fullmatch(workflow) and re.fullmatch(r"\d{1,20}",run) and re.fullmatch(r"\d{1,10}",attempt),"RUN_CONTEXT")
    expected={f"{PREFIX}-{run}-{attempt}-{p['arm']}-{p['iteration']}":p for p in plan()}
    unexpected=sum(p.name not in expected for p in root.iterdir()) if root.is_dir() else 0
    rows=[]
    for name,p in expected.items():
        try: rows.append(inspect_cell(root/name,p["arm"],p["iteration"],identity))
        except (OSError,ValueError,KeyError,TypeError,AttributeError,IndexError,OverflowError,RecursionError) as ex:
            code=str(ex)
            rows.append({**p,"status":"INCOMPLETE","observationComplete":False,"failure":code if re.fullmatch(r"[A-Z0-9_]{1,80}",code) else type(ex).__name__})
    counts=collections.Counter(r["status"] for r in rows)
    partial=sum(not r["observationComplete"] for r in rows)
    strata,association=stratify(rows)
    status=("INCOMPLETE" if partial or unexpected else "COMPLETE_WITH_BOOTSTRAP_FAILURES" if counts["BOOTSTRAP_FAILED"] else "COMPLETE_ALL_READY")
    return {"schema":"REL755B_SECTOR_EXPERIMENT_SUMMARY_V1","scope":"PREMERGE_EXPERIMENT_ONLY","officialEligible":False,"requiredCiEligible":False,
            "parentSha":PARENT,"sourceHeadSha":source,"workflowSha":workflow,"runId":run,"runAttempt":attempt,"expected":len(expected),
            "status":status,"counts":dict(counts),"partial":partial,"unexpectedArtifacts":unexpected,"strata":strata,"candidateEvidence":association,
            "causality":"NOT_ESTABLISHED","remediation":"NOT_APPLIED_TO_REQUIRED_CI","rows":rows}

def main():
    p=argparse.ArgumentParser(); sub=p.add_subparsers(dest="command",required=True)
    sub.add_parser("plan")
    a=sub.add_parser("summarize"); a.add_argument("--root",type=Path,required=True); a.add_argument("--output",type=Path,required=True)
    args=p.parse_args()
    if args.command=="plan":
        print(json.dumps({"include":plan()},separators=(",",":"))); return 0
    identity=tuple(os.environ[k] for k in ("REL75_SOURCE_SHA","GITHUB_SHA","GITHUB_RUN_ID","GITHUB_RUN_ATTEMPT"))
    result=summarize(args.root,identity); args.output.parent.mkdir(parents=True,exist_ok=True)
    args.output.write_text(json.dumps(result,indent=2)+"\n",encoding="utf-8")
    print(result["status"],result["counts"],result["candidateEvidence"])
    return 0 if result["status"]=="COMPLETE_ALL_READY" else 1

if __name__=="__main__":
    raise SystemExit(main())
