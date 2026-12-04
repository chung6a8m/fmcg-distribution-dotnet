"""F232-09C: independent setup Confirm evidence. Never a D.2 acceptance oracle."""
import argparse
import hashlib
import json
import re
from collections import defaultdict
from pathlib import Path

from verify_f23209_d2_witness import load, require, utc, sql_json_array, same_inventory
from verify_f23209b_extended import provenance, transport, exact_success_transport, classify_transaction

TENANTS = ("tenant-a", "tenant-b")
SCENES = [("tenant-a", "D2-UPGRADE"), ("tenant-b", "D2-UPGRADE")] + [
    (tenant, scene) for tenant in TENANTS
    for scene in ("D2-02", "D2-03", "D2-04", "D2-05", "D2-06", "D2-17")]
CORE = ("draft_read", "trip_read", "selection_read", "selection_binding",
        "lines_read", "clock", "policy_read", "order_batch", "source",
        "confirmation_insert", "source_line", "line_batch")
SUCCESS = ["connection_open", "transaction_started"] + [
    stage for stem in ("role", "command_lock", "command_lookup", "command_insert")
    for stage in (stem + "_enter", stem + "_returned")] + ["apply_enter"] + [
    stage for stem in CORE for stage in (stem + "_enter", stem + "_returned")] + [
    "apply_returned", "complete_enter", "complete_returned", "commit_enter", "commit_returned"]
ALLOWED = set(SUCCESS) | {"fault", "request_fault", "rollback_enter", "rollback_returned", "rollback_not_confirmed"}


def hex_id(value, digits):
    return isinstance(value, str) and re.fullmatch(r"[0-9a-fA-F]{" + str(digits) + r"}", value) is not None


def guid(value):
    return isinstance(value, str) and re.fullmatch(
        r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", value) is not None and int(value.replace("-", ""), 16) != 0


def sha(value):
    return hashlib.sha256(value.encode("utf-8")).hexdigest().upper()


def key_identity(identity):
    require(identity["tenant"] in TENANTS, "invalid tenant")
    actor = "d1-" + identity["tenant"][-1] + "-sales"
    require(identity["actor"] == actor and hex_id(identity["commandId"], 32)
            and int(identity["commandId"], 16) != 0 and identity["commandId"] == identity["commandId"].lower(),
            "invalid original Confirm identity")
    producer = "C2-" + sha(actor)
    require(identity["producer"] == producer
            and identity["sourceNumber"] == "C2-" + sha(producer + "/" + identity["commandId"]),
            "C2 producer/source derivation mismatch")
    require(guid(identity["orderId"]) and guid(identity["tripId"]), "invalid order/trip identity")


def sql_outcome(row, identity):
    for field in ("producer", "commandId", "sourceNumber", "orderId", "tripId"):
        require(str(row[field]).lower() == str(identity[field]).lower(), "SQL original identity mismatch " + field)
    commands = sql_json_array(row, "commands")
    require(type(row["commandCount"]) is int and row["commandCount"] == len(commands) <= 1,
            "SQL command cardinality")
    require(row["draftCount"] == row["draftLines"] == 1, "original draft/line mismatch")
    if not commands:
        require(row["orderCount"] == row["confirmationCount"] == row["confirmedLines"] == row["linkedLines"] == 0
                and row["confirmSourceId"] is None, "unobserved command has partial Confirm effects")
        return "NO_COMMAND_OBSERVED", None
    command = commands[0]
    require(command["actor"] == identity["actor"] and guid(command["commandRowId"]), "SQL actor/row mismatch")
    sources = sql_json_array(command, "sources")
    if command["status"] == "APPLIED":
        require(command["outcomeCode"] == "C2_ORDER_CONFIRMED" and len(sources) == 1,
                "APPLIED Confirm outcome/source mismatch")
        source = sources[0]
        require(guid(source["sourceId"]) and source["sourceKind"] == "A_CONFIRM"
                and source["sourceNumber"] == identity["sourceNumber"]
                and source["tripId"].lower() == identity["tripId"].lower()
                and source["sourceId"].lower() == str(row["confirmSourceId"]).lower()
                and row["orderCount"] == row["confirmationCount"] == row["confirmedLines"] == row["linkedLines"] == 1,
                "Confirm source/order/line lineage mismatch")
        return "DURABLE_APPLIED", source["sourceId"]
    if command["status"] == "REJECTED":
        require(not sources and row["orderCount"] == row["confirmationCount"] == row["confirmedLines"] == row["linkedLines"] == 0
                and row["confirmSourceId"] is None, "rejected Confirm has effects")
        return "DURABLE_REJECTED", None
    return "NONTERMINAL_OBSERVED", None


def statement_offsets_available(row):
    start, end = row.get("statementStartOffset"), row.get("statementEndOffset")
    return type(start) is int and start >= 0 and type(end) is int and (end == -1 or end >= start)


def plan_key(row):
    if not isinstance(row, dict):
        return None
    h = row.get("planHandle")
    start, end = row.get("statementStartOffset"), row.get("statementEndOffset")
    if (not isinstance(h, str) or len(h) < 2 or len(h) > 128 or len(h) % 2
            or not re.fullmatch(r"[0-9a-fA-F]+", h) or not int(h, 16)
            or not statement_offsets_available(row)):
        return None
    return h.upper(), start, end


def sample_candidates(samples, extended):
    require(samples, "no usable samples")
    candidates = {}
    for sample in samples:
        require(utc(sample["startedUtc"]) <= utc(sample["utc"])
                and sample["truncated"] is False and isinstance(sample["rows"], list),
                "invalid or truncated SQL sample")
        for row in sample["rows"]:
            require(type(row["spid"]) is int and row["spid"] > 0, "invalid sample SPID")
            for name in ("requestId", "cpuMs", "elapsedMs", "logicalReads"):
                require(type(row[name]) is int and row[name] >= 0, "invalid sample " + name)
            require(all(name in row for name in (
                "planHandle", "statementHash", "queryHash", "queryPlanHash", "statementStartOffset",
                "statementEndOffset", "requestStatus", "requestCommand", "connectionId", "transactionId")),
                "missing extended sample columns")
            for name, digits in (("statementHash", 64), ("queryHash", 16), ("queryPlanHash", 16)):
                require(row[name] is None or hex_id(row[name], digits), "invalid sample hash")
            handle = row["planHandle"]
            require(handle is None or (isinstance(handle, str) and len(handle) <= 128 and len(handle) % 2 == 0
                    and re.fullmatch(r"[0-9a-fA-F]*", handle)), "invalid sample plan handle")
            # The hosted DMV capture includes start/end=-1/-1. Preserve its
            # request counters, but never turn unknown offsets (or the raw
            # fallback batch hash/family) into a statement/cache identity.
            for name, minimum in (("statementStartOffset", -1), ("statementEndOffset", -1), ("transactionId", 0)):
                require(row[name] is None or (type(row[name]) is int and row[name] >= minimum), "invalid sample " + name)
            start, end = row["statementStartOffset"], row["statementEndOffset"]
            require(start is None or end is None or start == -1 or end == -1 or end >= start,
                    "invalid sample statement offset order")
            require(row["connectionId"] is None or (isinstance(row["connectionId"], str) and re.fullmatch(
                r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}", row["connectionId"])),
                "invalid sample connection identity")
            if extended:
                # These CASE projections always return an allowlisted string.
                # All-null legacy columns cannot prove extended SQL ran, even
                # if a mode label was mistakenly added to a basic collector.
                require(row["requestStatus"] in (
                    "running", "runnable", "suspended", "sleeping", "background", "rollback", "pending", "other")
                    and row["requestCommand"] in (
                    "SELECT", "INSERT", "UPDATE", "DELETE", "EXECUTE", "EXECUTE RPC",
                    "COMMIT TRANSACTION", "ROLLBACK TRANSACTION", "other"),
                    "invalid extended sample request status/command")
            key = plan_key(row)
            if key is not None:
                candidates[key] = max(candidates.get(key, 0), row["cpuMs"])
    return candidates


def plan_metadata(events, samples, candidates, database_id):
    plans = [e for e in events if e["event"] == "confirmPlanMetadata"]
    require(len(plans) == 1, "missing/duplicate plan metadata attempt")
    require(candidates is not None, "plan metadata cannot be validated without valid samples")
    plan = plans[0]
    require(utc(samples[-1]["utc"]) <= utc(plan["startedUtc"]) <= utc(plan["utc"]) <= utc(events[-1]["utc"]),
            "plan cache read not after final sample")
    require(type(plan["candidateCount"]) is int and type(plan["candidateOverflow"]) is bool,
            "invalid plan candidate accounting")
    require(isinstance(plan["selected"], list), "invalid selected plan array")
    selected = [plan_key(k) for k in plan["selected"]]
    require(None not in selected and len(selected) == len(set(selected)) <= 16, "invalid selected plan keys")
    bad = []
    if not plan["candidateOverflow"]:
        require(plan["candidateCount"] == len(candidates), "plan candidate count mismatch")
        expected = sorted(candidates, key=lambda k: (-candidates[k], k))[:16]
        require(selected == expected, "plan CPU priority mismatch")
    else:
        require(plan["candidateCount"] == 256 and set(selected) <= set(candidates), "plan candidate bound mismatch")
        bad.append("planCandidateOverflow")
    cache = {}
    if plan["status"] in ("observed", "noPlanHandleObserved"):
        require((plan["status"] == "noPlanHandleObserved") == (len(selected) == 0),
                "plan status/selected handles mismatch")
        rows = plan["rows"]
        require(isinstance(rows, list), "invalid cached metadata array")
        same_inventory(selected, [plan_key(r) for r in rows], "cached metadata inventory")
        for row in rows:
            require(row["cacheStatus"] in ("MATCHED", "CACHE_MISS_OR_OTHER_DB", "STATEMENT_CACHE_MISS"),
                    "invalid cache status")
            for name in ("queryHash", "queryPlanHash"):
                require(row[name] is None or hex_id(row[name], 16), "invalid cached plan hash")
            if row["cacheStatus"] == "MATCHED":
                require(type(row["databaseId"]) is int and row["databaseId"] > 0, "cache database missing")
                require(database_id is None or row["databaseId"] == database_id, "cached plan database mismatch")
                for name in ("compileCpuMs", "compileTimeMs", "compileMemoryKb", "executionCount",
                             "lastWorkerUs", "lastElapsedUs", "lastLogicalReads"):
                    require(row[name] is None or (type(row[name]) is int and row[name] >= 0),
                            "invalid plan metadata " + name)
            cache[plan_key(row)] = row
    else:
        require(plan["status"] == "unavailable", "unknown cache observation result")
        bad.append("planMetadataUnavailable")
    return cache, {"candidateCount": plan["candidateCount"], "selected": len(selected),
                   "cacheMatched": sum(r["cacheStatus"] == "MATCHED" for r in cache.values()),
                   "cacheStatus": plan["status"]}, bad


def observer(directory, tenant, source, nonce, database_id=None):
    prefix = directory / f"d2-peer-setup-{tenant}"
    startup = load(Path(str(prefix) + "-observer.json"))
    cleanup = load(Path(str(prefix) + "-cleanup.json"))
    for record in (startup, cleanup):
        require(record["source"] == source and record["runId"] == nonce and record["tenant"] == tenant
                and record["scope"] == "setup", "observer identity mismatch")
    require(startup["status"] == "ready" and cleanup["exitCode"] == 0
            and cleanup["cleanup"] != "unconfirmed", "observer startup/reap incomplete")
    events = [json.loads(s) for s in Path(str(prefix) + "-sql.ndjson").read_text(encoding="utf-8-sig").splitlines()]
    require(all(isinstance(e, dict) for e in events), "invalid observer event")
    require(events and events[0]["event"] == "start" and events[-1]["event"] == "stop", "observer terminal missing")
    require(events[0]["source"] == source and events[0]["runId"] == nonce and events[0]["tenant"] == tenant
            and events[0]["scope"] == "setup", "observer sample provenance")
    require(events[-1]["reason"] == "parentEnded" and events[-1]["finalSampleStatus"] == "usable", "observer stop incomplete")
    raw_samples = [e for e in events if e["event"] == "sample"]
    bad = [e["event"] for e in events if e["event"] in ("sampleUnavailable", "unavailable") or e.get("truncated")]
    available = [e for e in events if e["event"] == "available"]
    mode = events[0].get("observationMode")
    mode_ok = len(available) == 1 and mode == available[0].get("observationMode") == "confirmStatementPlan"
    if not mode_ok:
        bad.append("extended Confirm observation mode missing, basic or inconsistent")
    samples, candidates = [], None
    try:
        candidates = sample_candidates(raw_samples, mode_ok)
        if mode_ok:
            samples = raw_samples
    except (KeyError, TypeError, ValueError) as exc:
        bad.append("SQL samples unavailable: " + type(exc).__name__ + ": " + str(exc))
    cache = {}
    detail = {"candidateCount": None, "selected": 0, "cacheMatched": 0, "cacheStatus": "unavailable"}
    try:
        observed_cache, detail, plan_gaps = plan_metadata(events, raw_samples, candidates, database_id)
        bad.extend(plan_gaps)
        if mode_ok and samples:
            cache = observed_cache
        else:
            detail = {**detail, "cacheMatched": 0, "cacheStatus": "unavailable"}
    except (KeyError, TypeError, ValueError) as exc:
        bad.append("plan metadata unavailable: " + type(exc).__name__ + ": " + str(exc))
    return samples, cache, {"tenant": tenant, "observationMode": mode, "samples": len(samples),
                            "rawSampleCount": len(raw_samples), "sampleStatus": "AVAILABLE" if samples else "UNAVAILABLE",
                            "statementOffsetsUnavailableRows": sum(
                                not statement_offsets_available(row) for sample in samples for row in sample["rows"])
                                if samples else None,
                            "planMetadataAttempts": sum(e["event"] == "confirmPlanMetadata" for e in events),
                            "gaps": bad, **detail}


def sample_matches(samples, cache, tx, api_start, api_end, dbid):
    spid = tx["spid"]
    if spid is None:
        return []
    stages = tx["stages"]
    begin = next((s["utc"] for s in stages if s["phase"] == "connection_open"), api_start["utc"])
    matches = []
    for sample in samples:
        if utc(sample["startedUtc"]) > utc(api_end["utc"]) or utc(sample["utc"]) < utc(begin):
            continue
        for row in sample["rows"]:
            if row["spid"] != spid:
                continue
            plan = cache.get(plan_key(row))
            if plan and plan["cacheStatus"] == "MATCHED":
                require(plan["databaseId"] == dbid, "cached plan database mismatch")
                comparable = [(row.get(k), plan.get(k)) for k in ("queryHash", "queryPlanHash")]
                if any(a and b and int(a, 16) and int(b, 16) and a.upper() != b.upper() for a, b in comparable):
                    match = "CACHE_HASH_MISMATCH"
                else:
                    match = "CACHE_KEY_MATCHED"
            else:
                match = plan["cacheStatus"] if plan else "NO_CACHE_METADATA"
            matches.append({"startedUtc": sample["startedUtc"], "utc": sample["utc"], "sample": row,
                            "statementAttribution": "OFFSETS_AVAILABLE" if statement_offsets_available(row)
                                else "UNAVAILABLE_OFFSETS",
                            "cacheMatch": match, "cacheMetadata": plan})
    return matches


def inspect_command(identity, start, end, response, records, row, snap, samples, cache):
    key_identity(identity)
    id = identity["id"]
    require(start["id"] == end["id"] == response["id"] == id and start["route"] == end["route"] == "C2_CONFIRM"
            and start["tenant"] == end["tenant"] == identity["tenant"]
            and start["phase"] == "start" and end["phase"] == "end"
            and start["timeoutMs"] == end["timeoutMs"] == 3000
            and start["apiPid"] == end["apiPid"] and start["vitePid"] == end["vitePid"]
            and start["startedUtc"] == end["startedUtc"]
            and utc(start["startedUtc"]) <= utc(end["endedUtc"]) <= utc(response["utc"])
            and end["status"] == response["status"], "client identity/terminal mismatch")
    require(utc(response["utc"]) <= utc(snap["startedUtc"]), "snapshot precedes client terminal")
    observed, source_id = sql_outcome(row, identity)
    starts, ends, proxy = transport(records, id, "C2_CONFIRM")
    require(len(starts) == len(ends) == 1, "missing original API terminal")
    api_start, api_end = starts[0], ends[0]
    require(api_start["apiPid"] == api_end["apiPid"] == start["apiPid"]
            and all(p["vitePid"] == start["vitePid"] for p in proxy.values()), "relay PID mismatch")
    tx = api_end["confirmTransaction"]
    stages = tx["stages"]
    names = [s["phase"] for s in stages]
    require(tx["truncated"] is False and names and set(names) <= ALLOWED
            and all(0 <= a["elapsedMs"] <= b["elapsedMs"] for a, b in zip(stages, stages[1:]))
            and all(utc(api_start["utc"]) <= utc(s["utc"]) <= utc(api_end["utc"]) for s in stages),
            "invalid or incomplete transaction stages")
    if "connection_open" in names:
        require(type(tx["spid"]) is int and tx["spid"] > 0 and guid(tx["clientConnectionId"]),
                "SQL connection identity missing")
    disposition = classify_transaction(stages, observed, snap["startedUtc"])
    require(disposition != "CONFLICTING_TERMINALS", "conflicting transaction terminals")
    if end["outcome"] == "RESPONSE_PARSED" and end["status"] == 200:
        exact_success_transport(starts, ends, proxy, 200)
        require(names == SUCCESS and observed == "DURABLE_APPLIED"
                and disposition == "COMMIT_RETURNED_AND_DURABLE"
                and str(source_id).lower() == str(response["responseSource"]).lower(),
                "successful Confirm has incomplete or inconsistent evidence")
    elif end["outcome"] == "RESPONSE_PARSED" and not api_end["faulted"]:
        exact_success_transport(starts, ends, proxy, end["status"])
    else:
        require("ingress" in proxy and "upstream-request" in proxy, "faulted Confirm proxy ingress missing")
    matches = sample_matches(samples, cache, tx, api_start, api_end, snap["databaseId"])
    phase_times = []
    for a, b in zip(stages, stages[1:]):
        phase_times.append({"from": a["phase"], "to": b["phase"], "deltaMs": b["elapsedMs"] - a["elapsedMs"]})
    phase_times.sort(key=lambda p: -p["deltaMs"])
    return {"identity": identity, "clientOutcome": end["outcome"], "clientElapsedMs": end["elapsedMs"],
            "apiElapsedMs": api_end["elapsedMs"], "apiFaulted": api_end["faulted"],
            "requestAborted": api_end["requestAborted"], "responseStarted": api_end["responseStarted"],
            "proxyPhases": sorted(proxy), "sqlObserved": observed, "sourceId": source_id,
            "transactionDisposition": disposition, "spid": tx["spid"], "clientConnectionId": tx["clientConnectionId"],
            "stages": stages, "longestStageIntervals": phase_times[:5], "matchedSamples": matches,
            "note": "CPU is cumulative request CPU; sampled statement/hash and cache metadata are not proof of compilation/execution causation. With unavailable offsets, raw hash/family are batch context only."}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, default=Path("TestResults"))
    parser.add_argument("--source", required=True)
    parser.add_argument("--run", required=True)
    parser.add_argument("--attempt", required=True)
    args = parser.parse_args()
    summary = {"schema": "F23209C_REVIEW_V1", "source": args.source, "githubRun": args.run,
               "attempt": args.attempt, "diagnosticOnly": True, "rootCause": "NOT_CERTIFIED",
               "browser": "NOT_EXECUTED", "matrix": "NOT_EXECUTED", "commands": [], "observers": [], "gaps": []}
    try:
        reports = list((args.root / "app02d2").glob("*/f23209c-setup.json"))
        require(len(reports) == 1, "missing/duplicate setup receipt")
        directory = reports[0].parent
        nonce = directory.name
        require(hex_id(nonce, 32), "invalid scratch nonce")
        def prov(row, schema):
            provenance(row, args.source, nonce, args.run, args.attempt, schema)
        setup = load(reports[0])
        prov(setup, "F23209C_SETUP_V1")
        require(setup["initializeOutcome"] in ("RETURNED", "FAILED") and setup["browser"] == setup["matrix"] == "NOT_EXECUTED",
                "invalid setup-only disposition")
        summary["initializeOutcome"] = setup["initializeOutcome"]
        scenes = []
        for index, path in enumerate(sorted(directory.glob("f23209c-scene-*.json")), 1):
            scene = load(path)
            prov(scene, "F23209C_SCENE_V1")
            require(scene["index"] == index, "scene index mismatch")
            scenes.append((scene["tenant"], scene["scene"]))
        require(len(scenes) == setup["sceneCount"] and scenes == SCENES[:len(scenes)], "setup scene prefix mismatch")
        summary["scenesReached"] = len(scenes)
        summary["scenesExpected"] = len(SCENES)
        if setup["initializeOutcome"] == "RETURNED":
            require(scenes == SCENES, "returned setup missing original scene inventory")
            inv = load(directory / "d2-setup-inventory.json")
            require(inv["source"] == args.source and inv["runId"] == nonce and inv["loadCount"] == 28,
                    "predecessor setup Load inventory missing")
        require(not (directory / "sql-review.json").exists(), "setup-only run executed matrix")
        relay = load(directory / "f23209b-relay.json")
        prov(relay, "F23209B_RELAY_V1")
        require(relay["dropped"] == 0 and len(relay["records"]) <= 4096, "relay incomplete")
        records = defaultdict(list)
        for row in relay["records"]:
            require(hex_id(row["id"], 32) and row["schema"] in ("D2_PEER_API_V1", "DEV_HTTP_PROXY_V1"), "invalid relay record")
            records[row["id"]].append(row)
        identities = {}
        for path in directory.glob("f23209c-*-identity.json"):
            receipt = load(path)
            prov(receipt, "F23209C_IDENTITY_V1")
            identity = receipt["identity"]
            key = identity["id"]
            require(hex_id(key, 32) and key not in identities, "duplicate or malformed original identity")
            require(1 <= identity["sceneIndex"] <= len(scenes)
                    and scenes[identity["sceneIndex"] - 1] == (identity["tenant"], identity["scene"]), "scene/command mismatch")
            identities[key] = identity
        indices = sorted(v["sceneIndex"] for v in identities.values())
        require(indices == list(range(1, len(indices) + 1)) and len(indices) == setup["confirmCount"],
                "original Confirm scene inventory mismatch")
        if setup["initializeOutcome"] == "RETURNED":
            require(len(indices) == 14, "returned setup requires 14 Confirms")
        clients = {}
        for path in directory.glob("d2-peer-setup-*-start.json"):
            rec = load(path)
            if rec["route"] == "C2_CONFIRM":
                require(rec["source"] == args.source and rec["runId"] == nonce and rec["direction"] == "setup"
                        and rec["id"] not in clients, "client start provenance")
                clients[rec["id"]] = rec
        same_inventory(list(clients), list(identities), "Confirm starts")
        same_inventory(list(identities), [load(p)["id"] for p in directory.glob("f23209c-*-response.json")],
                       "Confirm response receipts")
        for tenant in TENANTS:
            keys = {k for k, v in identities.items() if v["tenant"] == tenant}
            snap = load(directory / f"f23209c-{tenant}-snapshot.json")
            prov(snap, "F23209C_SNAPSHOT_V1")
            require(snap["tenant"] == tenant and snap["database"] == f"Fmcg_App00_{nonce}_{tenant[-1].upper()}"
                    and snap["requestCount"] == len(keys), "snapshot identity/count mismatch")
            if keys:
                require(snap["readOutcome"] == "OBSERVED" and type(snap["databaseId"]) is int and snap["databaseId"] > 0
                        and utc(snap["startedUtc"]) <= utc(snap["endedUtc"]), "snapshot unavailable")
                sql = {r["correlationId"]: r for r in snap["rows"]}
                same_inventory(list(keys), [r["correlationId"] for r in snap["rows"]], "SQL Confirm inventory")
            else:
                require(snap["readOutcome"] == "NOT_EXECUTED" and snap["rows"] is None, "unexecuted tenant has SQL claims")
                sql = {}
            # Observer validity does not determine the independently observed
            # command outcome. An unavailable/untrusted collector contributes
            # no rows or cache entries, remains a failing gap, and cannot stop
            # inspection of the other tenant.
            try:
                samples, cache, obs = observer(directory, tenant, args.source, nonce, snap["databaseId"])
            except (OSError, KeyError, TypeError, ValueError) as exc:
                samples, cache = [], {}
                obs = {"tenant": tenant, "samples": 0, "rawSampleCount": None, "sampleStatus": "UNAVAILABLE",
                       "observationMode": None, "candidateCount": None, "selected": 0, "cacheMatched": 0,
                       "cacheStatus": "unavailable", "gaps": [type(exc).__name__ + ": " + str(exc)]}
            summary["observers"].append(obs)
            summary["gaps"].extend(tenant + ": " + g for g in obs["gaps"])
            for key in sorted(keys, key=lambda k: identities[k]["sceneIndex"]):
                try:
                    end = load(directory / f"d2-peer-setup-{key}-end.json")
                    require(end["source"] == args.source and end["runId"] == nonce and end["direction"] == "setup",
                            "client end provenance")
                    response = load(directory / f"f23209c-{key}-response.json")
                    prov(response, "F23209C_RESPONSE_V1")
                    result = inspect_command(identities[key], clients[key], end, response, records,
                                             sql[key], snap, [], {})
                    result["sampleStatus"] = obs["sampleStatus"]
                    # Keep valid identity/transport/commit evidence even if a
                    # separate sample/cache attribution check fails.
                    try:
                        starts, ends, _ = transport(records, key, "C2_CONFIRM")
                        result["matchedSamples"] = sample_matches(
                            samples, cache, ends[0]["confirmTransaction"], starts[0], ends[0], snap["databaseId"])
                    except (KeyError, TypeError, ValueError) as exc:
                        result["sampleStatus"] = "UNAVAILABLE"
                        result["matchedSamples"] = []
                        summary["gaps"].append(key + ": sample attribution unavailable: " + type(exc).__name__ + ": " + str(exc))
                    summary["commands"].append(result)
                    if result["clientOutcome"] != "RESPONSE_PARSED" and not result["matchedSamples"]:
                        summary["gaps"].append(key + ": no matched SQL samples on failed Confirm")
                except Exception as exc:
                    summary["gaps"].append(key + ": " + type(exc).__name__ + ": " + str(exc))
        summary["confirmCount"] = len(identities)
        require(len(summary["commands"]) == len(identities), "incomplete command evidence")
    except Exception as exc:
        summary["gaps"].append(type(exc).__name__ + ": " + str(exc))
    summary["diagnostics"] = "COMPLETE" if not summary["gaps"] and len(summary["observers"]) == 2 else "INCOMPLETE"
    args.root.mkdir(parents=True, exist_ok=True)
    (args.root / "f23209c-review.json").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf-8")
    print(json.dumps({**summary, "commands": [
        {k: c[k] for k in ("identity", "clientOutcome", "clientElapsedMs", "apiElapsedMs", "transactionDisposition",
                           "sqlObserved", "spid", "longestStageIntervals", "sampleStatus")} | {"matchedSamples": len(c["matchedSamples"])}
        for c in summary["commands"]]}, indent=2))
    return 0 if summary["diagnostics"] == "COMPLETE" else 1


if __name__ == "__main__":
    raise SystemExit(main())
