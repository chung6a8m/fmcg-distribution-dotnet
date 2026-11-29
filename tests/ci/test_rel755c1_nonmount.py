import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import rel755c1_nonmount as c1
import rel75_localdb_matrix as legacy


class NonMountTests(unittest.TestCase):
    identity = ("a" * 40, "b" * 40, "123", "1")

    @staticmethod
    def row(arm, iteration, *, physical=4096, status="READY", complete=True):
        geometry = {"rootDrive": "C:", "volumeIdentitySha256": "a" * 64,
                    "logicalBytes": 512, "physicalAtomicityBytes": physical,
                    "physicalPerformanceBytes": physical, "effectiveAtomicityBytes": 4096,
                    "maxPhysicalBytes": physical}
        return {"arm": arm, "iteration": iteration, "status": status,
                "nativeEvidenceComplete": complete, "imageVersion": "20261123.1.1",
                "selectedVersion": "15.0.4382.1" if arm == "win22-auto" else "17.0.4025.3",
                "sectorBefore": dict(geometry), "sectorAfter": dict(geometry)}

    def summarize(self, fake, extra=None):
        with tempfile.TemporaryDirectory() as temp, patch.object(c1.probe, "observe_cell", side_effect=fake):
            root = Path(temp)
            if extra:
                (root / extra).mkdir()
            return c1.summarize(root, self.identity)

    def test_balanced_fixed_plan_and_original_unchanged(self):
        plan = c1.plan()
        self.assertEqual(len(plan), 24)
        self.assertEqual({(r["arm"], r["os"], r["iteration"]) for r in plan},
                         {(arm, os, i) for arm, os in
                          (("win22-auto", "windows-2022"), ("win25-auto", "windows-2025"))
                          for i in range(1, 13)})
        self.assertEqual(len(legacy.plan(20)), 60)
        self.assertEqual(len(c1.probe.plan()), 24)

    def test_all_ready_is_not_causality_or_gt4k_coverage(self):
        result = self.summarize(lambda path, arm, i, identity: self.row(arm, i))
        self.assertEqual(result["status"], "COMPLETE_ALL_READY")
        self.assertEqual(result["counts"], {"READY": 24})
        self.assertEqual(result["sharedGeometryClasses"], ["LE_4K"])
        self.assertEqual(result["gt4kCoverage"], "NOT_OBSERVED_IN_BOTH_ARMS")
        self.assertFalse(result["officialEligible"])
        self.assertFalse(result["causalRemediationProven"])
        self.assertEqual(result["candidateSelection"], "NOT_AUTOMATIC")

    def test_failure_retained_and_actual_geometry_stratified(self):
        def fake(path, arm, i, identity):
            if arm == "win22-auto" and i == 1:
                return self.row(arm, i, physical=8192, status="BOOTSTRAP_FAILED")
            if arm == "win25-auto" and i == 1:
                return self.row(arm, i, physical=8192)
            return self.row(arm, i)
        result = self.summarize(fake)
        self.assertEqual(result["status"], "COMPLETE_WITH_BOOTSTRAP_FAILURES")
        self.assertEqual(result["counts"], {"READY": 23, "BOOTSTRAP_FAILED": 1})
        self.assertEqual(result["gt4kCoverage"], "BOTH_ARMS_OBSERVED")
        self.assertEqual(len(result["strata"]), 4)
        bad = next(s for s in result["strata"] if "BOOTSTRAP_FAILED" in s["counts"])
        self.assertEqual((bad["arm"], bad["physicalAtomicityBytes"], bad["selectedVersion"]),
                         ("win22-auto", 8192, "15.0.4382.1"))

    def test_partial_and_volume_drift_fail_closed(self):
        def fake(path, arm, i, identity):
            row = self.row(arm, i, complete=i != 1)
            if i == 2:
                row["sectorAfter"]["volumeIdentitySha256"] = "b" * 64
            return row
        result = self.summarize(fake)
        self.assertEqual(result["status"], "INCOMPLETE")
        self.assertEqual(result["partial"], 4)

    def test_missing_and_other_attempt_never_replace(self):
        with tempfile.TemporaryDirectory() as temp:
            result = c1.summarize(Path(temp), self.identity)
        self.assertEqual(result["status"], "INCOMPLETE")
        self.assertEqual(result["counts"], {"INCOMPLETE": 24})
        result = self.summarize(lambda path, arm, i, identity: self.row(arm, i),
                                extra="rel755c1-123-2-win22-auto-1")
        self.assertEqual(result["status"], "INCOMPLETE")
        self.assertEqual(result["unexpectedArtifacts"], 1)

    def test_engine_and_image_drift_is_not_pooled(self):
        def fake(path, arm, i, identity):
            row = self.row(arm, i)
            if arm == "win25-auto" and i == 2:
                row["imageVersion"] = "20261124.1.1"
                row["selectedVersion"] = "17.0.4026.1"
            return row
        result = self.summarize(fake)
        self.assertEqual(len(result["strata"]), 3)
        self.assertEqual(sum(s["counts"].get("READY", 0) for s in result["strata"]), 24)


if __name__ == "__main__":
    unittest.main()
