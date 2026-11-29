import sys
import unittest
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"tools"))
from verify_rel755c8_cell import attribution_gaps, inspect_sql

def row(phase, time, **kwargs):
    return dict(phase=phase,elapsedMs=time,utc="2026-11-30T00:00:00Z",connectionId=None,queueMs=None,
        streamId=None,operation=None,bytes=None,synchronous=None,probe=None,**{}) | kwargs

def trace(rows):
    return dict(attribution=rows,attributionDropped=0,unboundStream=0,outcome="RESPONSE_PARSED",route="C2_CONFIRM")

class AttributionTests(unittest.TestCase):
    def test_phases(self):
        self.assertEqual([],attribution_gaps(trace([row("event-RequestHeadersStart",1,connectionId=2)]),"phases"))
    def test_unbound_and_missing_scheduler(self):
        gaps=attribution_gaps(trace([row("event-RequestHeadersStart",1,connectionId=2),
            row("stream-write-start",2,streamId=1),row("stream-read-complete",3,streamId=2,bytes=8)]),"transport")
        self.assertIn("streamUnbound",gaps)
        self.assertIn("schedulerUnobserved:send-enter",gaps)
    def test_complete_transport(self):
        rows=[row("scheduler-enqueue",0,probe="send-enter"),row("scheduler-run",1,probe="send-enter"),
            row("event-RequestHeadersStart",2,connectionId=2),row("stream-write-start",3,streamId=1),
            row("scheduler-enqueue",4,probe="request-headers-stop"),row("scheduler-run",5,probe="request-headers-stop"),
            row("stream-read-complete",6,streamId=1,bytes=10)]
        self.assertEqual([],attribution_gaps(trace(rows),"transport"))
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
