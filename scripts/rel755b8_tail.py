"""Bounded B.8 projection. Category resolution is not status decoding or access attribution."""
from collections import Counter
from rel755b8_startup_attribution import stamp, uint, positive, require, CATEGORIES, LOCATIONS, REG_CATEGORIES, OPERATIONS

def nonnegative(x):
    return type(x) is int and 0 <= x <= 0x7fffffff

def bounded_hist(value):
    require(isinstance(value,dict) and len(value)<=32 and all(k.isascii() and k.isdigit() and 0<=int(k)<=255 and str(int(k))==k and positive(v) for k,v in value.items()),"tail-histogram")
    return sum(value.values())

def validate_sample(s, creation, end, final=False):
    require(set(s)=={"sampledUtc","cpuStatus","cpuWin32","kernel100ns","user100ns","threadStatus","threadCount","states","waitReasons","unknownStates","unknownWaitReasons"},"tail-sample-shape")
    at=stamp(s["sampledUtc"])
    require(creation<=at<=end and s["cpuStatus"] in ("OK","UNAVAILABLE","IDENTITY_OR_VALUE_MISMATCH"),"tail-sample-time")
    require(s["cpuWin32"] is None or nonnegative(s["cpuWin32"]),"tail-cpu-error")
    if s["cpuStatus"]=="OK":
        require(s["cpuWin32"] is None and all(type(s[k]) is int and 0<=s[k]<=0x7fffffffffffffff for k in ("kernel100ns","user100ns")),"tail-cpu-values")
    else:
        require(s["kernel100ns"] is None and s["user100ns"] is None and s["threadStatus"]=="NOT_SAMPLED","tail-cpu-missing")
    require(s["threadStatus"] in ("NOT_SAMPLED","EXITED_OR_UNAVAILABLE","IDENTITY_MISMATCH","EXIT_RACE","PARTIAL","OK") and
            all(nonnegative(s[k]) for k in ("threadCount","unknownStates","unknownWaitReasons")) and s["threadCount"]<=512,"tail-thread-status")
    require(bounded_hist(s["states"])+s["unknownStates"]==s["threadCount"] and bounded_hist(s["waitReasons"])+s["unknownWaitReasons"]==s["states"].get("5",0),"tail-thread-accounting")
    if s["threadStatus"]=="OK":
        require(s["unknownStates"]==s["unknownWaitReasons"]==0,"tail-thread-unknown")
    if s["threadStatus"] not in ("PARTIAL","OK") or final:
        require(s["threadCount"]==0 and (not final or s["threadStatus"]=="NOT_SAMPLED"),"tail-thread-unavailable")
    return at

def validate_restriction(q,token):
    require(set(q)=={"status","value","win32","returnedBytes","reason"} and q["status"] in ("NOT_QUERIED","WIN32_ERROR","UNEXPECTED_VALUE","OK")
            and (q["win32"] is None or nonnegative(q["win32"])) and (q["returnedBytes"] is None or nonnegative(q["returnedBytes"])),"tail-restriction-shape")
    if q["status"]=="OK":
        require(q["reason"]=="TOKEN_HAS_RESTRICTIONS" and type(q["value"]) is int and q["value"] in (0,1) and q["returnedBytes"]==4 and q["win32"] is None,"tail-restriction-value")
    else:
        require(q["value"] is None,"tail-restriction-missing")
        if q["status"]=="NOT_QUERIED":
            require(q["reason"] in ("PROCESS_NOT_LIVE","OPEN_TOKEN_FAILED") and q["returnedBytes"] is None and (q["reason"]=="OPEN_TOKEN_FAILED")== (q["win32"] is not None),"tail-restriction-not-queried")
        else:
            require(q["reason"]=="TOKEN_HAS_RESTRICTIONS" and q["returnedBytes"] is not None and (q["status"]=="WIN32_ERROR")== (q["win32"] is not None),"tail-restriction-error")
    require(token is not None and token["restricted"]==q["value"],"tail-restriction-binding")

def validate_tail(n,engines,start,end,ready,startup):
    t=n["tail"]
    require(set(t)=={"schema","keyOverflow","associationConflicts","resolutionOverflow","registryResolution","registryCanary","orderedTails","processes","accessAttributionComplete"}
            and t["schema"]=="REL755B8_TAIL_V1" and t["accessAttributionComplete"] is False and
            all(nonnegative(t[k]) for k in ("keyOverflow","associationConflicts","resolutionOverflow")),"tail-shape")
    require(isinstance(t["registryResolution"],list) and len(t["registryResolution"])<=8192 and
            isinstance(t["orderedTails"],list) and len(t["orderedTails"])<=16 and isinstance(t["processes"],list) and len(t["processes"])<=16,"tail-cap")
    expected=Counter({(x["pid"],x["operation"],x["category"],x["ntStatus"]):x["count"] for x in startup["registryGroups"]})
    actual=Counter(); seen=set(); by_pid={pid:Counter() for pid in engines}
    for x in t["registryResolution"]:
        require(set(x)=={"pid","operation","category","ntStatus","resolution","count"} and type(x["pid"]) is int and x["pid"] in engines and x["operation"] in OPERATIONS and
                x["category"] in REG_CATEGORIES and (x["ntStatus"] is None or uint(x["ntStatus"])) and positive(x["count"]) and
                x["resolution"] in ("PARSER_KEY_NAME","HANDLE_ASSOCIATION","UNKNOWN"),"tail-registry-row")
        require((x["category"]=="UNKNOWN")== (x["resolution"]=="UNKNOWN") and
                (x["resolution"]!="HANDLE_ASSOCIATION" or x["operation"]!="OPEN" and x["ntStatus"] is not None),"tail-registry-provenance")
        k=(x["pid"],x["operation"],x["category"],x["ntStatus"])
        require((*k,x["resolution"]) not in seen,"tail-registry-duplicate");seen.add((*k,x["resolution"]))
        actual[k]+=x["count"]; b=by_pid[x["pid"]];b["total"]+=x["count"];b[x["resolution"]]+=x["count"]
        b["statusDecoded"]+=x["count"] if x["ntStatus"] is not None else 0
    registry_matches=actual==expected
    require(registry_matches or t["resolutionOverflow"]>0 or startup["overflow"]>0,"tail-registry-ledger")
    coverage=[dict(pid=pid,total=b["total"],statusDecoded=b["statusDecoded"],parserKeyName=b["PARSER_KEY_NAME"],
                   handleAssociation=b["HANDLE_ASSOCIATION"],unknown=b["UNKNOWN"],
                   categoryComplete=b["total"]>0 and b["UNKNOWN"]==0,statusComplete=b["total"]>0 and b["statusDecoded"]==b["total"])
              for pid,b in by_pid.items()]
    category_complete=bool(coverage) and registry_matches and t["keyOverflow"]==t["resolutionOverflow"]==startup["overflow"]==0 and all(x["categoryComplete"] for x in coverage)
    c=t["registryCanary"]
    require(set(c)=={"beginUtc","endUtc","readSucceeded","openUtc","queryUtc"} and (c["readSucceeded"] is None or type(c["readSucceeded"]) is bool),"tail-canary")
    if c["beginUtc"] is None:
        require(all(c[k] is None for k in ("endUtc","readSucceeded","openUtc","queryUtc")),"tail-canary-missing")
    else:
        begin=stamp(c["beginUtc"])
        require(start<=begin<=end,"tail-canary-window")
        if c["endUtc"] is not None:
            finish=stamp(c["endUtc"])
            require(begin<=finish<=end and type(c["readSucceeded"]) is bool and (ready is None or finish<=ready),"tail-canary-window")
        else:
            finish=end
            require(c["readSucceeded"] is None,"tail-canary-unfinished")
        for field in ("openUtc","queryUtc"):
            if c[field] is not None: require(begin<=stamp(c[field])<=finish,"tail-canary-event")
        if c["queryUtc"] is not None:
            require(c["openUtc"] is not None and stamp(c["openUtc"])<=stamp(c["queryUtc"]),"tail-canary-order")
    canary_ok=bool(ready and c["endUtc"] and c["readSucceeded"] is True and c["openUtc"] and c["queryUtc"])
    # Only selected observed events, not a complete execution stream.
    groups={pid:[] for pid in engines}
    for kind,rows in (("CREATE_END",startup["fileGroups"]),("IMAGE",startup["imageGroups"]),("REGISTRY",startup["registryGroups"])):
        for row in rows:
            group=dict(kind=kind,category=row["category"],location=row.get("location","UNKNOWN"),
                       operation=row["operation"] if kind=="REGISTRY" else "IMAGE_LOAD" if kind=="IMAGE" else "CREATE_END",
                       ntStatus=row.get("ntStatus"),first=stamp(row["firstEndUtc"] if kind=="CREATE_END" else row["firstUtc"]),
                       last=stamp(row["lastEndUtc"] if kind=="CREATE_END" else row["lastUtc"]),count=row["count"])
            groups[row["pid"]].append(group)
    tails={}; phases=[]
    fields=("kind","category","location","operation","ntStatus")
    for x in t["orderedTails"]:
        require(set(x)=={"pid","total","discarded","rows"} and type(x["pid"]) is int and x["pid"] in engines and x["pid"] not in tails and positive(x["total"]) and nonnegative(x["discarded"]) and
                isinstance(x["rows"],list) and len(x["rows"])==min(64,x["total"]) and x["discarded"]==x["total"]-len(x["rows"]),"tail-event-cap")
        pid=x["pid"];g=groups[pid]; previous=None; signatures=Counter()
        for row in x["rows"]:
            require(set(row)=={"at","kind","category","location","operation","ntStatus"} and row["kind"] in ("CREATE_END","IMAGE","REGISTRY") and
                    row["location"] in LOCATIONS and row["category"] in (REG_CATEGORIES if row["kind"]=="REGISTRY" else CATEGORIES) and
                    row["operation"] in (OPERATIONS if row["kind"]=="REGISTRY" else {"IMAGE_LOAD"} if row["kind"]=="IMAGE" else {"CREATE_END"}) and
                    (row["ntStatus"] is None or uint(row["ntStatus"])) and (row["kind"]!="IMAGE" or row["ntStatus"] is None) and
                    (row["kind"]!="CREATE_END" or row["ntStatus"] is not None),"tail-event-row")
            at=stamp(row["at"]);e=engines[pid]
            require(stamp(e["startUtc"])<=at<=end and (previous is None or previous<=at) and
                    (row["kind"]=="CREATE_END" or not e["stopUtc"] or at<=stamp(e["stopUtc"])),"tail-event-order")
            previous=at
            k=tuple(row[k] for k in fields);signatures[k]+=1
            require(any(tuple(z[k] for k in fields)==k and z["first"]<=at<=z["last"] for z in g)
                    or startup["overflow"]>0,"tail-event-group")
        if startup["overflow"]==0:
            require(bool(g) and x["total"]==sum(z["count"] for z in g) and previous==max(z["last"] for z in g),"tail-event-accounting")
            for k,v in signatures.items():
                require(v<=sum(z["count"] for z in g if tuple(z[j] for j in fields)==k),"tail-event-count")
        tails[pid]=x
    tokens={x["pid"]:x for x in startup["tokens"]};processes={}
    for p in t["processes"]:
        require(set(p)=={"pid","creationUtc","sampleDiscarded","samples","finalCpu","restrictionQuery"} and type(p["pid"]) is int and p["pid"] in engines and p["pid"] not in processes and
                nonnegative(p["sampleDiscarded"]) and isinstance(p["samples"],list) and len(p["samples"])<=128 and
                (p["sampleDiscarded"]==0 or len(p["samples"])==128),"tail-process-shape")
        pid=p["pid"];h=engines[pid]["handle"]
        require(h is not None and p["creationUtc"]==h["creationUtc"],"tail-process-identity")
        creation=stamp(p["creationUtc"]);last=None;cpu=None
        for s in [*p["samples"],p["finalCpu"]]:
            at=validate_sample(s,creation,end,s is p["finalCpu"])
            require(last is None or at>=last,"tail-sample-order");last=at
            if s["cpuStatus"]=="OK":
                pair=(s["kernel100ns"],s["user100ns"])
                require(cpu is None or all(a>=b for a,b in zip(pair,cpu)),"tail-cpu-regression");cpu=pair
            if h["status"]=="EXITED" and s["threadStatus"] in ("OK","PARTIAL"):
                require(at<=stamp(h["exitUtc"]),"tail-thread-after-exit")
        validate_restriction(p["restrictionQuery"],tokens.get(pid));processes[pid]=p
    for pid,e in engines.items():
        g=groups[pid];h=e["handle"];origin=stamp(e["startUtc"])
        exit_time=stamp(h["exitUtc"]) if h and h["status"]=="EXITED" else stamp(e["stopUtc"]) if e["stopUtc"] else None
        last_by_kind={k:max((x["last"] for x in g if x["kind"]==k),default=None) for k in ("CREATE_END","IMAGE","REGISTRY")}
        last=max((v for v in last_by_kind.values() if v is not None),default=None)
        p=processes.get(pid); samples=p["samples"] if p else []
        after=[s for s in samples if last is not None and stamp(s["sampledUtc"])>=last and (exit_time is None or stamp(s["sampledUtc"])<=exit_time)]
        good=[s for s in after if s["cpuStatus"]=="OK"]
        cpu_delta=None if len(good)<2 else dict(kernel100ns=good[-1]["kernel100ns"]-good[0]["kernel100ns"],user100ns=good[-1]["user100ns"]-good[0]["user100ns"])
        phases.append(dict(pid=pid,lastByKind={k:dict(utc=v.isoformat(),offsetMs=(v-origin).total_seconds()*1000) if v is not None else None for k,v in last_by_kind.items()},
                           exitSource="PROCESS_HANDLE" if h and h["status"]=="EXITED" else "ETW" if e["stopUtc"] else "NOT_OBSERVED",
                           lastObservedToExitMs=(exit_time-last).total_seconds()*1000 if exit_time is not None and last is not None else None,
                           samplesAfterLast=len(after),threadSamplesAfterLast=sum(s["threadStatus"] in ("OK","PARTIAL") for s in after),observedCpuDeltaAfterLast=cpu_delta))
    tail_matches=set(tails)=={pid for pid,g in groups.items() if g}
    process_coverage=bool(engines) and set(processes)==set(engines) and all(p["samples"] and p["finalCpu"]["cpuStatus"]=="OK" and
                      any(s["threadStatus"] in ("OK","PARTIAL") for s in p["samples"]) for p in processes.values())
    complete=bool(startup["complete"] and registry_matches and tail_matches and process_coverage and canary_ok and t["resolutionOverflow"]==t["keyOverflow"]==0)
    return dict(**t,complete=complete,registryLedgerMatches=registry_matches,registryCoverage=coverage,
                registryCategoryComplete=category_complete,registryStatusComplete=bool(coverage) and registry_matches and all(x["statusComplete"] for x in coverage),
                registryCanaryComplete=canary_ok,processCoverage=process_coverage,phases=phases)
