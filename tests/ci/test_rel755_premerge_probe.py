import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import rel755_premerge_probe as probe
import rel75_localdb_matrix as legacy


class PremergeProbeTests(unittest.TestCase):
    identity = ("a" * 40, "b" * 40, "123", "1")

    def test_plan_is_distinct_and_finite(self):
        plan = probe.plan()
        self.assertEqual(len(plan), 24)
        self.assertEqual(len({(p["arm"], p["iteration"]) for p in plan}), 24)
        self.assertEqual({arm: sum(p["arm"] == arm for p in plan) for arm in probe.ALLOCATIONS},
                         probe.ALLOCATIONS)
        self.assertEqual(len(legacy.plan(1)), 3)
        self.assertEqual(len(legacy.plan(20)), 60)
        with self.assertRaises(ValueError):
            legacy.plan(8)

    def test_absent_cells_cannot_pass(self):
        with tempfile.TemporaryDirectory() as temp:
            result = probe.summarize(Path(temp), self.identity)
        self.assertEqual(result["status"], "INCOMPLETE")
        self.assertEqual(result["counts"], {"INCOMPLETE": 24})
        self.assertFalse(result["officialEligible"])

    def test_bootstrap_failure_remains_failure_and_other_attempt_is_unexpected(self):
        def fake(path, arm, iteration, identity):
            return {"arm": arm, "iteration": iteration,
                    "status": "BOOTSTRAP_FAILED" if arm == "win22-auto" and iteration == 1 else "READY",
                    "nativeEvidenceComplete": True}
        with tempfile.TemporaryDirectory() as temp, patch.object(probe, "observe_cell", side_effect=fake):
            result = probe.summarize(Path(temp), self.identity)
            self.assertEqual(result["status"], "COMPLETE_WITH_BOOTSTRAP_FAILURES")
            self.assertEqual(result["counts"], {"READY": 23, "BOOTSTRAP_FAILED": 1})
            (Path(temp) / "rel755-premerge-123-2-win22-auto-1").mkdir()
            result = probe.summarize(Path(temp), self.identity)
            self.assertEqual(result["status"], "INCOMPLETE")
            self.assertEqual(result["unexpectedArtifacts"], 1)

    def test_partial_observation_does_not_pass(self):
        def fake(path, arm, iteration, identity):
            return {"arm": arm, "iteration": iteration, "status": "READY",
                    "nativeEvidenceComplete": not (arm == "win25-auto" and iteration == 6)}
        with tempfile.TemporaryDirectory() as temp, patch.object(probe, "observe_cell", side_effect=fake):
            result = probe.summarize(Path(temp), self.identity)
        self.assertEqual(result["status"], "INCOMPLETE")
        self.assertEqual(result["partial"], 1)


if __name__ == "__main__":
    unittest.main()
