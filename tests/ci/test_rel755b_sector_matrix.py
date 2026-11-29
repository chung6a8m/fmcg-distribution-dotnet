import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
import sys
sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"scripts"))
import rel755b_sector_matrix as b
import rel75_localdb_matrix as legacy

class SectorExperimentTests(unittest.TestCase):
    identity=("a"*40,"b"*40,"123","1")
    def test_fixed_plan_and_official_unchanged(self):
        self.assertEqual(len(b.plan()),24)
        self.assertEqual(len({(p["arm"],p["iteration"]) for p in b.plan()}),24)
        self.assertEqual([p["arm"] for p in b.plan()[:4]],["control","compatible-volume","control","compatible-volume"])
        self.assertEqual(len(legacy.plan(20)),60)
    def test_missing_cells_incomplete(self):
        with tempfile.TemporaryDirectory() as d: r=b.summarize(Path(d),self.identity)
        self.assertEqual(r["status"],"INCOMPLETE")
        self.assertEqual(r["counts"],{"INCOMPLETE":24})
        self.assertFalse(r["requiredCiEligible"])
    def row(self,arm,status,physical=8192,image="20261123.376.1",complete=True):
        return {"arm":arm,"status":status,"observationComplete":complete,
                "originalVolume":{"logicalBytes":512,"physicalAtomicityBytes":physical,"physicalPerformanceBytes":physical,"effectiveAtomicityBytes":4096},
                "native":{"imageVersion":image,"selectedVersion":"15.0.4382.1","sqlSignatures":[[5173,16,1]] if status=="BOOTSTRAP_FAILED" else []}}
    def test_matched_stratum_only(self):
        rows=[self.row("control","BOOTSTRAP_FAILED"),self.row("compatible-volume","READY")]
        self.assertEqual(b.stratify(rows)[1],"MATCHED_STRATUM_SUPPORTS_CANDIDATE")
        for other in (self.row("compatible-volume","READY",4096),self.row("compatible-volume","READY",image="different"),self.row("compatible-volume","READY",complete=False)):
            self.assertEqual(b.stratify([rows[0],other])[1],"INSUFFICIENT_MATCHED_GT4K_EVIDENCE")
    def test_failure_not_promoted(self):
        def fake(path,arm,iteration,identity):
            return {"iteration":iteration,**self.row(arm,"BOOTSTRAP_FAILED" if arm=="control" and iteration==1 else "READY")}
        with tempfile.TemporaryDirectory() as d,patch.object(b,"inspect_cell",side_effect=fake):
            r=b.summarize(Path(d),self.identity)
        self.assertEqual(r["status"],"COMPLETE_WITH_BOOTSTRAP_FAILURES")
        self.assertEqual(r["counts"],{"BOOTSTRAP_FAILED":1,"READY":23})
        self.assertEqual(r["causality"],"NOT_ESTABLISHED")
    def test_volume_identity_and_geometry(self):
        a={"rootDrive":"C:","volumeIdentitySha256":"a"*64,"logicalBytes":512,"physicalAtomicityBytes":4096,"physicalPerformanceBytes":4096,"effectiveAtomicityBytes":4096}
        self.assertTrue(b.same_volume(a,dict(a)))
        self.assertFalse(b.same_volume(a,{**a,"volumeIdentitySha256":"b"*64}))
        self.assertFalse(b.same_volume(a,{**a,"physicalAtomicityBytes":8192}))
if __name__=="__main__": unittest.main()
