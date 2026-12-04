import importlib.util
import contextlib
import io
import json
import sys
import tempfile
from datetime import datetime, timedelta, timezone
from pathlib import Path
import unittest
from unittest.mock import patch
from uuid import UUID

TOOLS = Path(__file__).resolve().parents[2] / "tools"
sys.path.insert(0, str(TOOLS))
try:
    SPEC = importlib.util.spec_from_file_location("verify_f23209c_confirm", TOOLS / "verify_f23209c_confirm.py")
    V = importlib.util.module_from_spec(SPEC)
    SPEC.loader.exec_module(V)
finally:
    sys.path.remove(str(TOOLS))


class F23209CTests(unittest.TestCase):
    def identity(self):
        actor = "d1-a-sales"
        command = "a" * 32
        producer = "C2-" + V.sha(actor)
        return {"tenant": "tenant-a", "actor": actor, "producer": producer, "commandId": command,
                "sourceNumber": "C2-" + V.sha(producer + "/" + command),
                "orderId": "11111111-1111-1111-1111-111111111111", "tripId": "22222222-2222-2222-2222-222222222222"}

    def empty(self):
        return {**self.identity(), "commands": None, "commandCount": 0, "draftCount": 1, "draftLines": 1,
                "orderCount": 0, "confirmationCount": 0, "confirmSourceId": None, "confirmedLines": 0, "linkedLines": 0}

    def test_original_key_derivation(self):
        V.key_identity(self.identity())
        with self.assertRaises(ValueError):
            V.key_identity({**self.identity(), "sourceNumber": "forged"})

    def test_no_row_remains_observation(self):
        self.assertEqual(V.sql_outcome(self.empty(), self.identity()), ("NO_COMMAND_OBSERVED", None))

    def test_no_row_with_partial_order_fails(self):
        with self.assertRaises(ValueError):
            V.sql_outcome({**self.empty(), "orderCount": 1}, self.identity())

    def test_wrong_original_trip_fails(self):
        with self.assertRaises(ValueError):
            V.sql_outcome({**self.empty(), "tripId": "wrong"}, self.identity())

    def test_applied_source_and_line_lineage(self):
        identity = self.identity()
        source = "33333333-3333-3333-3333-333333333333"
        row = {**self.empty(), "commandCount": 1, "commands": [
            {"actor": identity["actor"], "commandRowId": "44444444-4444-4444-4444-444444444444",
             "status": "APPLIED", "outcomeCode": "C2_ORDER_CONFIRMED",
             "sources": [{"sourceId": source, "sourceKind": "A_CONFIRM", "sourceNumber": identity["sourceNumber"],
                          "tripId": identity["tripId"]}]}],
            "orderCount": 1, "confirmationCount": 1, "confirmSourceId": source, "confirmedLines": 1, "linkedLines": 1}
        self.assertEqual(V.sql_outcome(row, identity), ("DURABLE_APPLIED", source))
        with self.assertRaises(ValueError):
            V.sql_outcome({**row, "linkedLines": 0}, identity)

    def test_invalid_plan_handles_rejected(self):
        for handle in ("00", "0", "xyz", "1" * 130, None):
            self.assertIsNone(V.plan_key({"planHandle": handle, "statementStartOffset": 0, "statementEndOffset": -1}))

    def test_exact_statement_offsets_are_part_of_key(self):
        base = {"planHandle": "ABCDEF", "statementStartOffset": 0, "statementEndOffset": 20}
        self.assertEqual(V.plan_key(base), ("ABCDEF", 0, 20))
        self.assertNotEqual(V.plan_key(base), V.plan_key({**base, "statementStartOffset": 2}))
        self.assertIsNone(V.plan_key({**base, "statementEndOffset": -2}))

    def test_samples_must_match_spid_and_window(self):
        begin = "2026-12-04T04:00:00Z"
        end = "2026-12-04T04:00:01Z"
        tx = {"spid": 66, "stages": [{"phase": "connection_open", "utc": begin}]}
        sample = {"startedUtc": begin, "utc": end, "rows": [{"spid": 66}, {"spid": 67}]}
        late = {"startedUtc": "2026-12-04T04:00:02Z", "utc": "2026-12-04T04:00:03Z", "rows": [{"spid": 66}]}
        result = V.sample_matches([sample, late], {}, tx, {"utc": begin}, {"utc": end}, 7)
        self.assertEqual(len(result), 1)
        self.assertEqual(result[0]["cacheMatch"], "NO_CACHE_METADATA")

    def test_cached_plan_hash_mismatch_not_attributed(self):
        begin = "2026-12-04T04:00:00Z"
        end = "2026-12-04T04:00:01Z"
        row = {"spid": 66, "planHandle": "ABCD", "statementStartOffset": 0, "statementEndOffset": -1,
               "queryHash": "1" * 16, "queryPlanHash": "2" * 16}
        plan = {"cacheStatus": "MATCHED", "databaseId": 7, "queryHash": "1" * 16, "queryPlanHash": "3" * 16}
        tx = {"spid": 66, "stages": [{"phase": "connection_open", "utc": begin}]}
        sample = {"startedUtc": begin, "utc": end, "rows": [row]}
        result = V.sample_matches([sample], {V.plan_key(row): plan}, tx, {"utc": begin}, {"utc": end}, 7)
        self.assertEqual(result[0]["cacheMatch"], "CACHE_HASH_MISMATCH")

    def test_success_stages_require_both_order_batch_boundaries(self):
        self.assertLess(V.SUCCESS.index("order_batch_enter"), V.SUCCESS.index("order_batch_returned"))
        self.assertLess(V.SUCCESS.index("order_batch_returned"), V.SUCCESS.index("commit_enter"))


class SetupEvidence:
    """Synthetic two-tenant setup; no downloaded run data or external SQL needed."""
    source, run, nonce = "b" * 40, "123456", "a" * 32

    def __init__(self, root):
        self.root = root
        self.directory = root / "app02d2" / self.nonce
        self.directory.mkdir(parents=True)
        base = datetime(2026, 1, 1, tzinfo=timezone.utc)
        self.utc = lambda ms: (base + timedelta(milliseconds=ms)).isoformat()
        self.events = {}
        snapshots = {t: [] for t in V.TENANTS}
        relay = []
        for tenant in V.TENANTS:
            self.events[tenant] = [
                {"event": "start", "source": self.source, "runId": self.nonce,
                 "tenant": tenant, "scope": "setup", "utc": self.utc(0),
                 "observationMode": "confirmStatementPlan"},
                {"event": "available", "utc": self.utc(1), "observationMode": "confirmStatementPlan"}]
            self.write(f"d2-peer-setup-{tenant}-observer.json", {
                "source": self.source, "runId": self.nonce, "tenant": tenant, "scope": "setup", "status": "ready"})
            self.write(f"d2-peer-setup-{tenant}-cleanup.json", {
                "source": self.source, "runId": self.nonce, "tenant": tenant, "scope": "setup",
                "cleanup": "exited", "exitCode": 0})
        for index, (tenant, scene) in enumerate(V.SCENES, 1):
            correlation, command = f"{index:032x}", f"{100 + index:032x}"
            actor = "d1-" + tenant[-1] + "-sales"
            producer = "C2-" + V.sha(actor)
            identity = {"id": correlation, "tenant": tenant, "scene": scene, "sceneIndex": index,
                        "actor": actor, "producer": producer, "commandId": command,
                        "sourceNumber": "C2-" + V.sha(producer + "/" + command),
                        "orderId": str(UUID(int=200 + index)), "tripId": str(UUID(int=300 + index))}
            source_id, connection = str(UUID(int=400 + index)), str(UUID(int=500 + index))
            start_ms = index * 1000
            spid, dbid = (65, 5) if tenant == "tenant-a" else (64, 6)
            self.write(f"f23209c-scene-{index:03}.json", self.prov(
                "F23209C_SCENE_V1", index=index, tenant=tenant, scene=scene))
            self.write(f"f23209c-{correlation}-identity.json", self.prov("F23209C_IDENTITY_V1", identity=identity))
            client = {"source": self.source, "runId": self.nonce, "direction": "setup", "id": correlation,
                      "tenant": tenant, "route": "C2_CONFIRM", "timeoutMs": 3000, "apiPid": 200, "vitePid": 300,
                      "startedUtc": self.utc(start_ms)}
            self.write(f"d2-peer-setup-{correlation}-start.json", {**client, "phase": "start"})
            self.write(f"d2-peer-setup-{correlation}-end.json", {
                **client, "phase": "end", "endedUtc": self.utc(start_ms + 70), "elapsedMs": 70,
                "status": 200, "outcome": "RESPONSE_PARSED", "callerCancelled": False})
            self.write(f"f23209c-{correlation}-response.json", self.prov(
                "F23209C_RESPONSE_V1", id=correlation, status=200, responseSource=source_id,
                exceptionType=None, utc=self.utc(start_ms + 71)))
            api = {"schema": "D2_PEER_API_V1", "id": correlation, "route": "C2_CONFIRM", "apiPid": 200}
            relay.extend([
                {**api, "phase": "start", "utc": self.utc(start_ms + 5)},
                {**api, "phase": "end", "utc": self.utc(start_ms + 65), "elapsedMs": 60,
                 "status": 200, "faulted": False, "requestAborted": False, "responseStarted": True,
                 "confirmTransaction": {"spid": spid, "clientConnectionId": connection, "truncated": False,
                    "stages": [{"phase": phase, "utc": self.utc(start_ms + 10 + n), "elapsedMs": 5 + n}
                               for n, phase in enumerate(V.SUCCESS)]}}])
            for phase in ("ingress", "upstream-request", "upstream-headers", "upstream-end", "client-finish"):
                relay.append({"schema": "DEV_HTTP_PROXY_V1", "id": correlation, "route": "C2_CONFIRM",
                              "phase": phase, "vitePid": 300, "status": 200})
            snapshots[tenant].append({
                **{k: identity[k] for k in ("producer", "commandId", "sourceNumber", "orderId", "tripId")},
                "correlationId": correlation, "commandCount": 1, "draftCount": 1, "draftLines": 1,
                "orderCount": 1, "confirmationCount": 1, "confirmSourceId": source_id,
                "confirmedLines": 1, "linkedLines": 1,
                "commands": [{"commandRowId": str(UUID(int=600 + index)), "actor": actor,
                              "status": "APPLIED", "outcomeCode": "C2_ORDER_CONFIRMED", "sources": [
                    {"sourceId": source_id, "sourceKind": "A_CONFIRM", "sourceNumber": identity["sourceNumber"],
                     "tripId": identity["tripId"]}]}]})
            self.events[tenant].append({
                "event": "sample", "startedUtc": self.utc(start_ms + 20), "utc": self.utc(start_ms + 21),
                "truncated": False, "finalSample": False, "rows": [{
                    "spid": spid, "requestId": 0, "cpuMs": 10, "elapsedMs": 15, "logicalReads": 20,
                    "planHandle": "ABCD", "statementStartOffset": 0, "statementEndOffset": -1,
                    "statementHash": "3" * 64, "queryHash": "1" * 16, "queryPlanHash": "2" * 16,
                    "requestStatus": "running", "requestCommand": "INSERT", "connectionId": connection,
                    "transactionId": 700 + index}]})
        for tenant in V.TENANTS:
            dbid = 5 if tenant == "tenant-a" else 6
            self.write(f"f23209c-{tenant}-snapshot.json", self.prov(
                "F23209C_SNAPSHOT_V1", tenant=tenant, database=f"Fmcg_App00_{self.nonce}_{tenant[-1].upper()}",
                databaseId=dbid, requestCount=7, readOutcome="OBSERVED", rows=snapshots[tenant],
                startedUtc=self.utc(16000), endedUtc=self.utc(16001)))
            key = {"planHandle": "ABCD", "statementStartOffset": 0, "statementEndOffset": -1}
            self.events[tenant].extend([
                {"event": "sample", "startedUtc": self.utc(17000), "utc": self.utc(17001),
                 "truncated": False, "finalSample": True, "rows": []},
                {"event": "confirmPlanMetadata", "startedUtc": self.utc(17002), "utc": self.utc(17003),
                 "status": "observed", "candidateCount": 1, "candidateOverflow": False, "selected": [key],
                 "rows": [{**key, "cacheStatus": "MATCHED", "databaseId": dbid,
                           "queryHash": "1" * 16, "queryPlanHash": "2" * 16,
                           "compileCpuMs": 1, "compileTimeMs": 2, "compileMemoryKb": 3,
                           "executionCount": 7, "lastWorkerUs": 10, "lastElapsedUs": 11, "lastLogicalReads": 20}]},
                {"event": "stop", "reason": "parentEnded", "finalSampleStatus": "usable", "utc": self.utc(17004)}])
        self.write("f23209c-setup.json", self.prov("F23209C_SETUP_V1", initializeOutcome="RETURNED",
                   browser="NOT_EXECUTED", matrix="NOT_EXECUTED", sceneCount=14, confirmCount=14))
        self.write("d2-setup-inventory.json", {"source": self.source, "runId": self.nonce, "loadCount": 28})
        self.write("f23209b-relay.json", self.prov("F23209B_RELAY_V1", dropped=0, records=relay))

    def prov(self, schema, **values):
        return {"schema": schema, "source": self.source, "checkoutSha": self.source, "runId": self.nonce,
                "githubRun": self.run, "attempt": "1", **values}

    def write(self, name, value):
        (self.directory / name).write_text(json.dumps(value), encoding="utf-8")

    def review(self):
        for tenant, events in self.events.items():
            (self.directory / f"d2-peer-setup-{tenant}-sql.ndjson").write_text(
                "\n".join(json.dumps(e) for e in events) + "\n", encoding="utf-8")
        args = ["verify_f23209c_confirm.py", "--root", str(self.root), "--source", self.source,
                "--run", self.run, "--attempt", "1"]
        with patch.object(sys, "argv", args), contextlib.redirect_stdout(io.StringIO()):
            code = V.main()
        return code, json.loads((self.root / "f23209c-review.json").read_text(encoding="utf-8"))


class F23209CReviewTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.evidence = SetupEvidence(Path(self.tmp.name))

    def assert_outcomes(self, review, count=14):
        self.assertEqual(len(review["commands"]), count, review["gaps"])
        for command in review["commands"]:
            self.assertEqual(command["transactionDisposition"], "COMMIT_RETURNED_AND_DURABLE")
            self.assertEqual(command["sqlObserved"], "DURABLE_APPLIED")

    def test_complete_extended_setup(self):
        code, result = self.evidence.review()
        self.assertEqual(code, 0, result["gaps"])
        self.assertEqual(result["diagnostics"], "COMPLETE")
        self.assert_outcomes(result)
        self.assertEqual(sum(len(c["matchedSamples"]) for c in result["commands"]), 14)

    def test_original_missing_modes_and_metadata_preserves_both_tenants_and_all_outcomes(self):
        # Shape of the original setup-only failure: old basic rows, no mode
        # receipts, no metadata event. All independent commits remain readable.
        for tenant, events in self.evidence.events.items():
            events[:] = [e for e in events if e["event"] != "confirmPlanMetadata"]
            for event in events:
                event.pop("observationMode", None)
                for row in event.get("rows", []):
                    for key in ("planHandle", "statementStartOffset", "statementEndOffset", "statementHash",
                                "queryHash", "queryPlanHash", "requestStatus", "requestCommand", "connectionId", "transactionId"):
                        row[key] = None
        code, result = self.evidence.review()
        self.assertEqual(code, 1)
        self.assertEqual(result["diagnostics"], "INCOMPLETE")
        self.assert_outcomes(result)
        self.assertEqual({o["tenant"] for o in result["observers"]}, set(V.TENANTS))
        for observer in result["observers"]:
            self.assertEqual(observer["sampleStatus"], "UNAVAILABLE")
            self.assertTrue(any("observation mode" in gap for gap in observer["gaps"]))
            self.assertTrue(any("plan metadata" in gap for gap in observer["gaps"]))
        self.assertTrue(all(c["sampleStatus"] == "UNAVAILABLE" and not c["matchedSamples"] for c in result["commands"]))

    def test_basic_or_inconsistent_modes_are_not_statement_evidence(self):
        for modes in (("basic", "basic"), ("confirmStatementPlan", "basic"), (None, "confirmStatementPlan")):
            with self.subTest(modes=modes):
                for event, mode in zip(self.evidence.events["tenant-a"][:2], modes):
                    if mode is None:
                        event.pop("observationMode", None)
                    else:
                        event["observationMode"] = mode
                code, result = self.evidence.review()
                self.assertEqual(code, 1)
                self.assert_outcomes(result)
                self.assertTrue(all(not c["matchedSamples"] for c in result["commands"] if c["identity"]["tenant"] == "tenant-a"))
                self.assertEqual(sum(len(c["matchedSamples"]) for c in result["commands"]), 7)

    def test_missing_or_duplicate_metadata_keeps_valid_statement_samples(self):
        original = self.evidence.events["tenant-a"][-2]
        for count in (0, 2):
            with self.subTest(count=count):
                events = self.evidence.events["tenant-a"]
                events[:] = [e for e in events if e["event"] != "confirmPlanMetadata"]
                events[-1:-1] = [original] * count
                code, result = self.evidence.review()
                self.assertEqual(code, 1)
                self.assert_outcomes(result)
                a = [c for c in result["commands"] if c["identity"]["tenant"] == "tenant-a"]
                self.assertTrue(all(c["sampleStatus"] == "AVAILABLE" for c in a))
                self.assertTrue(all(s["cacheMatch"] == "NO_CACHE_METADATA" for c in a for s in c["matchedSamples"]))
                self.assertEqual(sum(len(c["matchedSamples"]) for c in a), 7)

    def test_no_handles_is_observed_limit_not_failed_collection(self):
        for events in self.evidence.events.values():
            for event in events:
                if event["event"] == "sample":
                    for row in event["rows"]:
                        row["planHandle"] = None
                elif event["event"] == "confirmPlanMetadata":
                    event.update(status="noPlanHandleObserved", candidateCount=0, selected=[], rows=[])
        code, result = self.evidence.review()
        self.assertEqual(code, 0, result["gaps"])
        self.assert_outcomes(result)
        self.assertTrue(all(o["cacheStatus"] == "noPlanHandleObserved" for o in result["observers"]))

    def test_cache_misses_and_hash_mismatch_are_not_cache_matches(self):
        plan = self.evidence.events["tenant-a"][-2]["rows"][0]
        for status in ("CACHE_MISS_OR_OTHER_DB", "STATEMENT_CACHE_MISS", "MATCHED"):
            with self.subTest(status=status):
                plan.update(cacheStatus=status, queryPlanHash="4" * 16)
                code, result = self.evidence.review()
                self.assertEqual(code, 0, result["gaps"])
                self.assert_outcomes(result)
                expected = "CACHE_HASH_MISMATCH" if status == "MATCHED" else status
                self.assertTrue(all(s["cacheMatch"] == expected for c in result["commands"]
                                    if c["identity"]["tenant"] == "tenant-a" for s in c["matchedSamples"]))

    def test_unavailable_cache_keeps_transactions_and_samples(self):
        plan = self.evidence.events["tenant-a"][-2]
        plan.update(status="unavailable", failureType="SqlException", sqlNumber=-2)
        plan.pop("rows")
        code, result = self.evidence.review()
        self.assertEqual(code, 1)
        self.assert_outcomes(result)
        self.assertEqual(sum(len(c["matchedSamples"]) for c in result["commands"]), 14)
        self.assertIn("tenant-a: planMetadataUnavailable", result["gaps"])

    def test_bad_observer_provenance_does_not_poison_command_provenance(self):
        self.evidence.events["tenant-a"][0]["source"] = "c" * 40
        code, result = self.evidence.review()
        self.assertEqual(code, 1)
        self.assert_outcomes(result)
        self.assertEqual(len(result["observers"]), 2)
        self.assertTrue(any("observer sample provenance" in g for g in result["gaps"]))
        self.assertEqual(sum(len(c["matchedSamples"]) for c in result["commands"]), 7)

    def test_malformed_extended_samples_are_not_attributed(self):
        row = self.evidence.events["tenant-a"][2]["rows"][0]
        for field, value in (("requestStatus", None), ("statementHash", "invalid"), ("cpuMs", -1),
                             ("planHandle", {"untrusted": "shape"}), ("transactionId", -1)):
            with self.subTest(field=field):
                original = row[field]
                row[field] = value
                code, result = self.evidence.review()
                row[field] = original
                self.assertEqual(code, 1)
                self.assert_outcomes(result)
                self.assertEqual(sum(len(c["matchedSamples"]) for c in result["commands"]), 7)

    def test_unknown_statement_offsets_keep_request_samples_without_cache_attribution(self):
        row = self.evidence.events["tenant-a"][2]["rows"][0]
        for start, end in ((-1, -1), (None, None)):
            with self.subTest(offsets=(start, end)):
                row.update(statementStartOffset=start, statementEndOffset=end, cpuMs=999)
                original = dict(row)
                code, result = self.evidence.review()
                self.assertEqual(code, 0, result["gaps"])
                self.assert_outcomes(result)
                self.assertEqual(sum(len(c["matchedSamples"]) for c in result["commands"]), 14)
                observer = next(o for o in result["observers"] if o["tenant"] == "tenant-a")
                self.assertEqual(observer["statementOffsetsUnavailableRows"], 1)
                match = result["commands"][0]["matchedSamples"][0]
                self.assertEqual(match["statementAttribution"], "UNAVAILABLE_OFFSETS")
                self.assertEqual(match["cacheMatch"], "NO_CACHE_METADATA")
                self.assertIsNone(match["cacheMetadata"])
                self.assertEqual(match["sample"], original)
                self.assertEqual(row, original)

    def test_only_unknown_offsets_report_explicit_no_plan_handle(self):
        for event in self.evidence.events["tenant-a"]:
            if event["event"] == "sample":
                for row in event["rows"]:
                    row.update(statementStartOffset=-1, statementEndOffset=-1)
            elif event["event"] == "confirmPlanMetadata":
                event.update(status="noPlanHandleObserved", candidateCount=0, selected=[], rows=[])
        code, result = self.evidence.review()
        self.assertEqual(code, 0, result["gaps"])
        self.assert_outcomes(result)
        observer = next(o for o in result["observers"] if o["tenant"] == "tenant-a")
        self.assertEqual(observer["statementOffsetsUnavailableRows"], 7)
        self.assertEqual(observer["candidateCount"], 0)
        self.assertEqual(observer["cacheStatus"], "noPlanHandleObserved")
        for command in result["commands"]:
            if command["identity"]["tenant"] == "tenant-a":
                self.assertEqual(len(command["matchedSamples"]), 1)
                match = command["matchedSamples"][0]
                self.assertEqual(match["statementAttribution"], "UNAVAILABLE_OFFSETS")
                self.assertIsNone(match["cacheMetadata"])

    def test_invalid_statement_offsets_remain_failing_gaps(self):
        row = self.evidence.events["tenant-a"][2]["rows"][0]
        for start, end in ((-2, -1), (False, -1), ("0", -1), (0, -2), (4, 2)):
            with self.subTest(offsets=(start, end)):
                row.update(statementStartOffset=start, statementEndOffset=end)
                code, result = self.evidence.review()
                self.assertEqual(code, 1)
                self.assert_outcomes(result)
                self.assertTrue(any("invalid sample statement" in g for g in result["gaps"]))
                self.assertEqual(sum(len(c["matchedSamples"]) for c in result["commands"]), 7)

    def test_unknown_offsets_cannot_be_selected_as_cache_key(self):
        plan = self.evidence.events["tenant-a"][-2]
        plan["selected"][0]["statementStartOffset"] = -1
        code, result = self.evidence.review()
        self.assertEqual(code, 1)
        self.assert_outcomes(result)
        self.assertTrue(any("invalid selected plan keys" in g for g in result["gaps"]))
        self.assertEqual(sum(len(c["matchedSamples"]) for c in result["commands"]), 14)
        self.assertTrue(all(s["cacheMetadata"] is None for c in result["commands"]
                            if c["identity"]["tenant"] == "tenant-a" for s in c["matchedSamples"]))

    def test_invalid_cache_hash_or_database_keeps_independent_outcome(self):
        row = self.evidence.events["tenant-a"][-2]["rows"][0]
        for field, value in (("queryHash", "invalid"), ("databaseId", 999)):
            with self.subTest(field=field):
                original = row[field]
                row[field] = value
                code, result = self.evidence.review()
                row[field] = original
                self.assertEqual(code, 1)
                self.assert_outcomes(result)
                self.assertTrue(all(s["cacheMatch"] != "CACHE_KEY_MATCHED" for c in result["commands"]
                                    if c["identity"]["tenant"] == "tenant-a" for s in c["matchedSamples"]))

    def test_corrupt_identity_provenance_is_not_certified(self):
        path = self.evidence.directory / "f23209c-00000000000000000000000000000001-identity.json"
        data = json.loads(path.read_text(encoding="utf-8"))
        data["source"] = "c" * 40
        self.evidence.write(path.name, data)
        code, result = self.evidence.review()
        self.assertEqual(code, 1)
        self.assertEqual(result["commands"], [])
        self.assertTrue(any("source/run/attempt mismatch" in gap for gap in result["gaps"]))


if __name__ == "__main__":
    unittest.main()
