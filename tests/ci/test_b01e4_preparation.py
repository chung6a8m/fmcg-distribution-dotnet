"""Synthetic raw verifier mutations; not a LocalDB run."""
import copy
import json
from pathlib import Path
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
import verify_b01e4_preparation as gate


class PreparationGateTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.folder = Path(self.temp.name) / "CashOnlyB" / ("a" * 32)
        self.folder.mkdir(parents=True)
        self.source = "b" * 40
        self.head = "c" * 40
        dbs = [dict(name=f"Fmcg_App00_{self.folder.name}_{t[-1].upper()}",
                    databaseId=i+1, createdAt="2026-11-23T02:00:00",
                    runId=self.folder.name, tenantId=t, createdSource=self.source, mode="CashOnlyB")
               for i, t in enumerate(gate.TENANTS)]
        facts = [dict(tenant=t, table=table, rows=0, sha256="D"*64)
                 for t in gate.TENANTS for table in sorted(gate.TABLES)]
        denials = [dict(tenant=t, route=route, status=404)
                   for t in gate.TENANTS for route in sorted(gate.ROUTES)]
        proofs = []
        for i, tenant in enumerate(gate.TENANTS):
            trip = f"00000000-0000-0000-0000-{i+1:012x}"
            maker, checker = ("trial-case-" + role + "-" + trip.replace("-", "") for role in ("maker","checker"))
            before = [dict(tenant=t, table=table, rows=0, sha256="D"*64)
                      for t in gate.TENANTS for table in ("App02ActorRoleGrant","App05TripOperator")]
            after = [dict(row, rows=2, sha256="E"*64) if row["tenant"] == tenant else dict(row)
                     for row in before]
            proofs.append(dict(tenant=tenant, tripId=trip,
                grants=[dict(actorId=actor, roleCode=role, isActive=True, changedBy="b01e4-dev-case-provision")
                        for actor,role in ((maker,"cashier_supervisor"),(checker,"case_checker"))],
                scopes=[dict(actorId=actor,tripId=trip,isActive=True) for actor in (maker,checker)],
                before=before,after=after,afterReplay=copy.deepcopy(after),
                revokedRetryDenied=True,revocationPersisted=True))
        self.receipt = dict(schema="B01E4_PREPARATION_LIFECYCLE_V1", mode="CashOnlyB",
            caseProofs=proofs,
            signedCases=[dict(tenant=p["tenant"],tripId=p["tripId"],
                maker=dict(tenantId=p["tenant"],sessionId=self.folder.name,actorId=p["grants"][0]["actorId"],businessDate="2026-11-23",
                           trialCasePreparation=dict(tripId=p["tripId"],roleCode="cashier_supervisor",mode="CashOnlyB",admission="DISABLED"),
                           returnRole=None,**{k:False for k in ("sales","warehouse","cashDiscrepancyWork","ownerBLotWarehouse","ownerBAddressBinding","ownerBCashProposal","ownerBCashChecker")}),
                checker=dict(tenantId=p["tenant"],sessionId=self.folder.name,actorId=p["grants"][1]["actorId"],businessDate="2026-11-23",
                           trialCasePreparation=dict(tripId=p["tripId"],roleCode="case_checker",mode="CashOnlyB",admission="DISABLED"),
                           returnRole=None,**{k:False for k in ("sales","warehouse","cashDiscrepancyWork","ownerBLotWarehouse","ownerBAddressBinding","ownerBCashProposal","ownerBCashChecker")}),
                makerGuards=[401]*4,checkerGuards=[401]*4,peerTripDenied=True,unknownTripDenied=True,
                revokedStatus=403,revokedIssueDenied=True,scopeRevokedStatus=403,scopeRevokedIssueDenied=True,
                scopeRevocationPersisted=True,oldTokenStatuses=[401]*2,oldDayIssueDenied=True)
                for p in proofs],
            runId=self.folder.name, source=self.source, sourceHeadSha=self.head,
            workflowRunId="1", workflowAttempt="2", status="PREPARATION_VERIFIED",
            ownerLotWriteAdmission="DISABLED", physicalOwnerTrial="NOT_VERIFIED",
            removed=True, rejections=sorted(gate.REJECTIONS),
            cutoffProof=dict(before=gate.PHASES[0][1], after=gate.PHASES[1][1],
                             retry=gate.PHASES[1][1], beforeBusiness=copy.deepcopy(facts),
                             afterBusiness=copy.deepcopy(facts)),
            stages=[dict(phase=phase, clockUtc=clock, webOrigin="http://127.0.0.1:12345",
                         apiPid=10+i, vitePid=20+i,apiStartUtcTicks=100+100*i,viteStartUtcTicks=110+100*i,
                         apiExitUtcTicks=140+100*i,viteExitUtcTicks=150+100*i,beforeDatabases=copy.deepcopy(dbs),
                         afterDatabases=copy.deepcopy(dbs), beforeBusiness=copy.deepcopy(facts),
                         afterBusiness=copy.deepcopy(facts), denials=copy.deepcopy(denials),
                         oldCredentialStatuses=[401]*4 if i else [], apiExited=True,
                         viteExited=True, noQualificationCredentials=True)
                    for i, (phase, clock) in enumerate(gate.PHASES)])

    def verify(self):
        def write(path, value):
            path.write_text(json.dumps(value), encoding="utf-8")
        write(self.folder / "preparation-review.json", self.receipt)
        write(self.folder / "case-role-provision.json", self.receipt["caseProofs"])
        write(self.folder / "signed-case-identity.json",self.receipt["signedCases"])
        for stage in self.receipt["stages"]:
            write(self.folder / (stage["phase"] + "-sql.json"), stage)
            write(self.folder / (stage["phase"] + "-denials.json"), stage["denials"])
            facts=[dict(tenant=t,table=table,rows=0,sha256="D"*64) for t in gate.TENANTS for table in
                ("B01E3CashDiscrepancy","B01E3CashDiscrepancyAction","B01E3CashDiscrepancyRecount",
                 "CashHandoverOffer","CashHandoverAcceptance","CashierCountEvidence")]
            write(self.folder/(stage["phase"]+"-case-guard-sql.json"),dict(before=facts,after=facts))
        return gate.verify(self.folder, self.source, self.head, "1", "2")

    def test_valid_fixture(self):
        self.assertEqual(self.folder.name, self.verify())

    def test_fail_closed(self):
        mutations = [
            lambda r: r.update(ownerLotWriteAdmission="ENABLED"),
            lambda r: r.update(physicalOwnerTrial="VERIFIED"),
            lambda r: r.update(removed=False),
            lambda r: r.update(sourceHeadSha="f"*40),
            lambda r: r["rejections"].pop(),
            lambda r: r["stages"].pop(),
            lambda r: r["stages"][1].update(clockUtc=gate.PHASES[0][1]),
            lambda r: r["stages"][1].update(oldCredentialStatuses=[200]*4),
            lambda r: r["stages"][1].update(noQualificationCredentials=False),
            lambda r: r["stages"][1].update(apiStartUtcTicks=r["stages"][0]["apiStartUtcTicks"]),
            lambda r: r["stages"][2]["afterDatabases"][0].update(mode="MixedAB"),
            lambda r: r["stages"][0]["denials"][0].update(status=200),
            lambda r: r["stages"][1]["denials"].pop(),
            lambda r: r["stages"][0]["afterBusiness"][0].update(rows=1),
            lambda r: r["cutoffProof"].update(retry=gate.PHASES[0][1]),
            lambda r: r["cutoffProof"]["afterBusiness"][0].update(rows=1),
            lambda r: r["caseProofs"].pop(),
            lambda r: r["caseProofs"][0]["grants"][0].update(roleCode="case_checker"),
            lambda r: r["caseProofs"][0]["scopes"][0].update(isActive=False),
            lambda r: r["caseProofs"][0]["afterReplay"][0].update(rows=9),
            lambda r: r["caseProofs"][0].update(revocationPersisted=False),
            lambda r: r["signedCases"][0]["maker"].update(cashDiscrepancyWork=True),
            lambda r: r["signedCases"][0]["checkerGuards"].__setitem__(0,200),
            lambda r: r["signedCases"][1].update(revokedStatus=200),
            lambda r: r["signedCases"][1].update(oldTokenStatuses=[401,200]),
            lambda r: r["signedCases"][0]["maker"].update(businessDate="2026-11-24"),
            lambda r: r["signedCases"][0].update(scopeRevokedStatus=200),
            lambda r: r["signedCases"][0].update(scopeRevokedIssueDenied=False),
            lambda r: r["signedCases"][1].update(scopeRevocationPersisted=False),
        ]
        original = copy.deepcopy(self.receipt)
        for i, mutate in enumerate(mutations):
            with self.subTest(i=i):
                self.receipt = copy.deepcopy(original)
                mutate(self.receipt)
                with self.assertRaises(ValueError):
                    self.verify()


if __name__ == "__main__":
    unittest.main()
