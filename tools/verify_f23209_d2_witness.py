"""Non-gating F232-09: verify diagnostic coverage, not a replacement D.2 oracle."""
import argparse
import json
import re
from datetime import datetime
from pathlib import Path

SCOPES = ("D2-08-A", "D2-08-B", "D2-12-A", "D2-12-B")
IDENTITY_STAGES = ["f232-identity-seed", "f232-identity-foreign-seed",
                   "f232-identity-cash", "f232-identity-negative"]
RACE_STAGES = ["f232-race-seed", "f232-race-bank-inputs", "f232-race-opening",
               "f232-race-post", "f232-race-reconcile"]
OLD_STAGES = ["f232-old-seed", "f232-old-ar", "f232-old-custody",
              "f232-old-balances", "f232-new-sale", "f232-old-reconcile"]


def require(condition, message):
    if not condition:
        raise ValueError(message)


def load(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def utc(value):
    return datetime.fromisoformat(value.replace("Z", "+00:00"))


def same_inventory(expected, actual, label):
    require(len(expected) == len(set(expected)), f"{label}: duplicate expected key")
    require(len(actual) == len(set(actual)), f"{label}: duplicate actual key")
    require(set(expected) == set(actual), f"{label}: incomplete/mismatched inventory")


def sql_json_array(row, name):
    # SQL Server nested JSON_QUERY(FOR JSON PATH) emits null for no rows.
    # Require the field to exist and reject malformed non-array values.
    value = row[name]
    require(value is None or isinstance(value, list), f"{name}: expected SQL JSON array or null")
    return [] if value is None else value


def durable(row):
    commands = sql_json_array(row, "commands")
    count = row["commandCount"]
    require(type(count) is int and count == len(commands) <= 1, "ambiguous command rows")
    if not commands:
        return "NO_COMMAND_OBSERVED"
    command = commands[0]
    if command["status"] == "APPLIED":
        return "DURABLE_APPLIED"
    if command["status"] == "REJECTED":
        require(not sql_json_array(command, "sources"), "rejected command has sources")
        return "DURABLE_REJECTED"
    return "NONTERMINAL_OBSERVED"


def inspect_scope(directory, scope, original, source, github_run, attempt):
    case = load(directory / f"f232-{scope}-case.json")
    run_id = directory.name
    tenant = "tenant-a" if scope.endswith("-A") else "tenant-b"

    def provenance(row, schema=None, github=False):
        require(row["source"] == source and row["runId"] == run_id, f"{scope}: source/run mismatch")
        if schema:
            require(row["schema"] == schema, f"{scope}: wrong schema")
        if github:
            require(row["checkoutSha"] == source and row["githubRun"] == github_run
                    and row["attempt"] == attempt, f"{scope}: checkout/run/attempt mismatch")
        require(row.get("direction", scope) == scope, f"{scope}: wrong direction")

    provenance(case, "F23209_CASE_V1", True)
    require(case["tenant"] == tenant and case["caseOutcome"] == original["status"],
            f"{scope}: original case result mismatch")
    require(case["caseOutcome"] in ("PASS", "FAIL"), f"{scope}: unrecognized original status")
    require(case["readOutcome"] == "OBSERVED" and case["databaseId"] > 0,
            f"{scope}: terminal SQL snapshot unavailable")
    require(case["database"].endswith("_" + scope[-1]) and run_id in case["database"],
            f"{scope}: wrong database")
    require(utc(case["startedUtc"]) <= utc(case["endedUtc"]), f"{scope}: inverted SQL observation")
    stage_files = sorted(directory.glob(f"f232-{scope}-stage-*.json"))
    stages = []
    for index, path in enumerate(stage_files, 1):
        stage = load(path)
        provenance(stage, "F23209_STAGE_V1", True)
        require(stage["index"] == index, f"{scope}: missing phase marker")
        stages.append(stage["stage"])
    required_stages = (IDENTITY_STAGES if "D2-08" in scope else
                       OLD_STAGES if "D2-18" in scope else RACE_STAGES)
    require(len(stages) == case["stageCount"] and stages and stages[-1] == case["stage"],
            f"{scope}: invalid last stage")
    require(stages == required_stages[:len(stages)], f"{scope}: invalid phase order")
    if case["caseOutcome"] == "PASS":
        require(stages == required_stages, f"{scope}: successful case has incomplete phases")

    def clients(suffix):
        rows = {}
        for path in directory.glob(f"d2-peer-{scope}-*-{suffix}.json"):
            row = load(path)
            provenance(row, "D2_PEER_CLIENT_V1")
            key = row["id"]
            require(re.fullmatch(r"[0-9a-f]{32}", key) and key not in rows,
                    f"{scope}: invalid/duplicate correlation")
            require(row["phase"] == suffix and row["tenant"] == tenant,
                    f"{scope}: client phase/tenant mismatch")
            require(row["timeoutMs"] == 3000, f"{scope}: original timeout changed")
            rows[key] = row
        return rows

    starts, ends = clients("start"), clients("end")
    identities = {}
    for path in directory.glob(f"f232-{scope}-*-identity.json"):
        row = load(path)
        provenance(row, "F23209_COMMAND_V1", True)
        value = row["identity"]
        require(value["id"] not in identities and value["tenant"] == tenant,
                f"{scope}: duplicate/wrong identity")
        identities[value["id"]] = value
    same_inventory(list(starts), list(ends), f"{scope}: terminal requests")
    same_inventory(list(starts), list(identities), f"{scope}: identities")
    require(len(starts) == case["requestCount"], f"{scope}: request count mismatch")
    for key, start in starts.items():
        end, identity = ends[key], identities[key]
        for field in ("id", "tenant", "route", "casePhase", "ordinal", "apiPid", "vitePid", "startedUtc"):
            require(start[field] == end[field], f"{scope}: client pair {key} {field}")
        require(identity["route"] == start["route"] and identity["casePhase"] == start["casePhase"],
                f"{scope}: identity mismatch")
        require(start["apiPid"] > 0 and start["vitePid"] > 0 and end["elapsedMs"] >= 0,
                f"{scope}: invalid pid/timing")
        require(utc(start["startedUtc"]) <= utc(end["endedUtc"]) <= utc(case["startedUtc"]),
                f"{scope}: terminal observation ordering")

    keyed = {key: row for key, row in identities.items()
             if row["producer"] is not None and row["commandId"] is not None}
    sql = {}
    for row in case["rows"]:
        key = row["correlationId"]
        require(key not in sql and key in keyed, f"{scope}: unmatched SQL row")
        for field in ("producer", "commandId", "tripId", "pendingBankRef"):
            a, b = row[field], keyed[key][field]
            require(a == b or (field == "tripId" and a and b and a.lower() == b.lower()),
                    f"{scope}: SQL identity mismatch {field}")
        durable(row)
        sql[key] = row
    same_inventory(list(keyed), list(sql), f"{scope}: SQL commands")
    targets = {k: v for k, v in identities.items() if v["route"] == "D2_POST"
               and (v["casePhase"] == "f232-identity-negative"
                    or v["casePhase"] in ("f232-race-arm-1", "f232-race-arm-2",
                                          "f232-old-ar", "f232-old-custody", "f232-new-sale"))}
    require(all(k in sql for k in targets), f"{scope}: D2 target identity absent")
    if "D2-08" in scope:
        require(all(v["label"] for v in targets.values()), f"{scope}: negative command label missing")
        if case["caseOutcome"] == "PASS":
            require(len(targets) == 11 and len({v["label"] for v in targets.values()}) == 11,
                    f"{scope}: successful negative command inventory incomplete")
            require(all(ends[k]["outcome"] == "RESPONSE_PARSED"
                        and durable(sql[k]) in ("DURABLE_REJECTED", "NO_COMMAND_OBSERVED")
                        for k in targets), f"{scope}: negative command outcome mismatch")
    elif "D2-12" in scope and case["caseOutcome"] == "PASS":
        require({v["casePhase"] for v in targets.values()} == {"f232-race-arm-1", "f232-race-arm-2"}
                and len(targets) == 2, f"{scope}: missing distinct race arms")
        require(len({v["pendingBankRef"] for v in targets.values()}) == 2
                and all(v["pendingBankRef"] for v in targets.values()), f"{scope}: missing distinct witnesses")
        rows = [sql[k] for k in targets]
        require(all(ends[k]["outcome"] == "RESPONSE_PARSED" for k in targets)
                and sorted(durable(row) for row in rows) in (
                    ["DURABLE_APPLIED", "DURABLE_REJECTED"],
                    ["DURABLE_APPLIED", "NO_COMMAND_OBSERVED"]),
                f"{scope}: invalid race outcomes")
        winner = next(row for row in rows if durable(row) == "DURABLE_APPLIED")
        effects = sql_json_array(winner["commands"][0], "sources")
        require(len(effects) == 1 and effects[0]["sales"] == 1
                and effects[0]["outstandingAr"] == 80 and effects[0]["grantUses"] == 1
                and effects[0]["grantConsumed"] == 80, f"{scope}: winner source mismatch")
        require(all(row["tripCreditRemaining"] == 20 and row["pendingWitnessCount"] == 1 for row in rows)
                and sorted(row["pendingWitnessUses"] for row in rows) == [0, 1],
                f"{scope}: credit/witness reconciliation mismatch")

    if "D2-18" in scope:
        target_phases = ("f232-old-ar", "f232-old-custody", "f232-new-sale")
        phase_inventory = [v["casePhase"] for v in targets.values()]
        require(len(phase_inventory) == len(set(phase_inventory)) and
                set(phase_inventory) <= set(target_phases), f"{scope}: invalid D2-18 commands")
        if case["caseOutcome"] == "PASS":
            require(set(phase_inventory) == set(target_phases), f"{scope}: incomplete D2-18 commands")
            expected = {"f232-old-ar": (70, 0, 1, 70),
                        "f232-old-custody": (0, 15, 0, 0),
                        "f232-new-sale": (40, 60, 1, 40)}
            sources, trips, keys = set(), set(), set()
            for key, identity in targets.items():
                row = sql[key]
                require(ends[key]["outcome"] == "RESPONSE_PARSED" and ends[key]["status"] == 200
                        and durable(row) == "DURABLE_APPLIED", f"{scope}: sale outcome mismatch")
                effects = sql_json_array(row["commands"][0], "sources")
                require(len(effects) == 1, f"{scope}: sale source cardinality")
                effect = effects[0]
                require(effect["sales"] == effect["stockIssues"] == 1
                        and (effect["outstandingAr"], effect["cashReceived"],
                             effect["grantUses"], effect["grantConsumed"]) == expected[identity["casePhase"]],
                        f"{scope}: source effects mismatch")
                require(row["tripCreditRemaining"] == 60 and
                        effect["sourceTripId"].lower() == row["tripId"].lower(),
                        f"{scope}: source trip or credit mismatch")
                if identity["casePhase"] == "f232-old-ar":
                    require(row["pendingBankRef"] and row["pendingWitnessCount"] == row["pendingWitnessUses"] == 1,
                            f"{scope}: old AR witness mismatch")
                else:
                    require(row["pendingBankRef"] is None, f"{scope}: unexpected bank witness")
                sources.add(effect["sourceId"])
                trips.add(row["tripId"].lower())
                keys.add((identity["producer"], identity["commandId"]))
            require(len(sources) == len(keys) == 3 and len(trips) == 1, f"{scope}: source/command identity")

    startup = load(directory / f"d2-peer-{scope}-startup.json")
    provenance(startup, "D2_PEER_STARTUP_V1")
    require(startup["tenantAStarted"] and startup["tenantBStarted"], f"{scope}: observer startup gap")
    for observed_tenant in ("tenant-a", "tenant-b"):
        prefix = directory / f"d2-peer-{scope}-{observed_tenant}"
        observer = load(Path(str(prefix) + "-observer.json"))
        cleanup = load(Path(str(prefix) + "-cleanup.json"))
        for row in (observer, cleanup):
            provenance(row)
            require(row["tenant"] == observed_tenant and row["scope"] == scope,
                    f"{scope}: observer identity mismatch")
        require(observer["status"] == "ready" and cleanup["cleanup"] != "unconfirmed"
                and cleanup["exitCode"] == 0, f"{scope}: observer not ready/cleaned")
        samples = [json.loads(line) for line in
                   Path(str(prefix) + "-sql.ndjson").read_text(encoding="utf-8-sig").splitlines()]
        require(samples and samples[0]["event"] == "start" and samples[-1]["event"] == "stop",
                f"{scope}: observer terminal inventory")
        provenance(samples[0])
        require(samples[0]["tenant"] == observed_tenant and samples[0]["scope"] == scope,
                f"{scope}: sample provenance")
        require(samples[-1]["reason"] == "parentEnded" and samples[-1]["finalSampleStatus"] == "usable",
                f"{scope}: observer terminal gap")
        require(not any(s["event"] in ("sampleUnavailable", "unavailable")
                        or s.get("truncated") for s in samples), f"{scope}: incomplete SQL samples")
        times = [utc(s["utc"]) for s in samples if s["event"] == "sample"]
        require(times and all(any(t <= utc(v["startedUtc"]) for t in times)
                              and any(t >= utc(ends[k]["endedUtc"]) for t in times)
                              for k, v in starts.items()), f"{scope}: missing temporal SQL bracket")

    return {"scope": scope, "original": case["caseOutcome"], "lastStage": case["stage"],
            "requests": len(starts), "sqlIdentities": len(sql), "targetCommands": len(targets),
            "nonResponse": [{"id": k, "route": v["route"], "phase": v["casePhase"],
                             "outcome": v["outcome"],
                             "sqlObserved": durable(sql[k]) if k in sql else "NO_KEY"}
                            for k, v in ends.items() if v["outcome"] != "RESPONSE_PARSED"],
            "note": "Temporal observer brackets do not identify a unique HTTP-to-SPID mapping."}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--root", type=Path, default=Path("TestResults"))
    parser.add_argument("--source", required=True)
    parser.add_argument("--run", required=True)
    parser.add_argument("--attempt", required=True)
    args = parser.parse_args()
    summary = {"schema": "F23209_DIAGNOSTIC_REVIEW_V1", "source": args.source,
               "githubRun": args.run, "attempt": args.attempt, "scopes": [], "gaps": [],
               "diagnosticOnly": True, "rootCause": "NOT_CERTIFIED"}
    try:
        reports = list((args.root / "app02d2").glob("*/sql-review.json"))
        require(len(reports) == 1, "expected exactly one original D.2 report")
        report = load(reports[0])
        require(report["source"] == args.source and report["runId"] == reports[0].parent.name,
                "original report provenance mismatch")
        cases = {c["caseId"] + "-" + c["scope"]: c for c in report["cases"]}
        require(len(report["cases"]) == len(cases) == 36, "original 36-case inventory incomplete")
        summary["originalCasePass"] = sum(c["status"] == "PASS" for c in cases.values())
        for scope in SCOPES:
            try:
                summary["scopes"].append(inspect_scope(reports[0].parent, scope, cases[scope],
                                                       args.source, args.run, args.attempt))
            except Exception as exc:
                summary["gaps"].append(f"{scope}: {type(exc).__name__}: {exc}")
    except Exception as exc:
        summary["gaps"].append(f"{type(exc).__name__}: {exc}")
    summary["diagnostics"] = "COMPLETE" if not summary["gaps"] and len(summary["scopes"]) == 4 else "INCOMPLETE"
    args.root.mkdir(parents=True, exist_ok=True)
    (args.root / "f23209-diagnostic-review.json").write_text(json.dumps(summary, indent=2) + "\n",
                                                               encoding="utf-8")
    print(json.dumps(summary, indent=2))
    return 0 if summary["diagnostics"] == "COMPLETE" else 1


if __name__ == "__main__":
    raise SystemExit(main())
