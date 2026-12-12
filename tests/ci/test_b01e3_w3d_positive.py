"""Synthetic raw verifier regressions; not runtime evidence."""
import copy
import json
import sys
import unittest
from pathlib import Path
from uuid import UUID

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_b01e3_w3d_positive import verify_successor_journal, verify_boundary_replay, REPLAY_TABLES, TENANTS, verify_downstream_roles, verify_transfer_proof, TRANSFER_TABLES


def uid(n):
    return str(UUID(int=n))


def fixture(tenant, offset):
    trip,line,destination,binding,right,assign,transfer=map(uid,range(offset,offset+7))
    b=dict(tenant=tenant,trip=trip,aLine=line,calls=[],recoveries=[])
    rows=[]
    for cmd,kind,suffix,body in (
        (assign,"A_ASSIGN_SUCCESSOR","assign-successor",dict(bindingId=binding,quantity=3)),
        (transfer,"A_TRANSFER_HELD","transfer-held",dict(bindingId=binding,quantity=3,successorRightId=right,neverLoaded=0,returned=3))
    ):
        request=dict(commandId=cmd,destinationTripId=destination,quantity="3")
        response=dict(body,outcome="APPLIED")
        path="/trip/"+trip+"/a-remainders/"+line+"/"+suffix
        b["calls"].append(dict(path=path,request=request,response=response,httpStatus=200))
        for name,role,status,payload,outcome in (
            ("replay","OPS",200,request,response),
            ("conflict","OPS",409,dict(request,quantity=2),dict(code="COMMAND_PAYLOAD_CONFLICT")),
            ("wrong-role","RECEIVER",403,request,None),
            ("peer-tenant","PEER_OPS",403,request,None)
        ):
            b["recoveries"].append(dict(path=path,kind=name,role=role,httpStatus=status,request=payload,response=outcome))
        rows.append(dict(TenantId=tenant,ActorId="app05-tenant-ops",CommandId=cmd,Applied=True,
                         Receipt=json.dumps(dict(body,_scope=dict(kind=kind,trip=trip,line=line,destination=destination)))))
    return dict(successorCommands=rows),dict(successorCommands=[]),b,tenant


class SuccessorJournalTests(unittest.TestCase):
    def test_two_distinct_tenants(self):
        a=fixture("tenant-a",1)
        b=fixture("tenant-b",21)
        self.assertNotEqual(verify_successor_journal(*a),verify_successor_journal(*b))
        verify_successor_journal(*a)

    def test_peer_journal_cannot_substitute(self):
        a=fixture("tenant-a",1)
        b=fixture("tenant-b",21)
        with self.assertRaises(SystemExit):
            verify_successor_journal(b[0],a[1],a[2],a[3])

    def test_extra_row(self):
        a=fixture("tenant-a",1)
        a[0]["successorCommands"].append(copy.deepcopy(a[0]["successorCommands"][0]))
        with self.assertRaises(SystemExit):
            verify_successor_journal(*a)

    def test_wrong_scope(self):
        a=fixture("tenant-a",1)
        row=a[0]["successorCommands"][0]
        value=json.loads(row["Receipt"])
        value["_scope"]["destination"]=uid(99)
        row["Receipt"]=json.dumps(value)
        with self.assertRaises(SystemExit):
            verify_successor_journal(*a)

    def test_wrong_durable_quantity(self):
        a=fixture("tenant-a",1)
        row=a[0]["successorCommands"][1]
        value=json.loads(row["Receipt"])
        value["quantity"]=2
        row["Receipt"]=json.dumps(value)
        with self.assertRaises(SystemExit):
            verify_successor_journal(*a)

    def test_replay_body_drift(self):
        a=fixture("tenant-a",1)
        a[2]["recoveries"][0]["response"]=dict(outcome="APPLIED",quantity=99)
        with self.assertRaises(SystemExit):
            verify_successor_journal(*a)


class BoundaryReplayTests(unittest.TestCase):
    def fixture(self, close=False):
        phase = "day1-close" if close else "day1-settle"
        path = "/close" if close else "/unload"
        role = "OPS" if close else "RECEIVER"
        request = dict(commandId=uid(1))
        response = dict(closureId=uid(2)) if close else dict(sourceId=uid(2), replayed=False)
        replayed = response.copy() if close else dict(response,replayed=True)
        original = dict(path=path, request=request,response=response,httpStatus=200)
        replay = dict(path=path,kind="replay",role=role,request=request,response=replayed,httpStatus=200)
        state = [dict(tenant=t, table=n, rows=1, sha256="a"*64) for t in TENANTS for n in sorted(REPLAY_TABLES)]
        proof = dict(tenant="tenant-a",phase=phase,role=role,path=path,request=request,
                     response=replayed.copy(),httpStatus=200,before=state,after=copy.deepcopy(state))
        return dict(phase=phase,replayProof=proof),dict(tenant="tenant-a",calls=[original],recoveries=[replay]),False

    def test_both_boundary_replay_types(self):
        verify_boundary_replay(*self.fixture())
        verify_boundary_replay(*self.fixture(close=True))

    def test_missing_browser_replay(self):
        p,b,m = self.fixture()
        b["recoveries"] = []
        with self.assertRaises(SystemExit):
            verify_boundary_replay(p,b,m)

    def test_wrong_replay_outcome(self):
        p,b,m = self.fixture(close=True)
        b["recoveries"][0]["response"] = dict(closureId=uid(99))
        with self.assertRaises(SystemExit):
            verify_boundary_replay(p,b,m)

    def test_independent_replay_sql_changed(self):
        p,b,m = self.fixture()
        p["replayProof"]["after"][0]["rows"] += 1
        with self.assertRaises(SystemExit):
            verify_boundary_replay(p,b,m)

    def test_independent_replay_wrong_request(self):
        p,b,m = self.fixture()
        p["replayProof"]["request"] = dict(commandId=uid(99))
        with self.assertRaises(SystemExit):
            verify_boundary_replay(p,b,m)


class LiveRevocationTests(unittest.TestCase):
    def fixture(self):
        state = [dict(tenant=t,table=n,rows=0,sha256="a"*64) for t in TENANTS for n in sorted(TRANSFER_TABLES)]
        body = dict(commandId=uid(2))
        b = dict(tenant="tenant-b",calls=[dict(path="/finance/reconcile",request=body)])
        proof = dict(tenant="tenant-b",phase="day2-close",actor="app03-d4-reconciler",
                     role="reconciler",path="/finance/reconcile",request=body,revoked=1,restored=1,denied=403,
                     before=state,after=copy.deepcopy(state),sqlBefore={"rows":[]},sqlAfter={"rows":[]})
        return dict(phase="day2-close",liveRevocations=[proof]),b

    def test_live_revocation(self):
        verify_downstream_roles(*self.fixture())

    def test_live_revocation_not_restored(self):
        p,b=self.fixture()
        p["liveRevocations"][0]["restored"]=0
        with self.assertRaises(SystemExit):
            verify_downstream_roles(p,b)

    def test_live_revocation_wrong_outcome(self):
        p,b=self.fixture()
        p["liveRevocations"][0]["denied"]=200
        with self.assertRaises(SystemExit):
            verify_downstream_roles(p,b)

    def test_live_revocation_peer_effect(self):
        p,b=self.fixture()
        p["liveRevocations"][0]["after"][0]["rows"]=1
        with self.assertRaises(SystemExit):
            verify_downstream_roles(p,b)

    def test_missing_transfer_proof_on_successor(self):
        with self.assertRaises(TypeError):
            verify_transfer_proof(dict(phase="day2-deliver",transferProof=None),
                                  dict(calls=[dict(path="/transfer-held",request={})]))
