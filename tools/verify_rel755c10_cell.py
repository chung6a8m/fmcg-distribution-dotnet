"""Nonofficial C10: bind original sink calls to raw parent captures by exact line hash."""
import collections
import json
import os
import re
import sys
from pathlib import Path

from verify_app00a_jobs import load_json
from verify_dev_http_evidence import read_owned, require
from verify_rel755c9_cell import expected_context, millis, nonnegative, read_records, NONCE

KINDS = {"D2_PEER_HTTP": {"start", "end"}, "REL755C8_SQL_TRACE": {"record"},
         "REL755C8_SQL_ABORT": {"record"}, "REL755C8_SQL_COMPLETION": {"record"}}
HASH = re.compile(r"[0-9a-f]{64}\Z")


def key(row, pid):
    kind = row["kind"]
    require(kind in KINDS and row["phase"] in KINDS[kind] and NONCE.fullmatch(row["id"])
            and isinstance(row["route"], str) and HASH.fullmatch(row["lineHash"]), "originalIdentity")
    return (pid, row["id"], row["route"], kind, row["phase"], row["lineHash"])


def inspect_sink(row, pid, mode):
    require(row["schema"] == "REL755C10_SINK_V1" and row["mode"] == mode
            and type(row["apiPid"]) is int and row["apiPid"] == pid, "sinkIdentity")
    identity = key(row, pid)
    require(type(row["sequence"]) is int and row["sequence"] > 0
            and all(type(row[k]) is int and row[k] > 0 for k in ("callerThread", "sinkThread")), "sinkSequence")
    a, b, c = (row[k] for k in ("dispatchMs", "sinkStartMs", "sinkEndMs"))
    require(all(millis(x) for x in (a, b, c, row["serializationMs"])) and a <= b <= c, "sinkTime")
    delivery = row["delivery"]
    require(delivery in (("sync",) if mode == "sync" else ("queued", "overflow-inline"))
            and (row["callerThread"] != row["sinkThread"] if delivery == "queued"
                 else row["callerThread"] == row["sinkThread"])
            and type(row["fault"]) is bool and type(row["metadataFallback"]) is bool, "sinkDelivery")
    return identity, dict(row, sinkMs=c-b, admissionToSinkMs=b-a,
                          queueMs=b-a if delivery == "queued" else None)


def queued_worker_gaps(reports, pid):
    queued = sorted((r for r in reports if r["delivery"] == "queued"),
                    key=lambda r: (r["sinkStartMs"], r["sinkEndMs"], r["sequence"]))
    gaps = []
    if len({r["sinkThread"] for r in queued}) > 1:
        gaps.append("queuedWorkerMultiplicity:" + str(pid))
    if any(a["sinkEndMs"] > b["sinkStartMs"] for a, b in zip(queued, queued[1:])):
        gaps.append("queuedSinkOverlap:" + str(pid))
    return gaps


def original_inventory(relay):
    return collections.Counter((r["childPid"], r["id"], r["route"], r["kind"], r["phase"], r["sequence"])
                               for r in relay if r["kind"] in KINDS)


def c9_original_inventory(requests):
    return collections.Counter((r["childPid"], p["id"], p["route"], r["kind"], r["phase"], r["sequence"])
                               for p in requests for r in p["relay"]
                               if r["role"] == "api" and r["kind"] in KINDS)


def compare_capture(relay, rows, pid, mode):
    expected, observed = collections.Counter(), collections.Counter()
    by_key = collections.defaultdict(list)
    sequences, gaps, reports = set(), [], []
    for row in relay:
        if row["kind"] not in KINDS:
            continue
        require(row["schema"] == "REL755C9_RELAY_V1" and row["childPid"] == pid, "relayPid")
        identity = key(row, pid)
        a, b, c = (row[k] for k in ("receivedMs", "forwardStartMs", "forwardEndMs"))
        require(all(millis(x) for x in (a,b,c)) and a <= b <= c, "relayTime")
        expected[identity] += 1
        by_key[identity].append(dict(sequence=row["sequence"], queueMs=b-a, forwardMs=c-b))
    for row in rows:
        identity, report = inspect_sink(row, pid, mode)
        require(row["sequence"] not in sequences, "duplicateSinkSequence")
        sequences.add(row["sequence"])
        observed[identity] += 1
        if row["fault"] or row["metadataFallback"] or row["delivery"] == "overflow-inline":
            gaps.append("sinkFaultOrFallback:" + row["id"] + ":" + str(row["sequence"]))
        # Bind a unique exact original line; duplicate identical lines remain a multiset,
        # never invent a temporal pairing across the two processes.
        candidates = by_key.get(identity, [])
        report["parentRelay"] = candidates[0] if len(candidates) == 1 else None
        reports.append(report)
    gaps.extend(queued_worker_gaps(reports, pid))
    if sequences and (min(sequences) != 1 or max(sequences) != len(sequences)):
        gaps.append("sinkSequenceGap:" + str(pid))
    for identity, count in (expected-observed).items():
        gaps.append("missingSink:" + ":".join(map(str, identity)) + ":" + str(count))
    for identity, count in (observed-expected).items():
        gaps.append("orphanSink:" + ":".join(map(str, identity)) + ":" + str(count))
    return reports, gaps, sum(expected.values())


def verify(root, expected, sink_mode, iteration):
    require(sink_mode in ("sync", "queued") and iteration in ("1", "2"), "experiment")
    def read(path):
        return load_json(read_owned(root, Path(path), limit=32*1024*1024).decode("utf-8-sig"))
    cell = read("TestResults/rel755c8-cell.json")
    require(cell["c10Schema"] == "REL755C10_CELL_V1" and cell["sinkMode"] == sink_mode
            and cell["iteration"] == iteration and cell["relayMode"] == "buffered"
            and cell["scope"] == "NONOFFICIAL_DIAGNOSTIC_ONLY"
            and all(cell[k] == v for k,v in expected.items()), "cell")
    c9 = read("TestResults/rel755c9-verification.json")
    require(c9["schema"] == "REL755C9_VERIFICATION_V1" and c9["officialEligible"] is False
            and c9["relayMode"] == "buffered" and all(c9[k] == v for k,v in expected.items()), "c9Receipt")
    result = dict(schema="REL755C10_VERIFICATION_V1", **expected, sinkMode=sink_mode, iteration=iteration,
                  relayMode="buffered", officialEligible=False, c9Status=c9["status"],
                  scenarioOutcome=cell["scenarioOutcome"], bootstrapOutcome=cell["bootstrapOutcome"],
                  correlation="REQUIRES_INDEPENDENT_RAW_LOG_REVIEW",
                  apiDrainProof="NOT_OBSERVED")
    if cell["bootstrapOutcome"] != "success":
        return dict(result, status="BOOTSTRAP_NOT_READY")
    if "fixtureRunId" not in c9:
        return dict(result, status="SCENARIO_NOT_RUN_OR_INCOMPLETE")
    nonce = c9["fixtureRunId"]
    require(NONCE.fullmatch(nonce), "fixture")
    folder = Path("TestResults/app02d2") / nonce
    gaps, reports, captures, expected_count = [], [], [], 0
    seen_pids = set()
    raw_inventory = collections.Counter()
    c9_requests = {r["id"]: r for r in c9["requests"]}
    require(len(c9_requests) == len(c9["requests"]), "requestIdentity")
    for cap in c9["captures"]:
        if cap["role"] != "api":
            continue
        pid, cid = cap["childPid"], cap["captureId"]
        require(type(pid) is int and pid > 0 and pid not in seen_pids and NONCE.fullmatch(cid)
                and cap["source"] == expected["checkout"] and cap["runId"] == nonce, "captureIdentity")
        seen_pids.add(pid)
        stem = folder / ("rel755c9-api-" + cid)
        require(read(stem.with_name(stem.name+"-capture.json")) == cap, "captureReceipt")
        require(cap["sinkMode"] == sink_mode and nonnegative(cap["sinkDropped"]), "captureMode")
        if cap["sinkDropped"] or not cap["drained"] or cap["dropped"] or cap["overflow"] or cap["forwardFaults"]:
            gaps.append("captureIncomplete:" + cid)
        relay = read_records(root, stem.with_name(stem.name+"-relay.ndjson"), cap["relayCount"])
        rows = read_records(root, stem.with_name(stem.name+"-sink.ndjson"), cap["sinkCount"])
        local, local_gaps, count = compare_capture(relay, rows, pid, sink_mode)
        expected_count += count
        raw_inventory.update(original_inventory(relay))
        for report in local:
            request = c9_requests.get(report["id"])
            if request is None or request["route"] != report["route"]:
                gaps.append("unboundSink:" + report["id"])
            reports.append(report)
        gaps.extend(local_gaps)
        captures.append(dict(captureId=cid, apiPid=pid, parentPid=cap["parentPid"],
                             originalLines=count, sinkRows=len(rows), dropped=cap["sinkDropped"],
                             parentEof=cap["eof"], parentDrained=cap["drained"],
                             apiDrainProof="NOT_OBSERVED"))
    # C9 F210-01 already checks original caller-side operations against relay
    # counts. Reconcile the C10 original inventory against C9 independently.
    c9_inventory = c9_original_inventory(c9_requests.values())
    if not captures or not reports or raw_inventory != c9_inventory:
        gaps.append("c9OriginalInventoryMismatch")
    result.update(fixtureRunId=nonce, originalLines=expected_count, sinkRows=len(reports),
                  captures=captures, gaps=gaps, records=reports)
    if cell["scenarioOutcome"] != "success":
        return dict(result, status="SCENARIO_FAILED_OR_NOT_RUN")
    if c9["status"] != "SCENARIO_PASS_RAW_REVIEW_PENDING" or gaps:
        return dict(result, status="SCENARIO_PASS_DIAGNOSTICS_INCOMPLETE")
    return dict(result, status="SCENARIO_PASS_RAW_REVIEW_PENDING")


def main():
    expected = expected_context()
    mode, iteration = os.environ["SINK_MODE"], os.environ["C10_ITERATION"]
    try:
        result = verify(Path.cwd(), expected, mode, iteration)
    except (OSError, ValueError, TypeError, KeyError, AttributeError, IndexError) as ex:
        result = dict(schema="REL755C10_VERIFICATION_V1", **expected, sinkMode=mode, iteration=iteration,
                      officialEligible=False, status="EVIDENCE_REJECTED", errorType=type(ex).__name__)
    with Path("TestResults/rel755c10-verification.json").open("x", encoding="utf-8") as out:
        json.dump(result, out, indent=2)
    print(result["status"])
    return 0 if result["status"] == "SCENARIO_PASS_RAW_REVIEW_PENDING" else 1


if __name__ == "__main__":
    sys.exit(main())
