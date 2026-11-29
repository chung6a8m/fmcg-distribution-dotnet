from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
import tempfile
import unittest
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_dev_http_evidence import D2_ROLLBACK_PHASES, D2_SEED_ROUTES, digest, verify, verify_d2_rollback


class DevHttpEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        self.root = Path(self.tmp.name)
        self.run_id = "c" * 32
        self.expected = {"sourceHead": "a" * 40, "checkout": "b" * 40, "run": "10", "attempt": "1",
                         "scenario": "F06", "arm": "baseline", "iteration": 1}
        self.report = b'<testsuites tests="1" failures="0" errors="0" skipped="0"><testsuite><testcase classname="cost-adjustments.spec.ts"/></testsuite></testsuites>'
        self.folder = Path("TestResults/dev-f06") / self.run_id
        self.report_path = Path("web/test-results-app02c5") / self.run_id / "junit.xml"
        self.write_comparison()
        self.write(self.report_path, self.report)
        self.sql = {"runId": self.run_id, "source": self.expected["checkout"], "matches": True,
                    "browserReportSha256": digest(self.report)}
        self.write(self.folder / "sql-result.json", self.sql)

    def write(self, path, data):
        p = self.root / path
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(data if isinstance(data, bytes) else json.dumps(data).encode())

    def write_comparison(self):
        self.write(Path("TestResults/dev-http-comparison.json"),
                   {"schema": "DEV_HTTP_COMPARISON_V1", **self.expected, "scenarioOutcome": "success",
                    "witnessEnabled": self.expected["arm"] == "instrumented"})

    def test_run_bound_f06_report(self):
        result = verify(self.root, self.expected)
        self.assertEqual(result["browserReportSha256"], digest(self.report))
        self.assertEqual(result["readyObservers"], 0)

    def test_missing_junit(self):
        (self.root / self.report_path).unlink()
        with self.assertRaises(OSError):
            verify(self.root, self.expected)

    def test_digest_mismatch(self):
        self.sql["browserReportSha256"] = "0" * 64
        self.write(self.folder / "sql-result.json", self.sql)
        with self.assertRaisesRegex(ValueError, "junitDigest"):
            verify(self.root, self.expected)

    def test_wrong_test_or_skipped_report(self):
        for data in (self.report.replace(b"cost-adjustments", b"visits"),
                     self.report.replace(b'skipped="0"', b'skipped="1"')):
            with self.subTest(data=data):
                self.write(self.report_path, data)
                with self.assertRaises(ValueError):
                    verify(self.root, self.expected)

    def test_wrong_fixture_or_checkout(self):
        self.sql["source"] = "f" * 40
        self.write(self.folder / "sql-result.json", self.sql)
        with self.assertRaisesRegex(ValueError, "sqlIdentity"):
            verify(self.root, self.expected)

    def test_instrumented_observers_are_required(self):
        self.expected["arm"] = "instrumented"
        self.write_comparison()
        with self.assertRaisesRegex(ValueError, "observerInventory"):
            verify(self.root, self.expected)

    def test_ready_and_timeout_observers(self):
        self.expected["arm"] = "instrumented"
        self.write_comparison()
        common = {"source": self.expected["checkout"], "runId": self.run_id, "profile": "dev-f06"}
        self.write(self.folder / "d2-peer-initial-startup.json",
                   {"schema": "D2_PEER_STARTUP_V1", **common, "direction": "initial",
                    "tenantAStarted": True, "tenantBStarted": True})
        for tenant in ("tenant-a", "tenant-b"):
            prefix = self.folder / ("d2-peer-initial-" + tenant)
            identity = {**common, "scope": "initial", "tenant": tenant}
            self.write(str(prefix) + "-observer.json",
                       {"schema": "DEV_SQL_OBSERVER_V1", **identity, "pid": 123, "status": "ready",
                        "readinessSource": "flushedSample", "startupProof": {"status": "ready", "firstSampleUtc": "sample"},
                        "startupBudgetMs": 4000, "startupElapsedMs": 1500, "startupFailure": "none",
                        "handshakeTransport": "syncPrivatePipe", "startupPollMode": "dedicatedThread",
                        "handshakeElapsedMs": 1,
                        "jobAttachedUtc": "2026-11-29T00:00:00+00:00",
                        "handshakeStartedUtc": "2026-11-29T00:00:00.001+00:00",
                        "handshakeSentUtc": "2026-11-29T00:00:00.002+00:00",
                        "startupPollStartedUtc": "2026-11-29T00:00:00.003+00:00",
                        "startupPollCompletedUtc": "2026-11-29T00:00:01+00:00",
                        "startupDecisionUtc": "2026-11-29T00:00:01.500+00:00"})
            self.write(str(prefix) + "-cleanup.json",
                       {"schema": "DEV_SQL_OBSERVER_CLEANUP_V1", **identity, "cleanup": "exited", "exitCode": 0})
            rows = [{"event": "start", **identity, "pid": 123, "utc": "2026-11-29T00:00:00.004+00:00"},
                    {"event": "available", "utc": "2026-11-29T00:00:00.900+00:00",
                     "connection": {"mode": "syncChild", "attempts": 1, "timeoutMs": 2000, "outcome": "opened",
                         "elapsedMs": 500, "sqlNumber": None, "sqlState": None, "sqlSeverity": None,
                         "startedUtc": "2026-11-29T00:00:00.010+00:00",
                         "endedUtc": "2026-11-29T00:00:00.510+00:00"}},
                    {"event": "sample", "truncated": False, "utc": "sample"},
                    {"event": "sample", "finalSample": True},
                    {"event": "stop", "reason": "parentEnded", "finalSampleStatus": "usable"}]
            self.write(str(prefix) + "-sql.ndjson", "\n".join(json.dumps(row) for row in rows).encode())
        self.assertEqual(verify(self.root, self.expected)["readyObservers"], 2)
        p = self.folder / "d2-peer-initial-tenant-a-observer.json"
        row = json.loads((self.root / p).read_text())
        for change in ({"handshakeTransport": "asyncPipe"}, {"startupPollMode": "threadPool"},
                       {"handshakeElapsedMs": 4000},
                       {"startupPollCompletedUtc": "2026-11-29T00:00:02+00:00"}):
            with self.subTest(change=change):
                self.write(p, {**row, **change})
                with self.assertRaisesRegex(ValueError, "observerHandshake"):
                    verify(self.root, self.expected)
        self.write(p, row)
        sql_path = self.folder / "d2-peer-initial-tenant-a-sql.ndjson"
        rows = [json.loads(line) for line in (self.root / sql_path).read_text().splitlines()]
        original = rows[1]["connection"].copy()
        for change in ({"attempts": 2}, {"timeoutMs": 3000}, {"elapsedMs": 2000},
                       {"outcome": "sqlError", "sqlNumber": -2},
                       {"endedUtc": "2026-11-29T00:00:02+00:00"}):
            with self.subTest(connection=change):
                rows[1]["connection"] = {**original, **change}
                self.write(sql_path, "\n".join(json.dumps(item) for item in rows).encode())
                with self.assertRaisesRegex(ValueError, "observerConnection"):
                    verify(self.root, self.expected)
        rows[1]["connection"] = original
        self.write(sql_path, "\n".join(json.dumps(item) for item in rows).encode())
        row["status"] = "startupTimeout"
        self.write(p, row)
        with self.assertRaisesRegex(ValueError, "observerAdmission"):
            verify(self.root, self.expected)


    def rollback_fixture(self, scope):
        tenant = "tenant-" + scope[-1].lower()
        common = {"source": self.expected["checkout"], "runId": self.run_id, "direction": scope}
        base = datetime(2026, 11, 29, tzinfo=timezone.utc)
        next_id = 0
        for i, phase in enumerate(D2_ROLLBACK_PHASES):
            prefix = self.folder / f"d2-peer-{scope}-{phase}"
            start = base + timedelta(seconds=i * 10)
            end = start + timedelta(seconds=9)
            for milestone, stamp in (("phase-start", start), ("phase-end", end)):
                self.write(str(prefix) + "-" + milestone + ".json",
                           {"schema": "D2_PEER_PHASE_V1", **common, "casePhase": phase,
                            "milestone": milestone, "utc": stamp.isoformat()})
            suffix = phase.removeprefix("rollback-stock-").removeprefix("rollback-allocation-")
            routes = D2_SEED_ROUTES if suffix == "seed" else ("D2_POST",) if suffix in ("fault-post", "replay") else ()
            for ordinal, route in enumerate(routes, 1):
                next_id += 1
                request_id = f"{next_id:032x}"
                p = self.folder / f"d2-peer-{scope}-{request_id}"
                row = {"schema": "D2_PEER_CLIENT_V1", **common, "id": request_id, "tenant": tenant,
                       "route": route, "casePhase": phase, "ordinal": ordinal, "apiPid": 1, "vitePid": 2,
                       "parentId": None, "timeoutMs": 3000, "startedUtc": start.isoformat()}
                self.write(str(p) + "-start.json", {**row, "phase": "start"})
                self.write(str(p) + "-end.json", {**row, "phase": "end", "endedUtc": end.isoformat(),
                           "elapsedMs": 100, "callerCancelled": False, "outcome": "RESPONSE_PARSED",
                           "status": 500 if suffix == "fault-post" else 200})

    def check_rollback(self, scope):
        return verify_d2_rollback(self.root, self.folder, self.expected["checkout"], self.run_id, scope)

    def test_d2_13_both_tenants_exact_phase_and_request_inventory(self):
        for scope in ("D2-13-A", "D2-13-B"):
            self.rollback_fixture(scope)
            self.assertEqual(self.check_rollback(scope), {"phaseWindows": 14, "requestPairs": 22})

    def test_d2_13_missing_phase_or_request_rejected(self):
        scope = "D2-13-A"
        self.rollback_fixture(scope)
        path = self.root / self.folder / f"d2-peer-{scope}-rollback-stock-rollback-check-phase-end.json"
        path.unlink()
        with self.assertRaises(OSError):
            self.check_rollback(scope)
        self.rollback_fixture(scope)
        path = self.root / self.folder / f"d2-peer-{scope}-{'1':0>32}-end.json"
        path.unlink()
        with self.assertRaisesRegex(ValueError, "rollbackRequestInventory"):
            self.check_rollback(scope)

    def test_d2_13_fault_status_and_timeout_are_not_success(self):
        scope = "D2-13-B"
        self.rollback_fixture(scope)
        path = self.root / self.folder / f"d2-peer-{scope}-{10:032x}-end.json"
        row = json.loads(path.read_text())
        for change in ({"status": 200}, {"outcome": "HTTP_TIMEOUT"}, {"tenant": "tenant-a"},
                       {"ordinal": 2}, {"timeoutMs": 4000}):
            with self.subTest(change=change):
                self.write(path.relative_to(self.root), {**row, **change})
                with self.assertRaises(ValueError):
                    self.check_rollback(scope)

    def test_d2_13_wrong_phase_time_or_scope_rejected(self):
        scope = "D2-13-A"
        self.rollback_fixture(scope)
        path = self.root / self.folder / f"d2-peer-{scope}-rollback-stock-replay-phase-start.json"
        row = json.loads(path.read_text())
        for change in ({"direction": "D2-13-B"}, {"utc": "2026-11-28T00:00:00+00:00"}):
            with self.subTest(change=change):
                self.write(path.relative_to(self.root), {**row, **change})
                with self.assertRaises(ValueError):
                    self.check_rollback(scope)

if __name__ == "__main__":
    unittest.main()
