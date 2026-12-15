"""Synthetic raw verifier regressions; not runtime evidence."""
import copy
import json
import sys
import unittest
from pathlib import Path
from uuid import UUID

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_b01e3_w3d_positive import verify_successor_journal, verify_boundary_replay, REPLAY_TABLES, TENANTS, verify_downstream_roles, verify_transfer_proof, TRANSFER_TABLES


from verify_b01e3_w3b import verify_process_instances


class ProcessIdentityTests(unittest.TestCase):
    def fixture(self):
        processes = [
            dict(apiPid=12,vitePid=13,apiStartUtcTicks=100,viteStartUtcTicks=110),
            dict(apiPid=14,vitePid=13,apiStartUtcTicks=200,viteStartUtcTicks=210),
        ]
        stops = [dict(p, apiExited=True,viteExited=True,
                      apiExitUtcTicks=p["apiStartUtcTicks"]+40,
                      viteExitUtcTicks=p["viteStartUtcTicks"]+40) for p in processes]
        return processes,stops

    def test_pid_reuse_after_real_exit(self):
        verify_process_instances(*self.fixture())

    def test_different_pid_is_not_enough(self):
        p,s=self.fixture()
        p[1]["apiStartUtcTicks"]=s[1]["apiStartUtcTicks"]=120
        with self.assertRaises(SystemExit):
            verify_process_instances(p,s)

    def test_wrong_instance_stop_and_missing_exit(self):
        for changes in (dict(viteStartUtcTicks=111),dict(viteExited=False),
                        dict(viteExitUtcTicks=99)):
            p,s=self.fixture()
            s[0].update(changes)
            with self.assertRaises(SystemExit):
                verify_process_instances(p,s)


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
        with self.assertRaises(SystemExit):
            verify_transfer_proof(dict(phase="day2-deliver",transferProof=None),{})


class TransferFaultRaceTests(unittest.TestCase):
    def fixture(self, tenant="tenant-a"):
        import hashlib
        trip, destination, line, right, child, command, binding, lot_id=map(uid,range(100,108))
        req=dict(commandId=command,destinationTripId=destination,originalRightId=right)
        response=dict(successorRightId=child,bindingId=binding,quantity=3,returned=3,neverLoaded=0)
        race=dict(path="/transfer-held",request=req,receipts=[dict(httpStatus=200,response=response)]*2)
        before=[dict(tenant=t,table=n,rows=0,sha256="a"*64) for t in TENANTS for n in sorted(TRANSFER_TABLES)]
        committed=copy.deepcopy(before)
        for row in committed:
            if row["tenant"]==tenant and row["table"] in {"App05ASuccessorCommand","App05AHeldTransfer","App05AHeldTransferLot"}:
                row.update(rows=1,sha256="b"*64)
        sql={key:[] for key in ("confirm","closure","deliveries","ledger","pool","balances","rights","binding","transfer","transferLots","execution")}
        sql["successorCommands"]=[dict(CommandId=uid(10))]
        after=copy.deepcopy(sql)
        after["successorCommands"].append(dict(CommandId=command))
        after["transfer"]=[dict(OriginalRightId=right,SuccessorRightId=child,Returned=3,NeverLoaded=0)]
        after["transferLots"]=[dict(OriginalRightId=right,SuccessorRightId=child,LotId=lot_id,Returned=3,NeverLoaded=0)]
        proof=dict(tenant=tenant,actor="app05-tenant-ops",origin=trip,destination=destination,path="/transfer-held",
                   request=req,faultStatus=500,expectedFaultSqlNumber=51926,
                   faultWitness=dict(kind="OWNED_SQL_SEQUENCE_TRIGGER_V1",runId="a"*32,tenant=tenant,
                       actor="app05-tenant-ops",commandId=command,sequence="dbo.W3DTransferFault_"+UUID(command).hex,
                       trigger="dbo.TR_W3DTransferFault_"+UUID(command).hex,triggerPresent=1,
                       beforeValue=None,afterValue=1,removed=True),
                   before=before,rolledBack=copy.deepcopy(before),
                   sqlBefore=sql,sqlRollback=copy.deepcopy(sql),
                   gate="APP02:EVENT:"+hashlib.sha256((tenant+"\x00APP05:app05-tenant-ops\x00"+UUID(command).hex).encode()).hexdigest().upper(),
                   holderSpid=64,waiters=[65,66],race=race,committed=committed,sqlCommitted=after,
                   revoked=1,restored=1,denied=403,afterRevoked=copy.deepcopy(committed),sqlAfterRevoked=copy.deepcopy(after))
        browser=dict(runId="a"*32,tenant=tenant,trip=trip,nextTrip=destination,aLine=line,aRight=right,
                     calls=[dict(path="/transfer-held",request=req,response=response)],
                     extras=dict(transferRace=copy.deepcopy(race),transferLostAckRecovered=True,
                                 transferHistory=[dict(kind="A_TRANSFER_HELD",status="APPLIED",
                                                       tripId=trip,sourceId=line,commandId=command)]))
        return dict(phase="day2-deliver",transferProof=proof,after=copy.deepcopy(after)),browser

    def test_two_tenant_directed_race(self):
        verify_transfer_proof(*self.fixture())
        verify_transfer_proof(*self.fixture("tenant-b"))

    def test_http_500_alone_is_not_fault_evidence(self):
        p,b=self.fixture()
        del p["transferProof"]["faultWitness"]
        with self.assertRaises(SystemExit):
            verify_transfer_proof(p,b)

    def test_missing_or_wrong_trigger_observation(self):
        for key, value in (("afterValue", None), ("afterValue", 2), ("afterValue", True),
                           ("beforeValue", 1), ("triggerPresent", 0), ("removed", False),
                           ("commandId", uid(999)), ("tenant", "tenant-b"), ("runId", "b"*32),
                           ("sequence", "dbo.other"), ("trigger", "dbo.other"), ("actor", "other")):
            with self.subTest(key=key, value=value):
                p,b=self.fixture()
                p["transferProof"]["faultWitness"][key]=value
                with self.assertRaises(SystemExit):
                    verify_transfer_proof(p,b)
        p,b=self.fixture()
        del p["transferProof"]["faultWitness"]["beforeValue"]
        with self.assertRaises(SystemExit):
            verify_transfer_proof(p,b)

    def test_no_rollback_proof(self):
        p,b=self.fixture()
        p["transferProof"]["rolledBack"][0]["rows"]=1
        with self.assertRaises(SystemExit):
            verify_transfer_proof(p,b)

    def test_same_waiter_cannot_substitute(self):
        p,b=self.fixture()
        p["transferProof"]["waiters"]=[65,65]
        with self.assertRaises(SystemExit):
            verify_transfer_proof(p,b)

    def test_extra_transfer_effect(self):
        p,b=self.fixture()
        for row in p["transferProof"]["committed"]:
            if row["tenant"]=="tenant-a" and row["table"]=="App05AHeldTransfer":
                row["rows"]=2
        with self.assertRaises(SystemExit):
            verify_transfer_proof(p,b)

    def test_lost_ack_not_recovered(self):
        p,b=self.fixture()
        b["extras"]["transferLostAckRecovered"]=False
        with self.assertRaises(SystemExit):
            verify_transfer_proof(p,b)
