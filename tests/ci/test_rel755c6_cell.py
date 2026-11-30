import sys
import unittest
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[2]/"tools"))
from verify_rel755c6_cell import (delta, validate_stream, COUNTERS, LOG_COUNTERS,
                                   log_counter_status, disk_latency_ms, classify_window)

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
    def test_empty_log_counters_are_unavailable(self):
        self.assertEqual(log_counter_status(dict(logCounters=[])), "unavailable")
        self.assertEqual(log_counter_status(dict(logCounters=[dict(name="Log Flushes/sec",value=12,type=1)])), "partial")
        self.assertEqual(log_counter_status(dict(logCounters=[dict(name=n,value=12,type=1) for n in LOG_COUNTERS])), "captured")
        with self.assertRaises(ValueError):
            log_counter_status(dict(logCounters=[],logCounterStatus="captured"))
    def test_raw_disk_discontinuity_is_not_negative_latency(self):
        before=dict(drive="C:",timestampPerfTime=100,frequencyPerfTime=1000,
                    avgDiskSecPerWrite=100,avgDiskSecPerWriteBase=10)
        self.assertEqual(disk_latency_ms(before,dict(before,timestampPerfTime=200,avgDiskSecPerWrite=120,
                                                    avgDiskSecPerWriteBase=12),"Write"),(10.0,"available"))
        self.assertEqual(disk_latency_ms(before,dict(before,timestampPerfTime=200,avgDiskSecPerWrite=1,
                                                    avgDiskSecPerWriteBase=12),"Write"),(None,"discontinuity"))
        self.assertEqual(disk_latency_ms(before,dict(before,timestampPerfTime=200),"Write"),(None,"noOperations"))
    def test_sample_count_does_not_prove_request_window(self):
        start="2026-11-29T15:00:01Z"
        end="2026-11-29T15:00:02Z"
        interval=dict(fileId=2,drive="C:",startUtc="2026-11-29T15:00:00Z",endStartedUtc="2026-11-29T15:00:03Z",endUtc="2026-11-29T15:00:03Z")
        self.assertEqual(classify_window([interval],start,end),"bracketed")
        self.assertEqual(classify_window([dict(interval,startUtc="2026-11-29T15:00:01.5Z")],start,end),"overlapOnly")
        self.assertEqual(classify_window([],start,end),"unavailable")
        first=dict(interval,endStartedUtc="2026-11-29T15:00:01.4Z",endUtc="2026-11-29T15:00:01.5Z")
        second=dict(interval,startUtc=first["endUtc"])
        self.assertEqual(classify_window([first,second],start,end),"bracketed")
        self.assertEqual(classify_window([first,dict(second,startUtc="2026-11-29T15:00:01.6Z")],start,end),"overlapOnly")
        self.assertEqual(classify_window([first,dict(second,fileId=3)],start,end),"overlapOnly")
    def test_stream_identity_and_complete(self):
        row=dict(schema="REL755C6_IO_V1",ordinal=1,kind="start",source="a",
                 utc="2026-11-29T15:00:00Z",elapsedMs=0)
        last=dict(row,ordinal=2,kind="stop",elapsedMs=1)
        self.assertTrue(validate_stream([row,last],row["schema"],{"source":"a"}))
        self.assertFalse(validate_stream([row],row["schema"],{"source":"a"}))
        with self.assertRaises(ValueError):
            validate_stream([row,dict(last,source="b")],row["schema"],{"source":"a"})

if __name__=="__main__": unittest.main()
