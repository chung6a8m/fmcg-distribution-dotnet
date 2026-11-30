import sys
import unittest
import tempfile
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"tools"))
from verify_rel755c8_cell import attribution_gaps, inspect_sql, read_sql_capture_records
from verify_dev_http_evidence import read_owned

def row(phase, time, **kwargs):
    return dict(phase=phase,elapsedMs=time,utc="2026-11-30T00:00:00Z",connectionId=None,queueMs=None,
        streamId=None,operation=None,bytes=None,synchronous=None,probe=None,**{}) | kwargs

def trace(rows):
    return dict(attribution=rows,attributionDropped=0,unboundStream=0,outcome="RESPONSE_PARSED",route="C2_CONFIRM")

class AttributionTests(unittest.TestCase):
    def test_empty_capture_only_for_explicit_zero_count(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = Path("capture.ndjson")
            (root/path).write_bytes(b"")
            self.assertEqual([], read_sql_capture_records(root, path, 0))
            with self.assertRaises(ValueError):
                read_owned(root, path)
            with self.assertRaises(ValueError):
                read_sql_capture_records(root, path, 1)
            with self.assertRaises(ValueError):
                read_sql_capture_records(root, path, False)
            (root/path).write_bytes(b'{"id":"sample"}\n')
            self.assertEqual([{"id":"sample"}], read_sql_capture_records(root, path, 1))
            with self.assertRaises(ValueError):
                read_sql_capture_records(root, path, 0)
            with self.assertRaises(ValueError):
                read_sql_capture_records(root, path, 2)
            (root/path).unlink()
            with self.assertRaises(OSError):
                read_sql_capture_records(root, path, 0)
    def test_phases(self):
        self.assertEqual([],attribution_gaps(trace([row("event-RequestHeadersStart",1,connectionId=2)]),"phases"))
    def test_unbound_and_missing_scheduler(self):
        gaps=attribution_gaps(trace([row("event-RequestHeadersStart",1,connectionId=2),
            row("stream-write-start",2,streamId=1),row("stream-read-start",3,streamId=2,operation=1),row("stream-read-complete",4,streamId=2,operation=1,bytes=8)]),"transport")
        self.assertIn("streamUnbound",gaps)
        self.assertIn("schedulerUnobserved:send-enter",gaps)
    def test_complete_transport(self):
        rows=[row("scheduler-enqueue",0,probe="send-enter"),row("scheduler-run",1,probe="send-enter"),
            row("event-RequestHeadersStart",2,connectionId=2),row("stream-write-start",3,streamId=1),
            row("scheduler-enqueue",4,probe="request-headers-stop"),row("scheduler-run",5,probe="request-headers-stop"),
            row("stream-read-start",6,streamId=1,operation=1),row("stream-read-complete",7,streamId=1,operation=1,bytes=10,synchronous=True)]
        self.assertEqual([],attribution_gaps(trace(rows),"transport"))
    def test_success_requires_positive_bytes(self):
        rows=[row("stream-write-start",1,streamId=1),row("stream-read-start",2,streamId=1,operation=1),
            row("stream-read-complete",3,streamId=1,operation=1,bytes=0,synchronous=True)]
        self.assertIn("streamUnbound",attribution_gaps(trace(rows),"transport"))
    def test_timeout_reports_missing_attribution(self):
        gaps=attribution_gaps(trace([]) | {"outcome":"HTTP_TIMEOUT"},"transport")
        self.assertIn("connectionUnbound",gaps)
        self.assertIn("streamUnbound",gaps)
        self.assertIn("schedulerUnobserved:send-enter",gaps)
    def test_pending_timeout_preserves_missing_terminal_and_continuation(self):
        rows=[row("event-RequestHeadersStart",1,connectionId=2),row("stream-write-start",2,streamId=1),
            row("stream-read-start",3,streamId=1,operation=1),row("stream-read-issued",4,streamId=1,operation=1,synchronous=False)]
        gaps=attribution_gaps(trace(rows) | {"outcome":"HTTP_TIMEOUT"},"transport")
        self.assertIn("readLifecycleIncomplete",gaps)
        self.assertIn("readTerminalUnobserved",gaps)
        self.assertIn("schedulerUnobserved:read-pending",gaps)
    def test_late_terminal_callback_not_positive_latency(self):
        rows=[row("stream-write-start",1,streamId=1),row("stream-read-start",2,streamId=1,operation=1),
            row("stream-read-issued",3,streamId=1,operation=1,synchronous=False),
            row("stream-read-fault",4,streamId=1,operation=1),
            row("stream-read-task-terminal",5,streamId=1,operation=1)]
        self.assertIn("readTerminalAfterContinuation",attribution_gaps(trace(rows) | {"outcome":"HTTP_TIMEOUT"},"transport"))
    def test_sql_witness_cannot_bind_peer_tenant(self):
        p=dict(id="a"*32,route="C2_CONFIRM",apiPid=42,tenant="tenant-a",outcome="HTTP_TIMEOUT",status=None)
        events=[dict(kind="phase",stage="request-start",elapsedMs=0,utc="2026-11-30T00:00:00Z",spid=None),
            dict(kind="phase",stage="ownership-verified",elapsedMs=1,utc="2026-11-30T00:00:00Z",spid=53,
                tenant="tenant-b",connectionId="aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")]
        witness=dict(schema="REL755C8_SQL_TRACE_V1",id=p["id"],route=p["route"],apiPid=42,truncated=False,rows=events)
        with self.assertRaises(ValueError):
            inspect_sql(witness,p)
    def test_sql_identity_and_abort_snapshot(self):
        p=dict(id="a"*32,route="C2_CONFIRM",apiPid=42,outcome="HTTP_TIMEOUT",status=None)
        event=dict(kind="phase",stage="request-start",elapsedMs=0,utc="2026-11-30T00:00:00Z",spid=None)
        witness=dict(schema="REL755C8_SQL_ABORT_V1",id=p["id"],route=p["route"],apiPid=42,
            truncated=False,rows=[event],last=dict(kind="abort",stage="request-start",elapsedMs=3))
        self.assertEqual([],inspect_sql(witness,p))
        with self.assertRaises(ValueError):
            inspect_sql(witness | {"apiPid":43},p)
    def test_sql_success_missing_connection_fails_closed(self):
        p=dict(id="a"*32,route="C2_CONFIRM",apiPid=42,outcome="RESPONSE_PARSED",status=200)
        event=dict(kind="phase",stage="request-start",elapsedMs=0,utc="2026-11-30T00:00:00Z",spid=None)
        witness=dict(schema="REL755C8_SQL_TRACE_V1",id=p["id"],route=p["route"],apiPid=42,truncated=False,rows=[event])
        self.assertEqual(["sqlOwnershipMissing","sqlCommitMarkerMissing"],inspect_sql(witness,p))
    def test_bad_clock(self):
        with self.assertRaises(ValueError):
            attribution_gaps(trace([row("event-RequestHeadersStart",-1,connectionId=2)]),"phases")

if __name__=="__main__":
    unittest.main()
