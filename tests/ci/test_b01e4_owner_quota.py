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
            ])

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
