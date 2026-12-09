import copy
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_b01e3_w3c import verify_tab_witness


class ScopedWitnessTests(unittest.TestCase):
    def setUp(self):
        self.trip = "11111111-1111-1111-1111-111111111111"
        self.offer = "22222222-2222-2222-2222-222222222222"
        self.case = "33333333-3333-3333-3333-333333333333"
        self.run = "a" * 32
        self.r = {"reads": [], "dom": []}
        self.z = {"reads": [], "dom": []}
        def read(raw, tab, endpoint, body):
            raw["reads"].append(dict(tab=tab, endpoint=endpoint, status=200, bodyState="captured", body=body, failure=None))
        offer = dict(tripId=self.trip, pendingOfferId=self.offer, pendingOfferAmount=40000)
        for raw, tab in ((self.r, "cashier-first"), (self.r, "cashier-second"), (self.z, "cashier-resume")):
            read(raw, tab, "session", dict(tenantId="tenant-a", actorId="app03-cashier", sessionId=self.run, cashier=True))
            read(raw, tab, "queue", dict(rowCount=1, matches=[dict(offer)]))
            read(raw, tab, "report", dict(offer, caseId=self.case if raw is self.z else None,
                 canAccept=raw is self.r, cashDiscrepancyEnabled=True, assigneePresent=True))
            for phase in (("ready",) if raw is self.r else ("resumed", "approved")):
                raw["dom"].append(dict(tab=tab, checkpoint=phase, passed=True, regionCount=1, roleMatches=1,
                    reportVisible=True, loading=False, offerVisible=True, countEnabled=True,
                    recoveryVisible=True, caseVisible=True, recountEnabled=True,
                    selects=[dict(targetCount=1, selectedValue=self.trip, optionValues=["", self.trip], disabled=False)]))
        for tab, actor, flag in (("REPORT", "app05-assignee", "canReport"),
                                 ("PROPOSE_RECOUNT", "w3c-product-maker", "canPropose"),
                                 ("APPROVE_RECOUNT", "w3c-product-checker", "canApprove")):
            read(self.z, tab, "session", dict(tenantId="tenant-a", actorId=actor, sessionId=self.run, caseWork=True))
            read(self.z, tab, "work", dict(matches=[dict(tripId=self.trip, offerId=self.offer, caseId=self.case, **{flag: True})]))

    def verify(self):
        verify_tab_witness(self.r, self.z, "tenant-a", self.run, self.trip, self.offer, self.case)

    def test_complete(self):
        self.verify()

    def test_status_without_body(self):
        self.r["reads"][1]["bodyState"] = "pending"
        with self.assertRaises(SystemExit):
            self.verify()

    def test_wrong_offer_or_actor(self):
        original = copy.deepcopy(self.r)
        self.r["reads"][1]["body"]["matches"][0]["pendingOfferId"] = self.case
        with self.assertRaises(SystemExit):
            self.verify()
        self.r = original
        self.r["reads"][0]["body"]["actorId"] = "other"
        with self.assertRaises(SystemExit):
            self.verify()

    def test_missing_second_tab(self):
        self.r["reads"] = [x for x in self.r["reads"] if x["tab"] != "cashier-second"]
        with self.assertRaises(SystemExit):
            self.verify()

    def test_wrong_selected_value_and_failed_dom(self):
        self.r["dom"][0]["selects"][0]["selectedValue"] = self.offer
        with self.assertRaises(SystemExit):
            self.verify()
        self.r["dom"][0]["selects"][0]["selectedValue"] = self.trip
        self.r["dom"][0]["passed"] = False
        with self.assertRaises(SystemExit):
            self.verify()

    def test_work_scope(self):
        self.z["reads"][-1]["body"]["matches"][0]["canApprove"] = False
        with self.assertRaises(SystemExit):
            self.verify()
