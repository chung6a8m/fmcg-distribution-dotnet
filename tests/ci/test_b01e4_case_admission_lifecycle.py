import copy
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("case_admission_lifecycle",
    Path(__file__).resolve().parents[2] / "tools/verify_b01e4_case_admission_lifecycle.py")
mod = importlib.util.module_from_spec(spec)
spec.loader.exec_module(mod)


class LifecycleTests(unittest.TestCase):
    nonce = "a"*32
    checkout = "b"*40
    source = "c"*40
    mode = "CashOnlyB"

    def fixture(self):
        markers = [dict(tenant=t, tenantId=t, database="Fmcg_App00_"+self.nonce+"_"+slot,
                        databaseId=i, createdAt="2026-12-15T00:00:00", runId=self.nonce,
                        createdSource=self.checkout, mode=self.mode, admissionVersion=mod.VERSION)
                   for i, (t, slot) in enumerate((("tenant-a", "A"), ("tenant-b", "B")), 1)]
        business = [dict(tenant=t, table=table, rows=0, sha256="d"*64)
                    for t in sorted(mod.TENANTS) for table in sorted(mod.TABLES)]
        denials = [dict(tenant=t, route=route, status=404)
                   for t in sorted(mod.TENANTS) for route in sorted(mod.ROUTES)]
        stages = [dict(phase=phase, clockUtc="2026-11-23T02:00:00Z" if i < 2 else "2026-11-24T02:00:00Z",
                       before=copy.deepcopy(markers), after=copy.deepcopy(markers),
                       beforeBusiness=copy.deepcopy(business), afterBusiness=copy.deepcopy(business),
                       denials=copy.deepcopy(denials), oldCredentialStatuses=[] if i == 0 else [401]*4,
                       apiPid=10, vitePid=11, apiStart=10*i+1, viteStart=10*i+2,
                       apiExit=10*i+3, viteExit=10*i+4)
                  for i, phase in enumerate(("start", "resume", "next-day"))]
        return dict(schema="B01E4_CASE_ADMISSION_LIFECYCLE_V1", mode=self.mode, runId=self.nonce,
                    source=self.checkout, sourceHeadSha=self.source, workflowRunId="42", workflowAttempt="1",
                    admissionVersion=mod.VERSION, status="LIFECYCLE_VERIFIED", removed=True,
                    ownerLotWriteAdmission="DISABLED", signedCaseWork="NOT_ISSUED", physicalOwnerTrial="NOT_VERIFIED",
                    rejections=["public-resume", "ordinary-observer-resume", "wrong-source", "stripped-manifest", "peer-version-mismatch"], stages=stages)

    def check(self, doc):
        return mod.verify(doc, self.mode, self.nonce, self.checkout, self.source, "42", "1")

    def test_valid(self):
        self.assertEqual(self.check(self.fixture()), self.nonce)

    def test_fail_closed(self):
        for label in ("source", "attempt", "missing_peer", "version", "drift", "missing_denial",
                      "accepted_route", "old_token", "overlap", "admitted", "not_removed", "missing_negative", "resume_drift"):
            d = self.fixture()
            stage = d["stages"][1]
            if label == "source": d["sourceHeadSha"] = "e"*40
            elif label == "attempt": d["workflowAttempt"] = "2"
            elif label == "missing_peer": stage["before"].pop()
            elif label == "version": stage["after"][0]["admissionVersion"] = "INVALID"
            elif label == "drift": stage["afterBusiness"][0]["rows"] = 1
            elif label == "resume_drift":
                stage["beforeBusiness"][0]["rows"] = 1
                stage["afterBusiness"][0]["rows"] = 1
            elif label == "missing_denial": stage["denials"].pop()
            elif label == "accepted_route": stage["denials"][0]["status"] = 200
            elif label == "old_token": stage["oldCredentialStatuses"][0] = 200
            elif label == "overlap": stage["apiStart"] = 2
            elif label == "admitted": d["ownerLotWriteAdmission"] = "ENABLED"
            elif label == "not_removed": d["removed"] = False
            else: d["rejections"].pop()
            with self.subTest(label=label), self.assertRaises(ValueError):
                self.check(d)


    def signed_fixture(self):
        d = self.fixture()
        d.update(schema="B01E4_SIGNED_CASE_ISSUER_V1", signedCaseWork="CANDIDATE_ISSUER_VERIFIED")
        d["rejections"].append("public-case-provision")
        roles = {"App02ActorRoleGrant", "App05TripOperator"}
        cash = {"CashHandoverOffer", "CashHandoverAcceptance", "B01E3CashDiscrepancyRecount", "CashierCountEvidence"}
        def rows(tables):
            return [dict(tenant=t, table=table, rows=0, sha256="e"*64)
                    for t in sorted(mod.TENANTS) for table in sorted(tables)]
        d.update(provisionProofs=[], signedProofs=[], staleProofs=[])
        for i, tenant in enumerate(sorted(mod.TENANTS), 1):
            trip = f"00000000-0000-0000-0000-{i:012d}"
            def session(label, role):
                return dict(tenantId=tenant, actorId="trial-case-"+label+"-"+trip.replace("-", ""),
                            sessionId=self.nonce, businessDate="2026-11-23",
                            trialCaseWork=dict(tripId=trip, roleCode=role, mode=self.mode),
                            cashDiscrepancyWork=True, sales=False, warehouse=False, ownerBLotWarehouse=False,
                            ownerBAddressBinding=False, ownerBCashProposal=False, ownerBCashChecker=False)
            before = rows(roles)
            after = copy.deepcopy(before)
            for r in after:
                if r["tenant"] == tenant:
                    r["rows"] += 2
                    r["sha256"] = "f"*64
            d["provisionProofs"].append(dict(tenant=tenant, trip=trip, before=before, after=after, replay=copy.deepcopy(after)))
            d["signedProofs"].append(dict(tenant=tenant, trip=trip, makerSession=session("maker", "cashier_supervisor"),
                checkerSession=session("checker", "case_checker"), makerList=[], checkerList=[],
                makerGuards=[401]*4, checkerGuards=[401]*4, prepDenied=401, ordinaryDenied=403, crossTrip=403,
                makerWrong=403, checkerWrong=403, revokedMaker=403, revokedChecker=403, peerDenied=True,
                unknownDenied=True, makerReissueDenied=True, checkerReissueDenied=True,
                roleBefore=copy.deepcopy(after), roleBeforeRevocation=copy.deepcopy(after),
                roleAfter=copy.deepcopy(after), cashBefore=rows(cash), cashAfter=rows(cash),
                roleVersionProof=dict(actor="trial-case-checker-"+trip.replace("-", ""), before="0000000000000001",
                    revoked="0000000000000002", after="0000000000000003", logicalBefore="A"*64, logicalAfter="A"*64)))
            for row in d["signedProofs"][-1]["roleAfter"]:
                if row["tenant"] == tenant and row["table"] == "App02ActorRoleGrant":
                    row["sha256"] = "a"*64
            d["staleProofs"].append(dict(tenant=tenant, trip=trip, statuses=[401,401], makerDenied=True, checkerDenied=True))
        return d

    def check_signed(self, doc):
        return mod.verify(doc, self.mode, self.nonce, self.checkout, self.source, "42", "1", signed=True)

    def test_signed_valid(self):
        self.assertEqual(self.check_signed(self.signed_fixture()), self.nonce)

    def test_signed_fail_closed(self):
        for label in ("missing_arm", "broad_role", "wrong_actor", "wrong_mode", "list_leak", "wrong_role",
                      "revoked", "old_day", "peer_provision", "replay", "cash_drift", "no_provision",
                      "role_drift", "pre_revocation_drift", "version_no_advance", "logical_drift", "wrong_version_actor"):
            d = self.signed_fixture()
            p = d["signedProofs"][0]
            q = d["provisionProofs"][0]
            if label == "missing_arm": d["signedProofs"].pop()
            elif label == "broad_role": p["makerSession"]["warehouse"] = True
            elif label == "wrong_actor": p["checkerSession"]["actorId"] = p["makerSession"]["actorId"]
            elif label == "wrong_mode": p["makerSession"]["trialCaseWork"]["mode"] = "MixedAB"
            elif label == "list_leak": p["makerList"] = [{}]
            elif label == "wrong_role": p["makerWrong"] = 200
            elif label == "revoked": p["revokedChecker"] = 200
            elif label == "old_day": d["staleProofs"][0]["makerDenied"] = False
            elif label == "peer_provision":
                for r in q["after"]:
                    if r["tenant"] != q["tenant"]: r["rows"] += 1
                q["replay"] = copy.deepcopy(q["after"])
            elif label == "replay": q["replay"][0]["rows"] += 1
            elif label == "cash_drift": p["cashAfter"][0]["rows"] += 1
            elif label == "role_drift":
                next(r for r in p["roleAfter"] if r["tenant"] != p["tenant"])["sha256"] = "1"*64
            elif label == "pre_revocation_drift": p["roleBeforeRevocation"][0]["rows"] += 1
            elif label == "version_no_advance": p["roleVersionProof"]["after"] = p["roleVersionProof"]["revoked"]
            elif label == "logical_drift": p["roleVersionProof"]["logicalAfter"] = "B"*64
            elif label == "wrong_version_actor": p["roleVersionProof"]["actor"] = "other-checker"
            else: d["provisionProofs"].pop()
            with self.subTest(label=label), self.assertRaises(ValueError):
                self.check_signed(d)
