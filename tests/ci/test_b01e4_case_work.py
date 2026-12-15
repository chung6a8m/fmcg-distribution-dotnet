"""Synthetic mutation tests for the independent CASE candidate receipt gate."""
import copy
from pathlib import Path
import sys
import unittest
import uuid
sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"tools"))
import verify_b01e4_case_work as gate
import json

def example(mode="CashOnlyB",tenant="tenant-a"):
    uid=lambda:str(uuid.uuid4())
    trip,case=uid(),uid()
    def flagset(names): return dict.fromkeys(names.split(),True)
    h=[];t=uuid.UUID(trip).hex
    for kind,actor,reason,evidence in (
        ("REPORT","w3c-assignee","Independent investigation evidence","W3C-investigation"),
        ("PROPOSE_RECOUNT","trial-case-maker-"+t,"Candidate independent recount proposal","E4-candidate-proposal"),
        ("APPROVE_RECOUNT","trial-case-checker-"+t,"Candidate independent recount approval","E4-candidate-approval")):
        h.append(dict(actionId=uid(),commandId=uid(),actorId=actor,kind=kind,parentId=h[-1]["actionId"] if h else None,
            reason=reason,evidenceRef=evidence,recordedAt="2026-11-23T01:00:00+00:00"))
    def outcome(i,kind):
        if kind is None:return None
        v=dict(status="APPLIED",code=h[i]["kind"],commandId=h[i]["commandId"],caseId=case,actionId=h[i]["actionId"],replayed=kind=="replay")
        if kind=="conflict":v.update(status="CONFLICT",code="COMMAND_PAYLOAD_CONFLICT",actionId=None,replayed=False)
        return v
    financial=json.dumps(gate.FINANCIAL)
    sql=[dict(x,eventNo=i+1,payloadHash=gate.payload_hash(x,case,trip)) for i,x in enumerate(h)]
    original=[dict(tenant=tenant,caseId=case,tripId=trip,offerId=uid(),sourceKind="CASH_HANDOVER_DISCREPANCY",
        assignee="w3c-assignee",countedBy="b01b-cashier",evidenceRef="W3C-count-proof",offeredAmount=40000,
        countedAmount=0 if tenant=="tenant-a" else 41000,postingLines=0,acceptances=0,recounts=0,
        recordedAt="2026-11-23T01:00:00+00:00",dueAt="2026-11-25T01:00:00+00:00")]
    cps=[dict(stage=stage,financial=financial,actions=copy.deepcopy(sql[:n]),original=copy.deepcopy(original),
        result=outcome(i,k)) for stage,n,i,k in gate.STAGES]
    w=dict(stage="work",caseId=case,trip=trip,reportId=h[0]["actionId"],proposed=outcome(1,"new"),approved=outcome(2,"new"),
        history=h,state="RECOUNT_APPROVED_NOT_RECEIVED",**flagset("preparationDenied broadRoleDenied peerDenied wrongRoleDenied wrongTripDenied replayVerified conflictVerified"))
    f=dict(stage="fences",financialBefore=financial,financialAfter=financial,peerBefore="A"*64,peerAfter="A"*64,
        **flagset("makerScopeRevoked checkerRoleRevoked oldDayDenied changedMarkerDenied"))
    return dict(schema="B01E4_CASE_WORK_CANDIDATE_SQL_V2",scope="SERVICE_SQL_CANDIDATE_ONLY",productAdmission="NOT_ADMITTED",
        complete=True,sourceHeadSha="a"*40,workflowSha="b"*40,runId="123",attempt="1",fixtureNonce=uuid.uuid4().hex,
        tenant=tenant,mode=mode,steps=[dict(stage="binding",tenant=t,**flagset(
            "valid strippedDenied prepOnlyDenied wrongModeDenied wrongSourceDenied wrongTenantDenied")) for t in gate.TENANTS]+[w,f],
        checkpoints=cps)

class CaseWorkGateTests(unittest.TestCase):
    def check(self,r): return gate.verify(r,"a"*40,"b"*40,"123","1")
    def test_positive(self):
        rows=[example(m,t) for m in gate.MODES for t in gate.TENANTS]
        gate.verify_all(rows,"a"*40,"b"*40,"123","1")
    def test_mutants(self):
        mutations=[
            lambda r:r.update(schema="B01E4_CASE_WORK_CANDIDATE_SQL_V1"),
            lambda r:r.update(sourceHeadSha="c"*40),
            lambda r:r.update(complete=False),
            lambda r:r["checkpoints"].pop(),
            lambda r:r["checkpoints"][3].update(financial="{}"),
            lambda r:r["checkpoints"][5]["result"].update(code="OTHER"),
            lambda r:r["checkpoints"][4]["result"].update(replayed=False),
            lambda r:r["checkpoints"][1]["original"][0].update(acceptances=1),
            lambda r:r["checkpoints"][2]["actions"][1].update(payloadHash="F"*64),
            lambda r:r["checkpoints"][-1]["actions"][1].update(parentId=None),
            lambda r:r["steps"][2]["history"][2].update(actorId="wrong"),
            lambda r:r["steps"][3].update(peerAfter="C"*64),
            lambda r:r["steps"][3].update(checkerRoleRevoked=False),
            lambda r:r["checkpoints"][11]["actions"].pop(),
        ]
        for mutate in mutations:
            with self.subTest(mutation=mutate):
                row=example();mutate(row)
                with self.assertRaises((ValueError,KeyError,TypeError)):self.check(row)
    def test_duplicate_scope(self):
        rows=[example(m,t) for m in gate.MODES for t in gate.TENANTS]
        rows[-1]=copy.deepcopy(rows[0])
        with self.assertRaises(ValueError):gate.verify_all(rows,"a"*40,"b"*40,"123","1")
