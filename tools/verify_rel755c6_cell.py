"""Fail-closed inventory, not causal attribution or official acceptance."""
import hashlib
import json
import os
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from verify_dev_http_evidence import read_owned, require, utc
from verify_app00a_jobs import load_json

NONCE = re.compile(r"[0-9a-f]{32}\Z")
SCOPES = ("initial", "D2-14-A", "D2-14-B")
COUNTERS = ("reads", "writes", "bytesRead", "bytesWritten", "readStallMs", "writeStallMs", "totalStallMs")
POLICIES = {"windows-2022": (20348, "Legacy15", "15.0"), "windows-2025": (26100, "Win2025LocalDb17", "17.0")}

def delta(before, after):
    """Only same-file/same-engine monotonic cumulative counters; no reset masking."""
    require(before["fileId"] == after["fileId"] and before["fileKind"] == after["fileKind"] and
            before["drive"] == after["drive"], "fileIdentity")
    if after["engineSampleMs"] <= before["engineSampleMs"] or any(after[k] < before[k] for k in COUNTERS):
        return None
    return {k: after[k] - before[k] for k in COUNTERS}

LOG_COUNTERS = {"Log Flushes/sec", "Log Bytes Flushed/sec", "Log Flush Waits/sec",
                "Log Flush Wait Time", "Log Flush Write Time (ms)"}


def log_counter_status(data):
    rows = data["logCounters"]
    require(type(rows) is list and len(rows) <= len(LOG_COUNTERS), "logCounterInventory")
    names = set()
    for row in rows:
        require(row["name"] in LOG_COUNTERS and row["name"] not in names and
                type(row["value"]) is int and row["value"] >= 0 and
                type(row["type"]) is int and row["type"] >= 0, "logCounter")
        names.add(row["name"])
    status = "unavailable" if not names else "captured"
    require(data.get("logCounterStatus", status) == status, "logCounterStatus")
    return status if not names or names == LOG_COUNTERS else "partial"


def disk_latency_ms(before, after, op):
    # PERF_AVERAGE_TIMER is raw, not seconds. Never turn a reset/wrap or
    # an unchanged denominator into a numeric latency.
    require(op in ("Read", "Write") and before["drive"] == after["drive"], "hostDiskIdentity")
    k = "avgDiskSecPer" + op
    freq = after["frequencyPerfTime"]
    if (type(freq) is not int or freq <= 0 or before["frequencyPerfTime"] != freq or
            after["timestampPerfTime"] <= before["timestampPerfTime"] or
            after[k] < before[k] or after[k+"Base"] < before[k+"Base"]):
        return None, "discontinuity"
    count = after[k+"Base"] - before[k+"Base"]
    if count == 0:
        return None, "noOperations"
    return (after[k]-before[k])*1000/freq/count, "available"


def classify_window(intervals, started, ended):
    a, b = utc(started), utc(ended)
    require(a <= b, "requestWindow")
    # Consecutive same-file deltas may jointly bracket a request longer
    # than one sample period. Never join across a missing/reset sample.
    chains = {}
    for x in sorted(intervals, key=lambda x: utc(x["startUtc"])):
        key = (x["fileId"], x["drive"])
        prior = chains.get(key)
        first = prior[0] if prior and prior[1] == x["startUtc"] else utc(x["startUtc"])
        chains[key] = (first, x["endUtc"])
        if first <= a and utc(x["endStartedUtc"]) >= b:
            return "bracketed"
    if any(utc(x["startUtc"]) <= b and utc(x["endUtc"]) >= a for x in intervals):
        return "overlapOnly"
    return "unavailable"


def validate_stream(rows, schema, identity):
    require(rows and rows[0]["kind"] == "start", "streamStart")
    prior = None
    for i, q in enumerate(rows, 1):
        require(q["schema"] == schema and q["ordinal"] == i and
                all(q.get(k) == v for k, v in identity.items()), "streamIdentity")
        time = utc(q["utc"])
        require(type(q["elapsedMs"]) in (int, float) and 0 <= q["elapsedMs"] < 1800000, "elapsed")
        if prior:
            require(time >= prior[0] and q["elapsedMs"] >= prior[1], "streamOrder")
        prior = (time, q["elapsedMs"])
    return rows[-1]["kind"] == "stop"

def verify(root, expected):
    def raw(p, limit=2*1024*1024):
        return read_owned(root, Path(p), limit=limit)
    def read(p):
        return load_json(raw(p).decode("utf-8-sig"))
    def stream(p, limit=2*1024*1024):
        return [load_json(x) for x in raw(p, limit).decode("utf-8-sig").splitlines()]
    cell = read("TestResults/rel755c6-cell.json")
    require(cell["schema"] == "REL755C6_CELL_V1" and cell["scope"] == "NONOFFICIAL_DIAGNOSTIC_ONLY" and
            all(cell.get(k) == v for k, v in expected.items()), "cell")
    result = dict(schema="REL755C6_VERIFICATION_V1", **expected, officialEligible=False,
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
    gaps, ios, pairs = [], [], []
    hostpath = Path("TestResults/rel755c6-host.ndjson")
    if (root/hostpath).exists():
        rows = stream(hostpath, 4*1024*1024)
        complete = validate_stream(rows, "REL755C6_HOST_V1", dict(source=cell["checkout"], run=cell["run"],
                                   attempt=cell["attempt"], collectorPid=rows[0]["collectorPid"]))
        samples = [x for x in rows if x["kind"] == "sample"]
        valid = [x for x in samples if x["data"]["disk"] and x["data"]["cpu"] is not None and
                 x["data"]["processorQueueLength"] is not None and not x["data"]["unavailable"]]
        disk_status = {"available": 0, "noOperations": 0, "discontinuity": 0}
        previous = {}
        for sample in samples:
            data = sample["data"]
            require(utc(data["diskStartedUtc"]) <= utc(data["diskEndedUtc"]) <= utc(sample["utc"]) and
                    utc(data["cpuStartedUtc"]) <= utc(data["cpuEndedUtc"]) <= utc(sample["utc"]), "hostWindow")
            current = {d["drive"]: d for d in (data["disk"] or [])}
            for drive, disk in current.items():
                if drive in previous:
                    for op in ("Read", "Write"):
                        _, status = disk_latency_ms(previous[drive], disk, op)
                        disk_status[status] += 1
            previous = current
        result["host"] = dict(samples=len(samples), completeSamples=len(valid), complete=complete,
                              rawDiskIntervalStatus=disk_status)
        if not complete or not valid or not disk_status["available"]: gaps.append("hostIncomplete")
    else: gaps.append("hostMissing")
    cleanup = Path("TestResults/rel755c6-host-cleanup.json")
    if (root/cleanup).exists():
        q=read(cleanup)
        require(q["schema"]=="REL755C6_HOST_CLEANUP_V1" and q["source"]==cell["checkout"] and
                q["run"]==cell["run"] and q["attempt"]==cell["attempt"], "hostCleanup")
        if q["cleanup"] != "Completed": gaps.append("hostCleanup")
    else: gaps.append("hostCleanupMissing")
    folders=[x for x in (root/"TestResults/app02d2").glob("*") if NONCE.fullmatch(x.name)]
    if len(folders) != 1:
        return dict(result, status="SCENARIO_NOT_RUN_OR_INCOMPLETE", gaps=gaps)
    folder=folders[0]
    rel=folder.relative_to(root)
    source, run_id=cell["checkout"], folder.name
    result["fixtureRunId"]=run_id
    for scope in SCOPES:
        for tenant in ("tenant-a","tenant-b"):
            p=rel/f"rel755c6-{scope}-{tenant}-io.ndjson"
            if not (root/p).exists():
                gaps.append(f"{scope}/{tenant}:ioMissing")
                continue
            rows=stream(p)
            complete=validate_stream(rows,"REL755C6_IO_V1",dict(source=source,runId=run_id,scope=scope,
                tenant=tenant,observerPid=rows[0]["observerPid"]))
            sample=[x for x in rows if x["kind"]=="sample"]
            prev, intervals, resets = {}, [], 0
            log_status = {"captured": 0, "partial": 0, "unavailable": 0}
            for row in rows:
                if row["kind"] != "sample":
                    if row["kind"] == "unavailable":
                        prev = {}
                    continue
                require(utc(row["data"]["startedUtc"]) <= utc(row["utc"]), "sampleWindow")
                log_status[log_counter_status(row["data"])] += 1
                current = {}
                for f in row["data"]["files"]:
                    require(f["fileKind"] in ("ROWS","LOG") and (f["drive"] is None or
                        re.fullmatch("[A-Z]:", f["drive"])) and all(type(f[k]) is int and f[k]>=0 for k in COUNTERS), "fileCounter")
                    key=f["fileId"]
                    require(type(key) is int and key > 0 and key not in current, "duplicateFile")
                    if key in prev:
                        d=delta(prev[key][0], f)
                        if d is None: resets+=1
                        else: intervals.append(dict(fileId=key,fileKind=f["fileKind"],drive=f["drive"],
                            startUtc=prev[key][1],endStartedUtc=row["data"]["startedUtc"],endUtc=row["utc"],**d))
                    current[key]=(f,row["utc"])
                prev=current
            ios.append(dict(scope=scope,tenant=tenant,samples=len(sample),complete=complete,
                resets=resets, intervals=intervals, logCounterStatus=log_status))
            if not complete or len(sample)<2 or resets or not intervals or any(x["kind"] == "unavailable" for x in rows):
                gaps.append(f"{scope}/{tenant}:ioIncomplete")
            if log_status["unavailable"] or log_status["partial"]:
                gaps.append(f"{scope}/{tenant}:logCountersIncomplete")
    for p in sorted(folder.glob("d2-peer-*-*-start.json")):
        if not re.fullmatch(r"d2-peer-.+-[0-9a-f]{32}-start\.json",p.name): continue
        a=read(p.relative_to(root))
        if a["direction"] not in SCOPES: continue
        q=p.with_name(p.name.replace("-start.json","-end.json"))
        if not q.exists(): gaps.append(a["id"]+":missingEnd"); continue
        b=read(q.relative_to(root))
        require(a["schema"]==b["schema"]=="D2_PEER_CLIENT_V1" and a["phase"]=="start" and b["phase"]=="end" and
                all(a[k]==b[k] for k in ("source","runId","id","route","tenant","apiPid","vitePid","direction","casePhase","ordinal","startedUtc")) and
                a["source"]==source and a["runId"]==run_id and a["timeoutMs"]==b["timeoutMs"]==3000 and
                utc(a["startedUtc"])<=utc(b["endedUtc"]), "clientPair")
        pairs.append(b)
    windows = []
    for p in pairs:
        if not (p["direction"] == "initial" and p["route"] == "C1_SESSION" or
                p["direction"] in SCOPES[1:] and p["route"] == "D2_POST" and
                p["casePhase"] == "replay-checks" and p["ordinal"] == 1):
            continue
        intervals = [x for stream in ios if stream["scope"] == p["direction"] and stream["tenant"] == p["tenant"]
                     for x in stream["intervals"] if x["fileKind"] == "LOG"]
        status = classify_window(intervals, p["startedUtc"], p["endedUtc"])
        windows.append(dict(id=p["id"], scope=p["direction"], tenant=p["tenant"], status=status))
        if status != "bracketed":
            gaps.append(p["id"]+":ioWindow"+status)
    result.update(io=ios,clientPairs=pairs,gaps=gaps,requestWindowCoverage=windows)
    if (folder/"sql-review.json").exists():
        sql=read(rel/"sql-review.json")
        require(sql["source"]==source and sql["runId"]==run_id,"sqlSource")
        result.update(cases=len(sql["cases"]),passedCases=sum(c["status"]=="PASS" for c in sql["cases"]))
    if cell["scenarioOutcome"]!="success":
        return dict(result,status="SCENARIO_FAILED_OR_NOT_RUN")
    require(result.get("cases")==result.get("passedCases")==36 and
        all(c["comparisons"] and all(x["expected"]==x["actual"] and x["diff"] is None for x in c["comparisons"]) for c in sql["cases"]), "sqlOracle")
    junit=raw(Path("web/test-results-app02d2")/run_id/"junit.xml")
    require(b"<!DOCTYPE" not in junit.upper() and b"<!ENTITY" not in junit.upper(),"xml")
    j=ET.fromstring(junit)
    require(j.tag=="testsuites" and j.get("tests")=="12" and all(j.get(k)=="0" for k in ("failures","errors","skipped")) and
            len(j.findall("./testsuite/testcase"))==12 and
            hashlib.sha256(junit).hexdigest()==sql["browserReportSha256"].lower(),"browser")
    if len([p for p in pairs if p["direction"]=="initial" and p["route"]=="C1_SESSION"])!=2:
        gaps.append("initialClientCoverage")
    for scope in SCOPES[1:]:
        if not any(p["direction"]==scope and p["route"]=="D2_POST" and p["casePhase"]=="replay-checks" for p in pairs):
            gaps.append(scope+":replayCoverage")
    return dict(result,status="SCENARIO_PASS_DIAGNOSTICS_INCOMPLETE" if gaps else "SCENARIO_PASS_RAW_REVIEW_PENDING")

def main():
    expected=dict(zip(("sourceHead","baseSha","checkout","run","attempt","scenario","os"),
        (os.environ[k] for k in ("SOURCE_HEAD","BASE_SHA","GITHUB_SHA","GITHUB_RUN_ID","GITHUB_RUN_ATTEMPT","SCENARIO","EXPECTED_OS"))))
    try: result=verify(Path.cwd(),expected)
    except (OSError,ValueError,TypeError,KeyError,AttributeError,IndexError,ET.ParseError) as ex:
        result=dict(schema="REL755C6_VERIFICATION_V1",**expected,officialEligible=False,status="EVIDENCE_REJECTED",errorType=type(ex).__name__)
    with Path("TestResults/rel755c6-verification.json").open("x",encoding="utf-8") as f: json.dump(result,f,indent=2)
    print(result["status"])
    return 0 if result["status"]=="SCENARIO_PASS_RAW_REVIEW_PENDING" else 1

if __name__=="__main__": sys.exit(main())
