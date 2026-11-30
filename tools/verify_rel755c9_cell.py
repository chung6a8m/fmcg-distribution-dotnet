"""Source-bound C9 receipts. No result promotes a diagnostic run to official acceptance."""
import collections
import json
import math
import os
import re
import sys
from pathlib import Path

from verify_app00a_jobs import load_json
from verify_dev_http_evidence import read_owned, require
from verify_rel755c8_cell import NONCE, FIELDS

API_LABELS = {"api-log", "sql-trace-log", "sql-abort-log", "sql-completion-log",
              "body-start", "body-complete", "body-send-file", "pipe-advance",
              "pipe-flush", "pipe-write", "pipe-complete", "stream-write", "stream-flush"}
PROXY_PHASES = {"ingress", "upstream-request", "upstream-headers", "upstream-end",
                "upstream-aborted", "upstream-error", "client-finish", "client-close", "proxy-error"}
PROXY_LABELS = {"response-write", "response-end"} | {"log-" + p for p in PROXY_PHASES}
API_STAGES = {"request-start", "response-starting", "response-completed", "request-aborted",
              "pipeline-exit", "body-feature-unavailable", "body-feature-replaced", "callback-unavailable"}
PROXY_STAGES = {"request-start", "response-drain", "client-finish", "client-close", "snapshot-publish"} | {
    "event-" + p for p in PROXY_PHASES}
RELAY_KINDS = {"api": {"D2_PEER_HTTP", "REL755C8_SQL_TRACE", "REL755C8_SQL_ABORT",
                       "REL755C8_SQL_COMPLETION", "REL755C9_API"},
               "proxy": {"DEV_HTTP_PROXY", "REL755C9_PROXY"}}
RELAY_PHASES = {"record", "start", "end", "pipeline", "completed", "abort"} | PROXY_PHASES


def millis(x):
    return type(x) in (int, float) and math.isfinite(x) and 0 <= x < 1800000


def nonnegative(x):
    return type(x) is int and x >= 0


def inspect_rows(row, role):
    require(role in ("api", "proxy"), "role")
    labels = API_LABELS if role == "api" else PROXY_LABELS
    stages = API_STAGES if role == "api" else PROXY_STAGES
    values = row["rows"]
    require(isinstance(values, list) and 0 < len(values) <= 256 and nonnegative(row["dropped"]), "rowBound")
    prior, pending, finished, markers, operations, gaps = -1, {}, set(), {}, [], []
    for x in values:
        time = x["elapsedMs"]
        stage = x["stage"]
        require(millis(time) and time >= prior, "rowTime")
        prior = time
        require(x["bytes"] is None or nonnegative(x["bytes"]), "byteCount")
        if role == "proxy":
            require(x["writableLength"] is None or nonnegative(x["writableLength"]), "proxyLength")
            require(x["needDrain"] is None or type(x["needDrain"]) is bool, "proxyDrain")
        else:
            require(type(x["thread"]) is int and x["thread"] > 0, "apiThread")
        if stage == "operation-start":
            op = x["operation"]
            require(type(op) is int and op > 0 and op not in pending and op not in finished
                    and x["label"] in labels and x["outcome"] is None, "operationStart")
            pending[op] = x
        elif stage == "operation-end":
            op = x["operation"]
            require(op in pending and x["label"] == pending[op]["label"]
                    and x["bytes"] is None and x["outcome"] in
                    ("returned", "fault", "backpressure", "cancelled", "completed"), "operationEnd")
            a = pending.pop(op)
            finished.add(op)
            operations.append(dict(operation=op, label=x["label"], startMs=a["elapsedMs"], endMs=time,
                                   elapsedMs=time-a["elapsedMs"], bytes=a["bytes"], outcome=x["outcome"]))
        else:
            require(stage in stages and x["operation"] is None and x["label"] is None
                    and x["bytes"] is None and x["outcome"] is None, "marker")
            markers.setdefault(stage, []).append(time)
    require(values[0]["stage"] == "request-start", "requestStart")
    if row["dropped"]: gaps.append("rowOverflow")
    if pending: gaps.append("unfinishedOperations")
    if role == "api":
        require(nonnegative(row["publicationDrops"]), "publicationDrops")
        if row["publicationDrops"]: gaps.append("publicationDrops")
        for m in ("body-feature-unavailable", "body-feature-replaced", "callback-unavailable"):
            if m in markers: gaps.append(m)
    return dict(markers=markers, operations=operations, pendingOperations=list(pending.values()), gaps=gaps)


def read_records(root, path, count, max_count=8192, limit=64*1024*1024):
    require(nonnegative(count) and count <= max_count, "recordCount")
    data = read_owned(root, path, limit=limit, allow_empty=count == 0)
    if count == 0:
        require(data == b"", "emptyCount")
        return []
    rows = [load_json(x) for x in data.decode("utf-8-sig").splitlines()]
    require(len(rows) == count, "recordCount")
    return rows


def inspect_relay(row, receipt, p, prior):
    require(row["schema"] == "REL755C9_RELAY_V1" and row["id"] == p["id"] and row["route"] == p["route"]
            and row["childPid"] == receipt["childPid"] and row["parentPid"] == receipt["parentPid"]
            and row["kind"] in RELAY_KINDS[receipt["role"]] and row["phase"] in RELAY_PHASES, "relayIdentity")
    seq = row["sequence"]
    require(type(seq) is int and seq > prior, "relaySequence")
    a,b,c = (row[k] for k in ("receivedMs","forwardStartMs","forwardEndMs"))
    require(all(millis(x) for x in (a,b,c)) and a <= b <= c and type(row["fault"]) is bool, "relayTime")
    return seq, dict(kind=row["kind"], phase=row["phase"], sequence=seq,
                     queueMs=b-a, forwardMs=c-b, fault=row["fault"])


def inspect_original_log_coverage(report):
    """Match original sink timing coverage to the independently captured relay inventory."""
    labels = {"D2_PEER_HTTP": "api-log", "REL755C8_SQL_TRACE": "sql-trace-log",
              "REL755C8_SQL_COMPLETION": "sql-completion-log", "REL755C8_SQL_ABORT": "sql-abort-log"}
    api = report["api"].get("completed", report["api"].get("pipeline", {}))
    api_expected = collections.Counter(labels[x["kind"]] for x in report["relay"]
        if x["role"] == "api" and x["kind"] in labels)
    api_actual = collections.Counter(x["label"] for x in api.get("operations", [])
        if x["label"] in labels.values())
    proxy_expected = collections.Counter(x["phase"] for x in report["relay"]
        if x["role"] == "proxy" and x["kind"] == "DEV_HTTP_PROXY")
    proxy_markers, proxy_calls = collections.Counter(), collections.Counter()
    for snapshot in report["proxy"].values():
        proxy_markers.update({k.removeprefix("event-"): len(v)
            for k, v in snapshot["markers"].items() if k.startswith("event-")})
        proxy_calls.update(x["label"].removeprefix("log-") for x in snapshot["operations"]
            if x["label"].startswith("log-"))
    gaps = []
    for name, expected, actual in (
        ("apiLogCoverage", api_expected, api_actual),
        ("proxyEventCoverage", proxy_expected, proxy_markers),
        ("proxyLogCoverage", proxy_expected, proxy_calls),
    ):
        for label in sorted(expected.keys() | actual.keys()):
            if expected[label] != actual[label]:
                gaps.append(f"{name}:{label}")
    return gaps


def expected_context():
    return dict(zip(("sourceHead","baseSha","checkout","run","attempt","scenario","os","mode"),
        (os.environ[k] for k in ("SOURCE_HEAD","BASE_SHA","GITHUB_SHA","GITHUB_RUN_ID","GITHUB_RUN_ATTEMPT",
                                 "SCENARIO","EXPECTED_OS","RECEIPT_MODE"))))


def verify(root, expected, relay_mode):
    require(relay_mode in ("inline","buffered") and expected["mode"] == "transport", "mode")
    def read(path): return load_json(read_owned(root, Path(path), limit=32*1024*1024).decode("utf-8-sig"))
    cell = read("TestResults/rel755c8-cell.json")
    require(cell["schema"] == "REL755C8_CELL_V1" and cell["c9Schema"] == "REL755C9_CELL_V1"
            and cell["scope"] == "NONOFFICIAL_DIAGNOSTIC_ONLY" and cell["relayMode"] == relay_mode
            and all(cell[k] == v for k,v in expected.items()), "cell")
    c8 = read("TestResults/rel755c8-verification.json")
    require(c8["schema"] == "REL755C8_VERIFICATION_V1" and c8["officialEligible"] is False
            and all(c8[k] == v for k,v in expected.items()), "c8Receipt")
    result = dict(schema="REL755C9_VERIFICATION_V1", **expected, relayMode=relay_mode, officialEligible=False,
                  c8Status=c8["status"], scenarioOutcome=cell["scenarioOutcome"],
                  bootstrapOutcome=cell["bootstrapOutcome"], status="INCOMPLETE",
                  correlation="REQUIRES_INDEPENDENT_RAW_LOG_REVIEW")
    if cell["bootstrapOutcome"] != "success":
        return dict(result, status="BOOTSTRAP_NOT_READY")
    folders = [x for x in (root/"TestResults/app02d2").glob("*") if NONCE.fullmatch(x.name)]
    if len(folders) != 1: return dict(result, status="SCENARIO_NOT_RUN_OR_INCOMPLETE")
    folder = folders[0]
    rel = folder.relative_to(root)
    pairs, parent_pids, gaps = {}, set(), []
    starts = {p.name:p for p in folder.glob("d2-peer-*-*-start.json")
              if re.fullmatch(r"d2-peer-.+-[0-9a-f]{32}-start\.json",p.name)}
    ends = {p.name:p for p in folder.glob("d2-peer-*-*-end.json")
            if re.fullmatch(r"d2-peer-.+-[0-9a-f]{32}-end\.json",p.name)}
    for name, path in sorted(starts.items()):
        a = read(path.relative_to(root))
        bpath = ends.pop(name.removesuffix("-start.json")+"-end.json", None)
        if bpath is None:
            gaps.append("missingClientEnd:"+a["id"])
            continue
        p = read(bpath.relative_to(root))
        require(a["schema"] == p["schema"] == "D2_PEER_CLIENT_V1" and a["phase"] == "start" and p["phase"] == "end"
                and all(a[k] == p[k] for k in FIELDS) and p["source"] == expected["checkout"]
                and p["runId"] == folder.name and NONCE.fullmatch(p["id"]) and p["id"] not in pairs
                and a["timeoutMs"] == p["timeoutMs"] == 3000, "pair")
        if p["route"] == "LOCAL_DROP_ACK": continue
        pairs[p["id"]] = p
        trace_path = rel/f'rel755c7-{p["direction"]}-{p["id"]}.json'
        if (root/trace_path).is_file():
            q = read(trace_path)
            require(all(q[k]==p[k] for k in FIELDS) and q["schema"]=="REL755C7_CLIENT_V1"
                    and type(q["clientPid"]) is int and q["clientPid"]>0, "clientPid")
            parent_pids.add(q["clientPid"])
    if ends: gaps.append("orphanClientEnd")
    require(len(parent_pids) <= 1, "clientPidMultiplicity")
    reports = {i:dict(id=i, route=p["route"], tenant=p["tenant"], scope=p["direction"],
                      outcome=p["outcome"], elapsedMs=p["elapsedMs"], api={}, proxy={}, relay=[])
               for i,p in pairs.items()}
    receipts, witnessed, relayed = [], collections.Counter(), collections.Counter()
    seen_capture, child_roles = set(), set()
    for path in sorted(folder.glob("rel755c9-*-capture.json")):
        cap = read(path.relative_to(root))
        role, cid, pid = cap["role"], cap["captureId"], cap["childPid"]
        require(cap["schema"] == "REL755C9_CAPTURE_V1" and cap["source"] == expected["checkout"]
                and cap["runId"] == folder.name and cap["mode"] == relay_mode and role in ("api","proxy")
                and NONCE.fullmatch(cid) and cid not in seen_capture and type(pid) is int and pid>0
                and type(cap["parentPid"]) is int and cap["parentPid"]>0
                and (not parent_pids or cap["parentPid"] in parent_pids)
                and path.name == f"rel755c9-{role}-{cid}-capture.json"
                and cap["eof"] is True and type(cap["drained"]) is bool
                and all(nonnegative(cap[k]) for k in ("dropped","overflow","forwardFaults")), "capture")
        seen_capture.add(cid)
        if (role,pid) in child_roles: gaps.append("pidReuse:"+str(pid))
        child_roles.add((role,pid))
        receipts.append(cap)
        if cap["dropped"] or cap["overflow"] or cap["forwardFaults"] or not cap["drained"]:
            gaps.append("relayIncomplete:"+cid)
        stem = rel/f"rel755c9-{role}-{cid}"
        raw = read_records(root, stem.with_name(stem.name+"-witness.ndjson"), cap["witnessCount"])
        relay = read_records(root, stem.with_name(stem.name+"-relay.ndjson"), cap["relayCount"])
        pid_field = "apiPid" if role=="api" else "vitePid"
        for row in raw:
            ident, disposition = row["id"], row["disposition"]
            require(NONCE.fullmatch(ident) and row["schema"] == ("REL755C9_API_V1" if role=="api" else "REL755C9_PROXY_V1")
                    and row["mode"] == relay_mode and row[pid_field] == pid
                    and disposition in (("pipeline","completed","abort") if role=="api" else ("client-finish","client-close")), "witness")
            info = inspect_rows(row, role)
            if ident not in pairs:
                gaps.append("orphanWitness:"+ident)
                continue
            p = pairs[ident]
            require(row["route"] == p["route"] and p[pid_field] == pid
                    and disposition not in reports[ident][role], "witnessIdentity")
            reports[ident][role][disposition] = info
            witnessed[(ident,role,disposition)] += 1
            gaps.extend(f"{role}:{g}:{ident}" for g in info["gaps"])
        prior=-1
        for row in relay:
            ident = row["id"]
            require(NONCE.fullmatch(ident), "relayId")
            if ident not in pairs:
                gaps.append("orphanRelay:"+ident)
                continue
            p = pairs[ident]
            require(p[pid_field] == pid, "relayChild")
            prior, info = inspect_relay(row,cap,p,prior)
            reports[ident]["relay"].append(dict(role=role, childPid=pid, **info))
            if info["fault"]: gaps.append("forwardFault:"+ident)
            if row["kind"] == ("REL755C9_API" if role=="api" else "REL755C9_PROXY"):
                relayed[(ident,role,row["phase"])] += 1
    if witnessed != relayed: gaps.append("witnessRelayMismatch")
    for ident,p in pairs.items():
        r=reports[ident]
        for role,pid_field in (("api","apiPid"),("proxy","vitePid")):
            if (role,p[pid_field]) not in child_roles: gaps.append("missingCapture:"+role+":"+ident)
        if "pipeline" not in r["api"]: gaps.append("apiPipelineMissing:"+ident)
        if "completed" not in r["api"]: gaps.append("apiCompletionMissing:"+ident)
        if not r["proxy"]: gaps.append("proxySnapshotMissing:"+ident)
        if p["outcome"]=="RESPONSE_PARSED" and "client-finish" not in r["proxy"]:
            gaps.append("proxyFinishMissing:"+ident)
        if "pipeline" in r["api"] and "completed" in r["api"]:
            pipe=r["api"]["pipeline"]["markers"].get("pipeline-exit",[])
            done=r["api"]["completed"]["markers"].get("response-completed",[])
            if len(pipe)==len(done)==1 and done[0]>=pipe[0]:
                r["apiPipelineToCompletionMs"]=done[0]-pipe[0]
            else: gaps.append("apiCompletionOrder:"+ident)
        api_relay=[x for x in r["relay"] if x["role"]=="api" and x["kind"]=="D2_PEER_HTTP"]
        proxy_relay=[x for x in r["relay"] if x["role"]=="proxy" and x["kind"]=="DEV_HTTP_PROXY"]
        if not any(x["phase"]=="start" for x in api_relay) or not any(x["phase"]=="end" for x in api_relay):
            gaps.append("apiRelayLifecycleMissing:"+ident)
        if not any(x["phase"]=="ingress" for x in proxy_relay):
            gaps.append("proxyRelayIngressMissing:"+ident)
        gaps.extend(f"{gap}:{ident}" for gap in inspect_original_log_coverage(r))
    result.update(fixtureRunId=folder.name, captures=receipts, proxiedPairs=len(pairs), gaps=gaps,
                  requests=sorted(reports.values(),key=lambda p:p["elapsedMs"],reverse=True))
    if cell["scenarioOutcome"] != "success": return dict(result,status="SCENARIO_FAILED_OR_NOT_RUN")
    if c8["status"] != "SCENARIO_PASS_RAW_REVIEW_PENDING" or gaps:
        return dict(result,status="SCENARIO_PASS_DIAGNOSTICS_INCOMPLETE")
    return dict(result,status="SCENARIO_PASS_RAW_REVIEW_PENDING")


def main():
    expected=expected_context()
    mode=os.environ["RELAY_MODE"]
    try: result=verify(Path.cwd(),expected,mode)
    except (OSError,ValueError,TypeError,KeyError,AttributeError,IndexError) as ex:
        result=dict(schema="REL755C9_VERIFICATION_V1",**expected,relayMode=mode,officialEligible=False,
                    status="EVIDENCE_REJECTED",errorType=type(ex).__name__)
    with Path("TestResults/rel755c9-verification.json").open("x",encoding="utf-8") as f: json.dump(result,f,indent=2)
    print(result["status"])
    return 0 if result["status"]=="SCENARIO_PASS_RAW_REVIEW_PENDING" else 1


if __name__=="__main__": sys.exit(main())
