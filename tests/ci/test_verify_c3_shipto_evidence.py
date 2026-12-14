import copy
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("verify_c3_shipto", Path(__file__).resolve().parents[2] / "tools/verify_c3_shipto_evidence.py")
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)


class ShipToEvidenceTests(unittest.TestCase):
    source = "a" * 40
    run = "b" * 32
    cid = "c" * 32
    cmd = "12345678-1234-1234-1234-123456789abc"

    def browser(self):
        base = dict(schema="C3_SHIPTO_BROWSER_V1", source=self.source, runId=self.run,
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
        return dict(schema="C3_SHIPTO_COMMAND_STATE_V1", source=self.source, runId=self.run,
                    correlation=self.cid, commandId=self.cmd, githubRun="42", attempt="1", status="observed",
                    snapshots=[row("tenant-a", 1), row("tenant-b", 0)])

    def test_browser_exact_identity_and_terminal(self):
        self.assertEqual(mod.validate_browser(self.browser(), self.source, self.run)[:2], (self.cid, self.cmd))
        for mutation in ("duplicate", "foreign", "missing_assertion", "invalid_command", "missing_network_terminal", "wrong_status"):
            records = copy.deepcopy(self.browser())
            if mutation == "duplicate": records.append(records[1])
            elif mutation == "foreign": records[1]["tenant"] = "tenant-b"
            elif mutation == "missing_assertion": records.pop(8)
            elif mutation == "invalid_command": records[1]["commandId"] = "not-a-guid"
            elif mutation == "missing_network_terminal": records.pop(7)
            else: records[3]["status"] = 500
            with self.subTest(mutation=mutation), self.assertRaises(ValueError):
                mod.validate_browser(records, self.source, self.run)

    def test_snapshot_exact_scope_and_zero_peer(self):
        self.assertEqual(mod.validate_snapshot(self.snapshot(), self.source, self.run, self.cid, self.cmd, "42", "1"), (1, 1, 1, 1))
        for mutation in ("peer", "unavailable", "attempt", "duplicate"):
            row = copy.deepcopy(self.snapshot())
            if mutation == "peer": row["snapshots"][1]["commandRows"] = 1
            elif mutation == "unavailable": row["snapshots"][0]["status"] = "sqlError"
            elif mutation == "attempt": row["attempt"] = "2"
            else: row["snapshots"][1]["tenant"] = "tenant-a"
            with self.subTest(mutation=mutation), self.assertRaises(ValueError):
                mod.validate_snapshot(row, self.source, self.run, self.cid, self.cmd, "42", "1")
