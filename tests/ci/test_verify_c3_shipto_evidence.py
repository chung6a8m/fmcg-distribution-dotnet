import copy
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("verify_c3_shipto", Path(__file__).resolve().parents[2] / "tools/verify_c3_shipto_evidence.py")
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)


class ShipToEvidenceTests(unittest.TestCase):
    source = "a" * 40
    run_id = "b" * 32
    cid = "c" * 32
    cmd = "12345678-1234-1234-1234-123456789abc"

    def browser(self):
        base = dict(schema="C3_SHIPTO_BROWSER_V1", source=self.source, runId=self.run_id,
                    tenant="tenant-a", observedUtc="2026-12-14T12:00:00+00:00")
        def event(name, **extra):
            return dict(base, phase=name, id=self.cid, route="C1_SHIP_TO", **extra)
        return [event("fetch-start"), event("network-start", commandId=self.cmd),
                dict(base, phase="assertion-start"), event("network-headers", status=200),
                event("fetch-headers", status=200), event("parse-start"), event("parse-complete"),
                event("network-finished"), dict(base, phase="assertion-pass"), dict(base, phase="teardown-start")]

    def snapshot(self):
        def row(tenant, n):
            return dict(tenant=tenant, status="observed", commandRows=n, selectionRows=n, appliedRows=n, matchedRows=n)
        return dict(schema="C3_SHIPTO_COMMAND_STATE_V1", source=self.source, runId=self.run_id,
                    correlation=self.cid, commandId=self.cmd, githubRun="42", attempt="1", status="observed",
                    snapshots=[row("tenant-a", 1), row("tenant-b", 0)])

    def test_browser_exact_identity_and_terminal(self):
        self.assertEqual(mod.validate_browser(self.browser(), self.source, self.run_id)[:2], (self.cid, self.cmd))
        for mutation in ("duplicate", "foreign", "missing_assertion", "invalid_command", "missing_network_terminal", "wrong_status"):
            records = copy.deepcopy(self.browser())
            if mutation == "duplicate": records.append(records[1])
            elif mutation == "foreign": records[1]["tenant"] = "tenant-b"
            elif mutation == "missing_assertion": records.pop(8)
            elif mutation == "invalid_command": records[1]["commandId"] = "not-a-guid"
            elif mutation == "missing_network_terminal": records.pop(7)
            else: records[3]["status"] = 500
            with self.subTest(mutation=mutation), self.assertRaises(ValueError):
                mod.validate_browser(records, self.source, self.run_id)

    def test_snapshot_exact_scope_and_zero_peer(self):
        self.assertEqual(mod.validate_snapshot(self.snapshot(), self.source, self.run_id, self.cid, self.cmd, "42", "1"), (1, 1, 1, 1))
        for mutation in ("peer", "unavailable", "attempt", "duplicate"):
            row = copy.deepcopy(self.snapshot())
            if mutation == "peer": row["snapshots"][1]["commandRows"] = 1
            elif mutation == "unavailable": row["snapshots"][0]["status"] = "sqlError"
            elif mutation == "attempt": row["attempt"] = "2"
            else: row["snapshots"][1]["tenant"] = "tenant-a"
            with self.subTest(mutation=mutation), self.assertRaises(ValueError):
                mod.validate_snapshot(row, self.source, self.run_id, self.cid, self.cmd, "42", "1")

    def test_sql_attribution_short_success_and_failed_window(self):
        for matched, elapsed, passed, expected in (
            (1, 5000, False, "MATCHED_SAMPLES_NOT_CAUSAL"),
            (0, 249, True, "SHORT_SUCCESS_NO_MATCHED_SAMPLE"),
            (0, 250, True, "INCOMPLETE_NO_MATCHED_SQL_SAMPLE"),
            (0, 1, False, "INCOMPLETE_NO_MATCHED_SQL_SAMPLE"),
            (0, 5000, False, "INCOMPLETE_NO_MATCHED_SQL_SAMPLE"),
        ):
            with self.subTest(matched=matched, elapsed=elapsed, passed=passed):
                self.assertEqual(mod.sql_attribution(matched, elapsed, passed), expected)

    def test_sql_samples_exact_connection_and_window(self):
        start = mod.time("2026-12-14T12:00:01+00:00")
        end = mod.time("2026-12-14T12:00:02+00:00")
        correct = dict(spid=65, connectionId=self.cmd.upper())
        def sample(begin, finish, *records):
            return dict(startedUtc=begin, utc=finish, rows=list(records))
        before = "2026-12-14T12:00:00+00:00"
        within = "2026-12-14T12:00:01.500+00:00"
        after = "2026-12-14T12:00:03+00:00"
        samples = [
            sample(before, before, correct),
            sample(within, within, correct, correct),
            sample(within, within, dict(correct, spid=66)),
            sample(within, within, dict(correct, connectionId="wrong")),
            sample(after, after, correct),
        ]
        self.assertEqual(mod.matched_samples(samples, 65, self.cmd, start, end), 1)
        self.assertEqual(mod.matched_samples(samples[:1] + samples[2:], 65, self.cmd, start, end), 0)

    def test_abort_attribution_does_not_infer_causality(self):
        stamp = "2026-12-14T12:00:00+00:00"
        stages = [dict(phase="command_lookup_enter", elapsedMs=1),
                  dict(phase="fault", elapsedMs=100),
                  dict(phase="request_fault", elapsedMs=110)]
        for elapsed, preexisting, expected, order in (
            (90, False, "ABORT_CALLBACK_OBSERVED", "CALLBACK_BEFORE_FAULT"),
            (110, False, "ABORT_CALLBACK_OBSERVED", "CALLBACK_AFTER_FAULT"),
            (100, False, "ABORT_CALLBACK_OBSERVED", "SAME_MONOTONIC_TIME"),
            (0, True, "PREEXISTING_ABORT", "CALLBACK_BEFORE_FAULT"),
        ):
            with self.subTest(elapsed=elapsed, preexisting=preexisting):
                tx = dict(abortWitness=dict(registered=True, alreadyRequestedAtRegistration=preexisting,
                                           callback=dict(elapsedMs=elapsed, utc=stamp)))
                result = mod.abort_attribution(dict(requestAborted=True, elapsedMs=120), tx, stages)
                self.assertEqual(result["status"], expected)
                self.assertEqual(result["faultOrder"], order)
        tx = dict(abortWitness=dict(registered=True, alreadyRequestedAtRegistration=False, callback=None))
        self.assertEqual(mod.abort_attribution(dict(requestAborted=False, elapsedMs=120), tx, stages)["status"],
                         "NO_ABORT_OBSERVED")
        self.assertEqual(mod.abort_attribution(dict(requestAborted=True, elapsedMs=120), tx, stages)["status"],
                         "INCOMPLETE_ABORT_CALLBACK_MISSING")
        self.assertEqual(mod.abort_attribution(dict(requestAborted=True, elapsedMs=120), {}, stages)["status"],
                         "INCOMPLETE_ABORT_WITNESS")
        tx["abortWitness"]["callback"] = dict(elapsedMs=121, utc=stamp)
        self.assertEqual(mod.abort_attribution(dict(requestAborted=True, elapsedMs=120), tx, stages)["status"],
                         "INCOMPLETE_ABORT_CALLBACK_INVALID")
