"""Fail-closed mutations of synthetic receipt shape; no SQL execution claim."""
import copy
from decimal import Decimal
from pathlib import Path
import sys
import unittest
import uuid

sys.path.insert(0,str(Path(__file__).resolve().parents[2]/"tools"))
import verify_b01e4_sale_safety as gate


def example():
    def uid(): return str(uuid.uuid4())
    def ident(): return uuid.uuid4().hex
    def out(status,code,reason=None,source=None,replayed=False):
        return dict(status=status,outcomeCode=code,reasonCode=reason,sourceId=source,replayed=replayed)
    def j(status,code,reason,trip,source=None):
        return dict(status=status,outcomeCode=code,reasonCode=reason,tripId=trip,sourceId=source)
    original=dict(producerId="b01b-sales",commandId=ident(),sourceNumber="S-"+ident(),
        tripId=uid(),customerId=uid(),shipToSnapshotId=uid(),selectionId=uid(),outletId=None,
        tripManifestLineId=uid(),skuId=uid(),baseQuantity=2,countedCashAmount=40000,currency="VND",counted=True)
    scope=dict(original=original,**{k:uid() for k in
        ("alternate","altSelection","altShipTo","right","otherTrip","otherShipTo","otherSelection")})
    alt=dict(customerId=scope["alternate"],selectionId=scope["altSelection"],shipToSnapshotId=scope["altShipTo"])
    changes={"missing-price":alt,"non-b-price":alt,"wrong-customer":dict(customerId=scope["alternate"]),
        "uncounted":dict(counted=False),"mixed-currency":dict(currency="USD"),"short-cash":dict(countedCashAmount=39999),
        "over-cash":dict(countedCashAmount=40001),"wrong-shipto":dict(shipToSnapshotId=uid()),"wrong-selection":dict(selectionId=uid()),
        "other-trip-address":dict(shipToSnapshotId=scope["otherShipTo"],selectionId=scope["otherSelection"]),
        "missing-manifest":dict(tripManifestLineId=uid()),"right-as-manifest":dict(tripManifestLineId=scope["right"]),
        "foreign-trip-manifest":dict(tripId=scope["otherTrip"],shipToSnapshotId=scope["otherShipTo"],selectionId=scope["otherSelection"]),
        "excess-quota":dict(baseQuantity=5,countedCashAmount=100000),"fractional":dict(baseQuantity=Decimal("0.5"),countedCashAmount=10000)}
    negatives=[]; n=4
    for label,reason in gate.LABELS.items():
        inp=dict(original,commandId=ident(),sourceNumber="S-"+ident());inp.update(changes.get(label,{}))
        legacy=label=="legacy-reference";code="REJECTED" if legacy else "B01E3_W3A_REJECTED"
        negatives.append(dict(label=label,input=inp,atUtc=gate.EXPIRY if label=="expired-price" else gate.START,
            priceFacts={"missing-price":[0,0,0],"non-b-price":[1,0,0],"expired-price":[2,1,0]}.get(label,[2,1,1]),
            outcome=out("REJECTED",code,reason),lookup=None if legacy else out("REJECTED",code,reason,replayed=True),
            replay=out("REJECTED",code,reason,replayed=True),journal=j("REJECTED",code,reason,inp["tripId"]),
            before=gate.LOADED.copy(),after=gate.LOADED.copy(),beforeCounts=[n,n-1],afterCounts=[n+1,n],
            beforeDigest="A"*64,afterDigest="A"*64,peerBefore="B"*64,peerAfter="B"*64,legacy=legacy));n+=1
    faults=[dict(label=label,table=table,commandId=original["commandId"],observedError=error,
        triggerRemoved=True,lookupMissing=True,journalMissing=True,before=gate.LOADED.copy(),after=gate.LOADED.copy(),
        beforeCounts=[n,n-1],afterCounts=[n,n-1],fullBefore="A"*64,fullAfter="A"*64,
        effectBefore="A"*64,effectAfter="A"*64,peerBefore="B"*64,peerAfter="B"*64)
        for label,table,error in (("writer-count","VerifiedCashEvidence",51998),("receipt-allocation","ReceiptAllocation",51999))]
    source=uid();code="B01E3_W3A_POSTED"
    recovery=dict(commandId=original["commandId"],source=source,committed=out("APPLIED",code,source=source),
        lookup=out("APPLIED",code,source=source,replayed=True),replay=out("APPLIED",code,source=source,replayed=True),
        conflict=out("CONFLICT","CONFLICT","IDEMPOTENCY_PAYLOAD_MISMATCH"),journal=j("APPLIED",code,None,original["tripId"],source),
        before=gate.LOADED.copy(),after=gate.SOLD.copy(),countsBefore=[n,n-1],countsAfter=[n+1,n],
        beforeRecovery="C"*64,afterRecovery="C"*64,lookupDenied=True,replayDenied=True,revokedBefore="D"*64,revokedAfter="D"*64,
        peerBefore="B"*64,peerAfter="B"*64)
    checkpoints=[dict(stage=stage,fullDigest="D"*64 if stage.startswith("revoked") else "C"*64,
        effectDigest="E"*64,counts=[n+1,n]) for stage in
        ("posted","lookup","replay","conflict","revoked","revoked-lookup","revoked-replay","restored")]
    return dict(schema="B01E4_ORDINARY_SALE_SAFETY_V1",scopeKind="SERVICE_SQL_QUALIFICATION_ONLY",complete=True,
        sourceHeadSha="a"*40,workflowSha="b"*40,runId="123",attempt="1",fixtureNonce=ident(),tenant="tenant-a",
        columns=gate.COLUMNS.copy(),scope=scope,negatives=negatives,faults=faults,recovery=recovery,
        recoveryCheckpoints=checkpoints)


class SaleSafetyGateTests(unittest.TestCase):
    def verify(self,x): return gate.verify(x,"a"*40,"b"*40,"123","1")

    def test_complete(self):
        a,b,ids=self.verify(example())
        self.assertEqual((a,b,len(ids)),(720,51,18))

    def test_mutations(self):
        mutations=[
            lambda r:r.update(complete=False), lambda r:r.update(workflowSha="c"*40),
            lambda r:r["negatives"].pop(),
            lambda r:r["negatives"][0]["priceFacts"].__setitem__(1,1),
            lambda r:r["negatives"][2]["input"].update(customerId=r["scope"]["original"]["customerId"]),
            lambda r:r["negatives"][3].update(atUtc=gate.START),
            lambda r:r["negatives"][4]["outcome"].update(sourceId=str(uuid.uuid4())),
            lambda r:r["negatives"][5]["after"].__setitem__(3,0),
            lambda r:r["negatives"][6]["journal"].update(reasonCode="OTHER"),
            lambda r:r["negatives"][7].update(afterCounts=[0,0]),
            lambda r:r["negatives"][8].update(peerAfter="F"*64),
            lambda r:r["negatives"][9]["replay"].update(replayed=False),
            lambda r:r["negatives"][10]["lookup"].update(outcomeCode="REJECTED"),
            lambda r:r["negatives"][11]["input"].update(tripManifestLineId=r["scope"]["right"]),
            lambda r:r["negatives"][16].update(lookup=r["negatives"][0]["lookup"]),
            lambda r:r["faults"][0].update(observedError=51999),
            lambda r:r["faults"][1].update(journalMissing=False),
            lambda r:r["faults"][0].update(triggerRemoved=False),
            lambda r:r["faults"][1].update(fullAfter="E"*64),
            lambda r:r["recovery"]["after"].__setitem__(11,1),
            lambda r:r["recovery"]["lookup"].update(sourceId=str(uuid.uuid4())),
            lambda r:r["recovery"].update(replayDenied=False),
            lambda r:r["recovery"].update(afterRecovery="E"*64),
            lambda r:r["recovery"]["conflict"].update(status="APPLIED"),
            lambda r:r["recovery"]["conflict"].update(outcomeCode="REJECTED"),
            lambda r:r["recovery"]["conflict"].update(reasonCode="OTHER"),
            lambda r:r["recovery"]["conflict"].update(replayed=True),
            lambda r:r.pop("recoveryCheckpoints"),
            lambda r:r["recoveryCheckpoints"].pop(1),
            lambda r:r["recoveryCheckpoints"][2].update(stage="lookup"),
            lambda r:r["recoveryCheckpoints"][1].update(fullDigest="F"*64),
            lambda r:r["recoveryCheckpoints"][2].update(effectDigest="F"*64),
            lambda r:r["recoveryCheckpoints"][5].update(counts=[0,0]),
            lambda r:r["recoveryCheckpoints"][6].update(fullDigest="F"*64),
            lambda r:r["recoveryCheckpoints"][7].update(effectDigest="F"*64),
        ]
        for i,mutate in enumerate(mutations):
            with self.subTest(i=i):
                row=copy.deepcopy(example());mutate(row)
                with self.assertRaises((ValueError,KeyError,TypeError)):
                    self.verify(row)


if __name__=="__main__":
    unittest.main()
