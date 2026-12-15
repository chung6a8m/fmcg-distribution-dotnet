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

    def proxy(self):
        return [dict(phase=name, **extra) for name, extra in (
            ("ingress", {}), ("upstream-request", {}), ("upstream-headers", {"status": 200}),
            ("upstream-end", {}), ("client-finish", {"status": 200}))]

    def test_proxy_success_requires_complete_coherent_delivery(self):
        end = dict(status=200, responseStarted=True)
        self.assertEqual(mod.proxy_attribution(self.proxy(), end, True)["status"], "NORMAL_HTTP_200")
        for mutation, reason in (
            ("no_headers", "MISSING_UPSTREAM_HEADERS"), ("no_upstream_end", "MISSING_UPSTREAM_TERMINAL"),
            ("duplicate", "DUPLICATE_PHASE"), ("client_close", "SUCCESS_DELIVERY_NOT_RECONCILED"),
            ("api_status", "API_PROXY_STATUS_MISMATCH"), ("client_status", "UPSTREAM_CLIENT_STATUS_MISMATCH"),
            ("all_500", "SUCCESS_DELIVERY_NOT_RECONCILED"), ("no_response_start", "SUCCESS_DELIVERY_NOT_RECONCILED"),
            ("late_error", "CONFLICTING_UPSTREAM_TERMINAL"), ("invalid_status", "INVALID_HTTP_STATUS"),
        ):
            proxy, api = self.proxy(), dict(end)
            if mutation == "no_headers": proxy.pop(2)
            elif mutation == "no_upstream_end": proxy.pop(3)
            elif mutation == "duplicate": proxy.append(dict(proxy[3]))
            elif mutation == "client_close": proxy[4] = dict(phase="client-close")
            elif mutation == "api_status": api["status"] = 500
            elif mutation == "client_status": proxy[4]["status"] = 500
            elif mutation == "all_500": api["status"] = proxy[2]["status"] = proxy[4]["status"] = 500
            elif mutation == "no_response_start": api["responseStarted"] = False
            elif mutation == "late_error": proxy.append(dict(phase="upstream-error", errorCode="ECONNRESET"))
            else: proxy[2]["status"] = "200"
            with self.subTest(mutation=mutation):
                self.assertEqual(mod.proxy_attribution(proxy, api, True), dict(status="INCOMPLETE", reason=reason))

    def test_proxy_failure_retains_observed_delivery_or_gap(self):
        end = dict(status=200, responseStarted=True)
        self.assertEqual(mod.proxy_attribution(self.proxy(), end, False)["status"], "UPSTREAM_COMPLETE_CLIENT_FINISHED")
        proxy = self.proxy()
        proxy[-1] = dict(phase="client-close")
        self.assertEqual(mod.proxy_attribution(proxy, end, False)["status"], "UPSTREAM_COMPLETE_CLIENT_CLOSED")
        proxy[3:4] = [dict(phase="upstream-aborted"), dict(phase="upstream-error", errorCode="ECONNRESET")]
        self.assertEqual(mod.proxy_attribution(proxy, end, False),
                         dict(status="ERROR_PATH_OBSERVED", errorPhases=["upstream-aborted", "upstream-error"]))
        self.assertEqual(mod.proxy_attribution(proxy, end, True)["status"], "INCOMPLETE")
        self.assertEqual(mod.proxy_attribution(proxy[:3] + proxy[-1:], end, False)["reason"], "MISSING_UPSTREAM_TERMINAL")
        proxy = self.proxy()[:2] + [dict(phase="proxy-error", errorCode="ECONNREFUSED"), dict(phase="client-finish", status=502)]
        self.assertEqual(mod.proxy_attribution(proxy, dict(status=200, responseStarted=False), False)["status"], "ERROR_PATH_OBSERVED")
