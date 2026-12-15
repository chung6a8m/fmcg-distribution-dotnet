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
                      "accepted_route", "old_token", "overlap", "admitted", "not_removed", "missing_negative"):
            d = self.fixture()
            stage = d["stages"][1]
            if label == "source": d["sourceHeadSha"] = "e"*40
            elif label == "attempt": d["workflowAttempt"] = "2"
            elif label == "missing_peer": stage["before"].pop()
            elif label == "version": stage["after"][0]["admissionVersion"] = "INVALID"
            elif label == "drift": stage["afterBusiness"][0]["rows"] = 1
            elif label == "missing_denial": stage["denials"].pop()
            elif label == "accepted_route": stage["denials"][0]["status"] = 200
            elif label == "old_token": stage["oldCredentialStatuses"][0] = 200
            elif label == "overlap": stage["apiStart"] = 2
            elif label == "admitted": d["ownerLotWriteAdmission"] = "ENABLED"
            elif label == "not_removed": d["removed"] = False
            else: d["rejections"].pop()
            with self.subTest(label=label), self.assertRaises(ValueError):
                self.check(d)
