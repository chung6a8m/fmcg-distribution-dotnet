import sys
import unittest
from pathlib import Path
sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"tools"))
from verify_rel755c7_cell import inspect_trace

class TraceTests(unittest.TestCase):
    def fixture(self):
        p=dict(source="a"*40,runId="b"*32,id="c"*32,route="C1_SESSION",tenant="tenant-a",apiPid=1,vitePid=2,direction="initial",casePhase="initial",ordinal=1,status=200,outcome="RESPONSE_PARSED")
        names=["ticket-created","start-receipt-enter","start-receipt-exit","begin-return","send-enter","net-RequestStart","send-task-return","net-ResponseHeadersStop","net-ResponseContentStop","net-RequestStop","send-complete","read-enter","read-exit","json-enter","json-exit","assertion-enter","assertion-exit","end-enter","end-receipt-enter","end-receipt-exit","end-return"]
        rows=[dict(phase=k,elapsedMs=i,utc="2026-11-29T00:00:00Z",thread=1,pending=0,threads=1,completed=0,gen0=0,gen1=0,gen2=0) for i,k in enumerate(names)]
        q=dict(p,schema="REL755C7_CLIENT_V1",mode="sync",clientPid=3,trace=dict(rows=rows,dropped=0,unboundProcessCallbacksDuringWindow=0))
        return q,p
    def test_complete(self):
        q,p=self.fixture()
        t=inspect_trace(q,p,"sync")
        self.assertTrue(t["transportComplete"])
        self.assertEqual(t["missing"],[])
        self.assertEqual(t["intervals"]["startReceipt"],1)
    def test_missing_transport_not_zero(self):
        q,p=self.fixture()
        q["trace"]["rows"]=[x for x in q["trace"]["rows"] if x["phase"]!="net-ResponseContentStop"]
        self.assertFalse(inspect_trace(q,p,"sync")["transportComplete"])
    def test_reject_wrong_mode(self):
        q,p=self.fixture()
        with self.assertRaises(ValueError): inspect_trace(q,p,"deferred")
    def test_reject_nonmonotonic(self):
        q,p=self.fixture()
        q["trace"]["rows"][-1]["elapsedMs"]=0
        with self.assertRaises(ValueError): inspect_trace(q,p,"sync")
    def test_missing_phase(self):
        q,p=self.fixture()
        q["trace"]["rows"]=[x for x in q["trace"]["rows"] if x["phase"]!="read-exit"]
        t=inspect_trace(q,p,"sync")
        self.assertIn("read-exit",t["missing"])
        self.assertIsNone(t["intervals"]["read"])
