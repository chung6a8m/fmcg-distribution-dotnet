import json
import sys
import tempfile
import unittest
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"tools"))
from verify_rel755c9_cell import inspect_rows, inspect_relay, read_records, inspect_original_log_coverage

def row(stage,time,role="api",**fields):
    result=dict(stage=stage,elapsedMs=time,operation=None,label=None,bytes=None,outcome=None)
    result.update(dict(thread=1) if role=="api" else dict(writableLength=0,needDrain=False))
    return result | fields

def witness(rows,**fields):
    return dict(rows=rows,dropped=0,publicationDrops=0) | fields

class DeliveryTests(unittest.TestCase):
    def test_operations_and_duration(self):
        actual=inspect_rows(witness([row("request-start",0),
            row("operation-start",1,operation=1,label="sql-trace-log"),
            row("operation-end",8,operation=1,label="sql-trace-log",outcome="returned"),
            row("operation-start",9,operation=2,label="pipe-flush"),
            row("operation-end",12,operation=2,label="pipe-flush",outcome="returned"),
            row("pipeline-exit",13)]),"api")
        self.assertEqual([7,3],[op["elapsedMs"] for op in actual["operations"]])
        self.assertEqual([],actual["gaps"])
    def test_partial_abort_is_not_complete(self):
        actual=inspect_rows(witness([row("request-start",0),
            row("operation-start",1,operation=1,label="pipe-write",bytes=10),
            row("request-aborted",2)]),"api")
        self.assertIn("unfinishedOperations",actual["gaps"])
        self.assertEqual(1,len(actual["pendingOperations"]))
    def test_backpressure_is_not_transport_completion(self):
        actual=inspect_rows(witness([row("request-start",0,"proxy"),
            row("operation-start",1,"proxy",operation=1,label="response-write",bytes=5),
            row("operation-end",2,"proxy",operation=1,label="response-write",outcome="backpressure",needDrain=True),
            row("response-drain",11,"proxy"),
            row("client-finish",12,"proxy")]),"proxy")
        self.assertEqual("backpressure",actual["operations"][0]["outcome"])
        self.assertEqual([11],actual["markers"]["response-drain"])
    def test_wrong_operation_and_nonmonotonic_time_rejected(self):
        for rows in ([row("request-start",0),row("operation-end",1,operation=1,label="pipe-flush",outcome="returned")],
                     [row("request-start",2),row("pipeline-exit",1)],
                     [row("request-start",0),row("operation-start",1,operation=1,label="private-payload")]):
            with self.assertRaises(ValueError): inspect_rows(witness(rows),"api")
    def test_relay_pid_route_order_and_timing(self):
        p=dict(id="a"*32,route="C1_SESSION")
        cap=dict(childPid=42,parentPid=43,role="api")
        r=dict(schema="REL755C9_RELAY_V1",**p,childPid=42,parentPid=43,kind="D2_PEER_HTTP",phase="start",
               sequence=7,receivedMs=2,forwardStartMs=5,forwardEndMs=12,fault=False)
        seq,actual=inspect_relay(r,cap,p,6)
        self.assertEqual(7,seq)
        self.assertEqual((3,7),(actual["queueMs"],actual["forwardMs"]))
        for wrong in (dict(childPid=44),dict(route="C2_CONFIRM"),dict(sequence=6),dict(forwardEndMs=4)):
            with self.assertRaises(ValueError): inspect_relay(r|wrong,cap,p,6)
    def test_zero_count_and_missing_file(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory); path=Path("capture.ndjson")
            (root/path).write_bytes(b"")
            self.assertEqual([],read_records(root,path,0))
            with self.assertRaises(ValueError): read_records(root,path,1)
            with self.assertRaises(ValueError): read_records(root,path,False)
            (root/path).write_text(json.dumps(dict(id="a"))+"\n",encoding="utf-8")
            self.assertEqual([dict(id="a")],read_records(root,path,1))
            with self.assertRaises(ValueError): read_records(root,path,0)
            (root/path).unlink()
            with self.assertRaises(OSError): read_records(root,path,0)

    def test_original_log_coverage_retains_late_proxy_failure(self):
        report = dict(api={"completed": {"operations": [{"label": "api-log"}, {"label": "sql-trace-log"}]}},
            proxy={"client-close": {"markers": {"event-ingress": [1], "event-client-close": [2]},
                "operations": [{"label": "log-ingress"}, {"label": "log-client-close"}]}},
            relay=[dict(role="api", kind="D2_PEER_HTTP", phase="start"),
                dict(role="api", kind="REL755C8_SQL_TRACE", phase="record"),
                dict(role="proxy", kind="DEV_HTTP_PROXY", phase="ingress"),
                dict(role="proxy", kind="DEV_HTTP_PROXY", phase="client-close")])
        self.assertEqual([], inspect_original_log_coverage(report))
        report["relay"].extend(dict(role="proxy", kind="DEV_HTTP_PROXY", phase=phase)
            for phase in ("upstream-aborted", "upstream-error"))
        self.assertEqual(["proxyEventCoverage:upstream-aborted", "proxyEventCoverage:upstream-error",
            "proxyLogCoverage:upstream-aborted", "proxyLogCoverage:upstream-error"],
            inspect_original_log_coverage(report))

    def test_missing_original_api_log_timing_is_a_gap(self):
        report = dict(api={"completed": {"operations": [{"label": "api-log"}]}}, proxy={},
            relay=[dict(role="api", kind="D2_PEER_HTTP", phase="start"),
                dict(role="api", kind="REL755C8_SQL_TRACE", phase="record")])
        self.assertEqual(["apiLogCoverage:sql-trace-log"], inspect_original_log_coverage(report))

if __name__=="__main__":
    unittest.main()
