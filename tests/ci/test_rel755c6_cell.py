import sys
import unittest
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[2]/"tools"))
from verify_rel755c6_cell import delta, validate_stream, COUNTERS

class IoEvidenceTests(unittest.TestCase):
    def file(self):
        return dict(fileId=2,fileKind="LOG",drive="C:",engineSampleMs=100,**{k:10 for k in COUNTERS})
    def test_positive_delta(self):
        a=self.file()
        self.assertEqual(delta(a,dict(a,engineSampleMs=110,writes=12,writeStallMs=30))["writeStallMs"],20)
    def test_reset_is_not_latency(self):
        a=self.file()
        self.assertIsNone(delta(a,dict(a,engineSampleMs=99)))
        self.assertIsNone(delta(a,dict(a,engineSampleMs=110,writes=9)))
        with self.assertRaises(ValueError):
            delta(a,dict(a,fileId=3))
    def test_stream_identity_and_complete(self):
        row=dict(schema="REL755C6_IO_V1",ordinal=1,kind="start",source="a",
                 utc="2026-11-29T15:00:00Z",elapsedMs=0)
        last=dict(row,ordinal=2,kind="stop",elapsedMs=1)
        self.assertTrue(validate_stream([row,last],row["schema"],{"source":"a"}))
        self.assertFalse(validate_stream([row],row["schema"],{"source":"a"}))
        with self.assertRaises(ValueError):
            validate_stream([row,dict(last,source="b")],row["schema"],{"source":"a"})

if __name__=="__main__": unittest.main()
