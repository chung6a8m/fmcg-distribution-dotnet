"""B.8 bounded startup projection; no root-cause or complete-I/O claim."""
from collections import Counter
from datetime import datetime

def require(ok, code):
    if not ok:
        raise ValueError(code)

def stamp(s):
    t = datetime.fromisoformat(s.replace("Z","+00:00"))
    require(t.utcoffset() is not None, "startup-timestamp")
    return t

def uint(x):
    return type(x) is int and 0 <= x <= 0xffffffff

def positive(x):
    return type(x) is int and 0 < x <= 0x7fffffff

def reconcile_ledgers(n, epids):
    """Compare scoped totals/statuses, non-instance PID/family/form counts.
    Legacy scoped coverage has no full form histogram; never pretend it does.
    """
    scoped, scoped_st, outside = Counter(), Counter(), Counter()
    scope_counts, scope_status = Counter(), Counter()
    for g in n["prelog"]["groups"]:
        if g["pid"] not in epids:
            continue
        c=g["normalized"]
        pid, family, form, scope=g["pid"],c["family"],c["form"],c["scope"]
        scope_counts[scope]+=g["started"]
        for s in g["statuses"]:
            scope_status[(scope,s["ntStatus"])]+=s["count"]
        if scope=="INSTANCE":
            scoped[(pid,family)]+=g["started"]
            for s in g["statuses"]:
                scoped_st[(pid,family,s["ntStatus"])]+=s["count"]
        else:
            outside[(pid,family,form)]+=g["started"]
    expected=Counter({(b["pid"],b["family"]):b["started"] for b in n["coverage"]})
    expected_st=Counter({(b["pid"],b["family"],s["ntStatus"]):s["count"] for b in n["coverage"] for s in b["statuses"]})
    legacy=Counter({(b["pid"],b["family"],b["pathForm"]):b["count"] for b in n["outsideFamilies"]})
    matches=scoped==expected and scoped_st==expected_st and outside==legacy and sum(outside.values())==n["outsideScopeCreates"]
    return dict(matches=matches,nonInstanceCreates=sum(outside.values()),byScope=[
        dict(scope=scope,count=scope_counts[scope],statuses=[dict(ntStatus=k[1],count=count) for k,count in sorted(scope_status.items()) if k[0]==scope])
        for scope in ("INSTANCE","ROUTE_VOLUME","OUTSIDE","UNKNOWN")])

FILES=set("master.mdf mastlog.ldf model.mdf modellog.ldf msdbdata.mdf msdblog.ldf model_msdbdata.mdf model_msdblog.ldf model_replicatedmaster.mdf model_replicatedmaster.ldf tempdb.mdf templog.ldf error.log error1.log error2.log".split())
LOGS={"error.log","error1.log","error2.log"}
CATEGORIES=FILES|set("sqlservr.exe sqllang.dll sqlmin.dll sqlos.dll sqlboot.dll sqlservr.dll sqlncli11.dll ntdll.dll kernel32.dll kernelbase.dll advapi32.dll bcrypt.dll crypt32.dll msvcrt.dll ucrtbase.dll vcruntime140.dll msvcp140.dll sechost.dll rpcrt4.dll DLL_OTHER EXE_OTHER CONFIG MANIFEST DB_OTHER LOG_OTHER OTHER UNKNOWN".split())
LOCATIONS={"WINDOWS_SYSTEM","WINDOWS","SQL_INSTALL","OTHER","UNKNOWN"}
REG_CATEGORIES={"SQL_INSTALL","MACHINE_SYSTEM","MACHINE_SOFTWARE","MACHINE_OTHER","USER","UNKNOWN"}
OPERATIONS={"OPEN","QUERY","QUERY_VALUE","ENUM_KEY","ENUM_VALUE","QUERY_MULTIPLE"}
SCOPES={"INSTANCE","ROUTE_VOLUME","OUTSIDE","UNKNOWN"}
FORMS={"DOS","GUID","DEVICE","OTHER"}
FAMILIES=FILES|{"INSTANCE","OTHER_IN_INSTANCE","OTHER"}

def validate_startup(n, engines, start, end, prelog):
    s=n["startup"]
    require(set(s)=={"schema","overflow","registryUnsupported","imageUnclassified","desiredAccessAvailable","tokenScope","fileGroups","imageGroups","registryGroups","tokens"}
            and s["schema"]=="REL755B8_STARTUP_V1" and s["desiredAccessAvailable"] is False
            and s["tokenScope"]=="PRIMARY_TOKEN_SNAPSHOT_NOT_THREAD_TOKEN_OR_ACCESS_CHECK"
            and all(uint(s[k]) for k in ("overflow","registryUnsupported","imageUnclassified")), "startup-shape")
    require(all(isinstance(s[k],list) and len(s[k])<=4096 for k in ("fileGroups","imageGroups","registryGroups")) and len(s["tokens"])<=16,"startup-cap")
    keys=set()
    actual=Counter()
    expected=Counter()
    files_by_pid={pid:[] for pid in engines}
    image_by_pid=Counter()
    reg_by_pid=Counter()
    unsupported=0
    unknown_images=0
    for g in n["prelog"]["groups"]:
        if g["pid"] in engines:
            c=g["normalized"]
            for st in g["statuses"]:
                expected[(g["pid"],c["scope"],c["family"],c["form"],st["ntStatus"])]+=st["count"]
    def window(pid, first, last, completion=False):
        require(pid in engines,"startup-pid")
        engine=engines[pid]
        a,b=stamp(first),stamp(last)
        stop=stamp(engine["stopUtc"]) if engine["stopUtc"] else end
        require(start<=stamp(engine["startUtc"])<=a<=b<=(end if completion else stop),"startup-window")
    for row in s["fileGroups"]:
        require(set(row)=={"pid","scope","family","form","category","location","ntStatus","createOptions","shareAccess","createDisposition","fileAttributes","count","firstCreateUtc","lastCreateUtc","firstEndUtc","lastEndUtc"}
                and type(row["pid"]) is int and row["scope"] in SCOPES and row["family"] in FAMILIES and row["form"] in FORMS
                and row["category"] in CATEGORIES and row["location"] in LOCATIONS and positive(row["count"])
                and all(uint(row[k]) for k in ("ntStatus","createOptions","shareAccess","createDisposition","fileAttributes")),"startup-file-row")
        key=tuple(row[k] for k in ("pid","scope","family","form","category","location","ntStatus","createOptions","shareAccess","createDisposition","fileAttributes"))
        require(key not in keys,"startup-file-duplicate");keys.add(key)
        window(row["pid"],row["firstCreateUtc"],row["lastCreateUtc"])
        window(row["pid"],row["firstEndUtc"],row["lastEndUtc"],True)
        require(stamp(row["firstCreateUtc"])<=stamp(row["firstEndUtc"]) and stamp(row["lastCreateUtc"])<=stamp(row["lastEndUtc"]),"startup-end-order")
        actual[(row["pid"],row["scope"],row["family"],row["form"],row["ntStatus"])]+=row["count"]
        files_by_pid[row["pid"]].append(row)
    keys=set()
    for row in s["imageGroups"]:
        require(set(row)=={"pid","category","location","count","firstUtc","lastUtc"} and type(row["pid"]) is int and row["category"] in CATEGORIES
                and row["location"] in LOCATIONS and positive(row["count"]),"startup-image-row")
        key=(row["pid"],row["category"],row["location"])
        require(key not in keys,"startup-image-duplicate");keys.add(key)
        window(row["pid"],row["firstUtc"],row["lastUtc"])
        image_by_pid[row["pid"]]+=row["count"]
        if row["category"]=="UNKNOWN":unknown_images+=row["count"]
    keys=set()
    for row in s["registryGroups"]:
        require(set(row)=={"pid","operation","category","ntStatus","count","firstUtc","lastUtc"} and type(row["pid"]) is int
                and row["operation"] in OPERATIONS and row["category"] in REG_CATEGORIES and (row["ntStatus"] is None or uint(row["ntStatus"]))
                and positive(row["count"]),"startup-registry-row")
        key=(row["pid"],row["operation"],row["category"],row["ntStatus"])
        require(key not in keys,"startup-registry-duplicate");keys.add(key)
        window(row["pid"],row["firstUtc"],row["lastUtc"])
        reg_by_pid[row["pid"]]+=row["count"]
        if row["ntStatus"] is None:unsupported+=row["count"]
    require(unsupported<=s["registryUnsupported"] and unknown_images<=s["imageUnclassified"]
            and (s["overflow"]>0 or (unsupported==s["registryUnsupported"] and unknown_images==s["imageUnclassified"])),"startup-unknown-accounting")
    token_pids=set()
    for row in s["tokens"]:
        require(set(row)=={"pid","creationUtc","sampledUtc","status","sameUserAsLauncher","elevationType","elevated","restricted","appContainer","tokenType"}
                and type(row["pid"]) is int and row["pid"] in engines and row["pid"] not in token_pids and row["status"] in ("OK","PARTIAL","UNAVAILABLE")
                and (row["sameUserAsLauncher"] is None or type(row["sameUserAsLauncher"]) is bool)
                and all(row[k] is None or uint(row[k]) for k in ("elevationType","elevated","restricted","appContainer","tokenType")),"startup-token")
        token_pids.add(row["pid"])
        e=engines[row["pid"]]
        require(e["handle"] is not None and row["creationUtc"]==e["handle"]["creationUtc"] and
                stamp(row["creationUtc"])<=stamp(row["sampledUtc"])<=end,"startup-token-identity")
        if row["status"]!="UNAVAILABLE" and e["stopUtc"] is not None:
            require(stamp(row["sampledUtc"])<=stamp(e["stopUtc"]),"startup-token-after-exit")
        if row["status"]=="OK":
            require(type(row["sameUserAsLauncher"]) is bool and row["elevationType"] in (1,2,3) and row["tokenType"] in (1,2)
                    and all(row[k] in (0,1) for k in ("elevated","restricted","appContainer")),"startup-token-value")
    phases=[]
    for pid,e in engines.items():
        rows=files_by_pid[pid]
        log=[row for row in rows if row["scope"]=="INSTANCE" and row["family"] in LOGS and row["ntStatus"]==0]
        system=[row for row in rows if row["scope"]=="INSTANCE" and row["family"] in FILES-LOGS]
        denied=[row for row in system if row["ntStatus"]==0xc0000022]
        last=max((row["lastEndUtc"] for row in rows),key=stamp,default=None)
        phases.append(dict(pid=pid,phase="INSTANCE_SYSTEM_ACCESS_DENIED_OBSERVED" if denied else
            "INSTANCE_LOG_SUCCESS_OBSERVED" if log else "INSTANCE_SYSTEM_CREATE_OBSERVED" if system else "NO_INSTANCE_LOG_OR_SYSTEM_CREATE_OBSERVED",
            firstSuccessfulLogEndUtc=min((row["firstEndUtc"] for row in log),key=stamp,default=None),
            firstSystemCreateUtc=min((row["firstCreateUtc"] for row in system),key=stamp,default=None),
            lastObservedCreateEndUtc=last,exitUtc=e["stopUtc"],imageLoads=image_by_pid[pid],registryOperations=reg_by_pid[pid],
            tokenObserved=pid in token_pids,accessDeniedCreates=sum(x["count"] for x in denied)))
    matched=actual==expected
    complete=(prelog["complete"] and matched and bool(engines) and s["overflow"]==s["registryUnsupported"]==s["imageUnclassified"]==0
              and all(image_by_pid[p]>0 and reg_by_pid[p]>0 for p in engines))
    return dict(complete=complete,fileLedgerMatches=matched,tokenSnapshotCount=len(token_pids),accessAttributionComplete=False,
                phases=phases,**s)
