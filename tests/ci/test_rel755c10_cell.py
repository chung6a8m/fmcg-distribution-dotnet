import sys
import unittest
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_rel755c10_cell import (compare_capture, inspect_sink, queued_worker_gaps,
                                  original_inventory, c9_original_inventory)

def rows(mode="queued"):
    identity = dict(id="a"*32, route="C1_SESSION", kind="D2_PEER_HTTP", phase="start", lineHash="b"*64)
    relay = dict(schema="REL755C9_RELAY_V1", childPid=42, sequence=17, **identity,
                 receivedMs=10, forwardStartMs=11, forwardEndMs=12)
    sink = dict(schema="REL755C10_SINK_V1", apiPid=42, mode=mode, sequence=1, **identity,
                serializationMs=2, dispatchMs=3, sinkStartMs=7, sinkEndMs=9, delivery=mode,
                callerThread=5, sinkThread=6 if mode=="queued" else 5, fault=False, metadataFallback=False)
    return relay, sink

class SinkEvidenceTests(unittest.TestCase):
    def test_exact_original_and_independent_clock_durations(self):
        for mode in ("sync", "queued"):
            relay, sink = rows(mode)
            reports, gaps, n = compare_capture([relay], [sink], 42, mode)
            self.assertEqual(([],1), (gaps,n))
            self.assertEqual(2, reports[0]["sinkMs"])
            self.assertEqual(4 if mode=="queued" else None, reports[0]["queueMs"])
            self.assertEqual(1, reports[0]["parentRelay"]["forwardMs"])

    def test_missing_and_wrong_hash_not_promoted(self):
        relay, sink = rows()
        self.assertTrue(compare_capture([relay], [], 42, "queued")[1][0].startswith("missingSink:"))
        gaps = compare_capture([relay], [sink | {"lineHash":"c"*64}], 42, "queued")[1]
        self.assertEqual(2, len(gaps))
        self.assertTrue(gaps[0].startswith("missingSink:"))
        self.assertTrue(gaps[1].startswith("orphanSink:"))

    def test_wrong_pid_thread_order_mode_and_sequence_rejected(self):
        relay, sink = rows()
        for changes in ({"apiPid":43}, {"sinkThread":5}, {"sinkEndMs":2},
                        {"mode":"sync"}, {"sequence":True}, {"lineHash":"bad"}):
            with self.assertRaises(ValueError):
                inspect_sink(sink | changes, 42, "queued")
        with self.assertRaises(ValueError):
            compare_capture([relay], [sink,sink], 42, "queued")

    def test_overflow_fault_missing_sequence_and_metadata_fallback(self):
        relay, sink = rows()
        for changes in ({"delivery":"overflow-inline", "sinkThread":5},
                        {"fault":True}, {"metadataFallback":True}):
            self.assertTrue(compare_capture([relay],[sink | changes],42,"queued")[1])
        self.assertIn("sinkSequenceGap:42", compare_capture([relay],[sink | {"sequence":2}],42,"queued")[1])

    def test_duplicate_lines_do_not_invent_a_pair(self):
        relay, sink = rows()
        reports, gaps, n = compare_capture([relay,relay | {"sequence":18}],
            [sink,sink | {"sequence":2,"dispatchMs":9,"sinkStartMs":9,"sinkEndMs":11}],42,"queued")
        self.assertEqual(([],2), (gaps,n))
        self.assertTrue(all(x["parentRelay"] is None for x in reports))

    def test_single_queued_worker_nonoverlap(self):
        first = dict(delivery="queued", sinkThread=6, sequence=1, sinkStartMs=10, sinkEndMs=12)
        second = first | {"sequence": 2, "sinkStartMs": 12, "sinkEndMs": 14}
        self.assertEqual([], queued_worker_gaps([second, first], 42))
        self.assertIn("queuedWorkerMultiplicity:42", queued_worker_gaps([first, second | {"sinkThread": 7}], 42))
        self.assertIn("queuedSinkOverlap:42", queued_worker_gaps([first, second | {"sinkStartMs": 11}], 42))

    def test_per_correlation_inventory_rejects_equal_total(self):
        row = dict(childPid=42, id="a"*32, route="C1_SESSION", kind="D2_PEER_HTTP", phase="start", sequence=1)
        request = dict(id=row["id"], route=row["route"], relay=[row | {"role": "api"}])
        self.assertEqual(original_inventory([row]), c9_original_inventory([request]))
        for changes in ({"id": "b"*32}, {"childPid": 43}, {"phase": "end"}, {"sequence": 2}):
            self.assertNotEqual(original_inventory([row | changes]), c9_original_inventory([request]))
        self.assertNotEqual(original_inventory([]), c9_original_inventory([request]))

if __name__ == "__main__":
    unittest.main()
