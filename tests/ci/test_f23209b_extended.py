import importlib.util
import sys
from pathlib import Path
import unittest

TOOLS = Path(__file__).resolve().parents[2] / "tools"
sys.path.insert(0, str(TOOLS))
try:
    SPEC = importlib.util.spec_from_file_location("verify_f23209b_extended", TOOLS / "verify_f23209b_extended.py")
    V = importlib.util.module_from_spec(SPEC)
    SPEC.loader.exec_module(V)
finally:
    sys.path.remove(str(TOOLS))

BEFORE = "2026-12-04T04:00:00Z"
AFTER = "2026-12-04T04:00:01Z"


def stage(phase, utc=BEFORE):
    return {"phase": phase, "utc": utc}


class F23209BTests(unittest.TestCase):
    def test_no_row_without_terminal_is_unknown(self):
        self.assertEqual(V.classify_transaction([stage("delivery_batch_enter")], "NO_COMMAND_OBSERVED", AFTER),
                         "TRANSACTION_OUTCOME_UNKNOWN")

    def test_confirmed_rollback_and_snapshot(self):
        self.assertEqual(V.classify_transaction([stage("rollback_returned")], "NO_COMMAND_OBSERVED", AFTER),
                         "ROLLBACK_RETURNED_AND_NO_ROW")

    def test_late_rollback_not_confirmed_by_earlier_snapshot(self):
        self.assertEqual(V.classify_transaction([stage("rollback_returned", AFTER)], "NO_COMMAND_OBSERVED", BEFORE),
                         "ROLLBACK_RETURNED_SNAPSHOT_UNCONFIRMED")

    def test_rollback_failure_is_not_terminal(self):
        self.assertEqual(V.classify_transaction([stage("rollback_not_confirmed")], "NO_COMMAND_OBSERVED", AFTER),
                         "TRANSACTION_OUTCOME_UNKNOWN")

    def test_commit_requires_durable_snapshot(self):
        self.assertEqual(V.classify_transaction([stage("commit_returned")], "NO_COMMAND_OBSERVED", AFTER),
                         "COMMIT_RETURNED_SNAPSHOT_UNCONFIRMED")
        self.assertEqual(V.classify_transaction([stage("commit_returned")], "DURABLE_APPLIED", AFTER),
                         "COMMIT_RETURNED_AND_DURABLE")

    def test_conflicting_terminal_markers(self):
        self.assertEqual(V.classify_transaction([stage("commit_returned"), stage("rollback_returned")],
                                               "DURABLE_APPLIED", AFTER), "CONFLICTING_TERMINALS")

    def test_duplicate_proxy_phase_rejected(self):
        row = {"schema": "DEV_HTTP_PROXY_V1", "route": "D2_TRIPS", "phase": "ingress", "vitePid": 1}
        with self.assertRaises(ValueError):
            V.transport({"id": [row, row]}, "id", "D2_TRIPS")

    def test_mismatched_route_rejected(self):
        with self.assertRaises(ValueError):
            V.transport({"id": [{"route": "C1_SESSION"}]}, "id", "D2_TRIPS")

    def test_success_requires_both_api_and_proxy(self):
        with self.assertRaises(ValueError):
            V.exact_success_transport([], [], {}, 200)
        with self.assertRaises(ValueError):
            V.exact_success_transport([{}], [{"faulted": False, "requestAborted": False, "status": 200}], {}, 200)

    def test_missing_request_is_not_synthesized(self):
        self.assertEqual(V.transport({}, "unknown", "D2_TRIPS"), ([], [], {}))


if __name__ == "__main__":
    unittest.main()
