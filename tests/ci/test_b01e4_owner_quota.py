"""Verifier-only fixtures: no claim of actual SQL execution."""
import copy
import sys
from pathlib import Path
import unittest
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
import verify_b01e4_owner_quota as gate


class B01E4QuotaVerifierTests(unittest.TestCase):
    def setUp(self):
        g = lambda n: str(uuid.UUID(int=n))
        commands = [
            dict(commandId=g(1), tripId=g(3), warehouseId=g(5), skuId=g(6),
                 quantity=5, status="APPLIED", sourceId=g(7), outcomeCode="B_QUOTA_GRANTED"),
            dict(commandId=g(2), tripId=g(4), warehouseId=g(5), skuId=g(6),
                 quantity=5, status="REJECTED", sourceId=None, reasonCode="B01B_QUOTA_NOT_ELIGIBLE"),
        ]
        rows = [
            dict(commandId=uuid.UUID(g(1)).hex, status="APPLIED", sourceId=g(7),
                 rightId=g(8), tripId=g(3), granted=5),
            dict(commandId=uuid.UUID(g(2)).hex, status="REJECTED", sourceId=None,
                 rightId=None, tripId=None, granted=None),
        ]
        hold = dict(rightId=g(9), lotId=g(10), code="EARLY", quantity=3)
        negatives=[]
        specs=[
            ("zero","before-race","REJECTED","QUANTITY_INVALID"),
            ("fractional","before-race","REJECTED","B01B_QUOTA_NOT_ELIGIBLE"),
            ("excess-free","before-race","REJECTED","B01B_QUOTA_NOT_ELIGIBLE"),
            ("unknown-sku","before-race","REJECTED","B01B_QUOTA_NOT_ELIGIBLE"),
            ("old-day","before-race","REJECTED","APP03_B_TRIP_DAY_CLOSED"),
            ("wrong-role","before-race","DENIED","AUTHORIZATION_DENIED"),
            ("unassigned-trip","before-race","DENIED","AUTHORIZATION_DENIED"),
            ("stale-warehouse-held","after-race","REJECTED","C3_STALE_WAREHOUSE_HELD"),
            ("missing-opening","after-race","REJECTED","PHYSICAL_OPENING_REQUIRED"),
            ("unconfirmed-opening","after-race","REJECTED","B01B_VEHICLE_CONFIRMATION_REQUIRED"),
        ]
        for i,(label,phase,status,reason) in enumerate(specs):
            expected=gate.BEFORE if phase=="before-race" else gate.WINNER
            negatives.append(dict(label=label,phase=phase,status=status,reason=reason,expectedReason=reason,commandId=g(20+i),
                                  observedTrip=g(3),sourceId=None,sourceCount=0,before=list(expected),after=list(expected)))
        self.receipt = dict(schema="B01E4_ORDINARY_QUOTA_COMPETITION_V1",
            scope="SERVICE_SQL_QUALIFICATION_ONLY", complete=True, sourceHeadSha="a"*40,
            workflowSha="b"*40, runId="1", attempt="2", tenant="tenant-a",
            fixtureNonce="c"*32, columns=copy.deepcopy(gate.COLUMNS),
            observations=[
                dict(stage="before", index=0, tripId=g(3), actual=list(gate.BEFORE)),
                dict(stage="before", index=1, tripId=g(4), actual=list(gate.BEFORE)),
                dict(stage="outcomes", commands=commands),
                dict(stage="after", index=0, tripId=g(3), actual=list(gate.WINNER)),
                dict(stage="after", index=1, tripId=g(4), actual=list(gate.LOSER)),
                dict(stage="journal", rows=rows),
                dict(stage="preservation", aSource=g(11), aBefore=copy.deepcopy(hold),
                     aAfter=copy.deepcopy(hold), lookupSource=g(7), replaySource=g(7),
                     replayed=True, conflict="CONFLICT", beforeReplay="D"*64,
                     afterReplay="D"*64, peerBefore="E"*64, peerAfter="E"*64),
                dict(stage="negatives",rows=negatives),
                self.cross_fixture(g,hold),
                dict(stage="eligibility",rows=self.eligibility_fixture(g,"tenant-a",gate.PAIR_NEGATIVES)),
            ])

    @staticmethod
    def eligibility_fixture(g,tenant,specs):
        rows=[]
        for i,(stage,(quantity,expected)) in enumerate(specs.items()):
            rows.append(dict(stage=stage,tenant=tenant,commandId=g(200+i),
                tripId=g(210+i if "full-expiry" in specs else 210),warehouseId=g(215),skuId=g(216),
                quantity=quantity,status="REJECTED",reasonCode="B01B_QUOTA_NOT_ELIGIBLE",sourceId=None,
                sourceCount=0,before=list(expected),after=list(expected),beforeDigest="A"*64,afterDigest="A"*64,
                peerBefore="E"*64,peerAfter="E"*64))
        return rows

    def test_fixture_eligibility(self):
        g=lambda n:str(uuid.UUID(int=n))
        for fixture,expected in (("qa",36),("expiry",28)):
            receipt=dict(schema="B01E4_ORDINARY_EXISTING_FIXTURE_NEGATIVES_V1",
                scope="SERVICE_SQL_QUALIFICATION_ONLY",complete=True,fixture=fixture,tenant="tenant-b",
                fixtureNonce="f"*32,sourceHeadSha="a"*40,workflowSha="b"*40,runId="1",attempt="2",
                proofs=self.eligibility_fixture(g,"tenant-b",gate.FIXTURE_NEGATIVES[fixture]))
            self.assertEqual(expected,gate.verify_fixture_eligibility(receipt,"a"*40,"b"*40,"1","2"))
            receipt["proofs"][0]["sourceCount"]=1
            with self.assertRaises(ValueError):
                gate.verify_fixture_eligibility(receipt,"a"*40,"b"*40,"1","2")

    @staticmethod
    def cross_fixture(g,hold,a_wins=True):
        ah=5 if a_wins else 3
        rows=[
            dict(stage="reserve-vs-quota",raceTrip=g(90),raceVehicle=g(91),warehouse=g(5),sku=g(6),quantity=2,
                 reserveCommandId=g(92),quotaCommandId=g(93),winningSource=g(94),
                 aResult=dict(status="APPLIED" if a_wins else "REJECTED",sourceId=g(94) if a_wins else None),
                 bResult=dict(status="REJECTED" if a_wins else "APPLIED",sourceId=None if a_wins else g(94)),
                 sourceCounts=[1,0] if a_wins else [0,1],holds=[dict(rightId=g(95),lotId=g(96),code="LATE",quantity=2)],
                 before=[10,120000,None,None,10,8,2,3,0,0,0,0,0,0,0,0,0,0,0,0],
                 after=[10,120000,None,None,10,10,0,ah,0 if a_wins else 2,0,0 if a_wins else 2,0,0,0,0,0,0,0,0,0]),
            dict(stage="load-vs-receipt",trip=g(3),vehicle=g(97),right=g(8),loadCommandId=g(98),
                 receiptCommandId=g(99),loadSource=g(100),receiptSource=g(101),receiptCode="APPLIED",
                 loadResult=dict(status="APPLIED",sourceId=g(100)),receiptQuantity=2,receiptCost=24000,
                 before=[10,120000,0,0,10,10,0,ah,5,1,4,0,0,0,0,0,0,0,0,0],
                 after=[10,120000,2,24000,10,8,2,ah,5,1,4,1,1,0,0,0,0,0,0,0]),
        ]
        for i,stage in enumerate(("load-first","D3-first")):
            q=2 if i==0 else 0
            n=110+i*12
            rows.append(dict(stage=stage,exitTrip=g(n),exitVehicle=g(n+1),exitRight=g(n+2),
                grantCommandId=g(n+3),grantSource=g(n+4),loadCommandId=g(n+5),
                unloadCommandId=uuid.UUID(g(n+6)).hex,returnSource=g(n+7),replaySource=g(n+7),
                unloadResult=dict(status="APPLIED",sourceId=g(n+7)),replayed=True,beforeReplay="A"*64,afterReplay="A"*64,
                exitLoadResult=dict(status="APPLIED" if q else "REJECTED",
                    sourceId=g(n+8) if q else None,reasonCode=None if q else "TRIP_NOT_PREPARED"),
                lotFacts=dict(held=2,loaded=q,returned=q),
                before=[10,120000,0,0,10,10,0,ah,2,0,0,0,0,0,0,0,0,0,0,0],
                after=[10,120000,0,0,10,8,2,ah,2,0,0,0,0,0,0,2,2-q,0,0,0]))
        rows.append(dict(stage="preservation",aBefore=hold.copy(),aAfter=hold.copy(),peerBefore="E"*64,peerAfter="E"*64))
        waits=[]
        for i,stage in enumerate(("E4-A-reserve-vs-B-quota","E4-B-load-vs-receipt","E4-load-first-B-load-vs-D3","E4-D3-first-B-load-vs-D3")):
            direct=2 if i<2 else 1
            ws=[dict(kind="APPLICATION_GATE",sessionId=61,blockedBySpid=60,requestStatus="WAIT",
                     requestMode="X",resourceDescription="APP03:GR:WRITE:tenant-a")]
            ws.append(dict(ws[0],sessionId=62) if direct==2 else
                dict(kind="WAREHOUSE_ROLE_KEY",sessionId=62,blockedBySpid=61,requestStatus="WAIT",requestMode="U"))
            waits.append(dict(stage=stage,gate="APP03:GR:WRITE:tenant-a",holderSpid=60,expectedWaiters=2,
                expectedDirectGateWaiters=direct,releasedBy="ROLLBACK",waiters=ws))
        return dict(stage="cross-operations",rows=rows,waits=waits)

    def test_cross_b_wins(self):
        self.receipt["observations"][8]=self.cross_fixture(
            lambda n:str(uuid.UUID(int=n)),self.receipt["observations"][6]["aBefore"],False)
        self.assertEqual(80,self.verify())

    def verify(self):
        return gate.verify(self.receipt, "a"*40, "b"*40, "1", "2")

    def test_literal_matrix(self):
        self.assertEqual(80, self.verify())

    def test_fail_closed_mutations(self):
        mutations = [
            lambda x: x.update(complete=False),
            lambda x: x.update(sourceHeadSha="c"*40),
            lambda x: x.update(attempt="3"),
            lambda x: x["observations"].pop(),
            lambda x: x["observations"][0].update(index=1),
            lambda x: x["observations"][2]["commands"][1].update(
                tripId=x["observations"][2]["commands"][0]["tripId"]),
            lambda x: x["observations"][2]["commands"][1].update(
                commandId=x["observations"][2]["commands"][0]["commandId"]),
            lambda x: x["observations"][2]["commands"][1].update(quantity=True),
            lambda x: x["observations"][3]["actual"].__setitem__(6, 0),
            lambda x: x["observations"][3]["actual"].__setitem__(9, 3),
            lambda x: x["observations"][4]["actual"].__setitem__(19, 1),
            lambda x: x["observations"][4]["actual"].__setitem__(2, 0),
            lambda x: x["observations"][5]["rows"][1].update(rightId=str(uuid.UUID(int=99))),
            lambda x: x["observations"][5]["rows"][0].update(granted=6),
            lambda x: x["observations"][6]["aAfter"].update(quantity=2),
            lambda x: x["observations"][6].update(replayed=False),
            lambda x: x["observations"][6].update(peerAfter="F"*64),
            lambda x: x["observations"][6].update(afterReplay="F"*64),
            lambda x: x["observations"][7]["rows"].pop(),
            lambda x: x["observations"][7]["rows"][0].update(sourceCount=1),
            lambda x: x["observations"][7]["rows"][1].update(reason="WRONG"),
            lambda x: x["observations"][7]["rows"][2]["after"].__setitem__(5,99),
            lambda x: x["observations"][8]["waits"][2]["waiters"][1].update(blockedBySpid=60),
            lambda x: x["observations"][8]["waits"].pop(),
            lambda x: x["observations"][8]["rows"][0].update(sourceCounts=[1,1]),
            lambda x: x["observations"][8]["rows"][1]["after"].__setitem__(2,0),
            lambda x: x["observations"][8]["rows"][3]["lotFacts"].update(loaded=2),
            lambda x: x["observations"][8]["rows"][4].update(peerAfter="F"*64),
            lambda x: x["observations"][9]["rows"][1]["before"].__setitem__(4,0),
            lambda x: x["observations"][9]["rows"][2].update(afterDigest="F"*64),
            lambda x: x["observations"][9]["rows"][2].update(reasonCode="WRONG"),
            lambda x: x["observations"][9]["rows"].pop(),
        ]
        original=copy.deepcopy(self.receipt)
        for i, mutate in enumerate(mutations):
            with self.subTest(i=i):
                self.receipt=copy.deepcopy(original)
                mutate(self.receipt)
                with self.assertRaises(ValueError):
                    self.verify()


if __name__ == "__main__":
    unittest.main()
