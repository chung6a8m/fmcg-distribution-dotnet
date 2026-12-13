"""Synthetic verifier fixtures only; never application execution evidence."""
import copy
import json
import sys
import tempfile
import unittest
from pathlib import Path
from uuid import UUID

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from verify_b01e3_w3d_slice import TABLES, TENANTS, verify_finance, verify_mismatch_close, verify_close_identity


def uid(n):
    return str(UUID(int=n))


class FinanceRawGateTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.browser_dir = self.root / "w3d-finance" / "tenant-a"
        self.browser_dir.mkdir(parents=True)
        self.subject = dict(tenant="tenant-a", trip=uid(1), saleSource=uid(2))
        delivery, line, receipt, posting = map(uid, (3, 4, 5, 6))
        amounts = dict(Quantity=2, Gross=40000, Ar=0, Cost=24000)
        source = dict(DeliveryId=delivery, SourceLineId=line, TripId=self.subject["trip"],
                      BusinessSourceId=self.subject["saleSource"], **amounts)
        receive = dict(Id=receipt, DeliveryId=delivery, SourceLineId=line, **amounts)
        post = dict(Id=posting, ReceiptId=receipt, SourceLineId=line, Kind="BASE",
                    Mapping="DELIVERY", **amounts)
        before = dict(source=[source], receipts=[], postings=[], reportLines=[], journal=[])
        journal = [dict(TransportId=uid(n), Operation=op.upper(), Outcome="COMMITTED",
                        SourceLineId=line) for n, op in ((7, "receive"), (8, "post"))]
        after = dict(source=[source], receipts=[receive], postings=[post], reportLines=[], journal=journal)
        calls = [
            dict(operation=op, httpStatus=200, request=dict(transportId=uid(n)),
                 response=dict(id=row, sourceLineId=line, status=status))
            for op, n, row, status in (("receive", 7, receipt, "RECEIVED"), ("post", 8, posting, "POSTED"))
        ]
        browser = dict(status="PASS", tenant="tenant-a", runId="a"*32, trip=self.subject["trip"],
                       delivery=delivery, sourceLine=line, calls=calls)
        business = [dict(tenant=t, table=k, rows=1, sha256="a"*64) for t in sorted(TENANTS)
                    for k in sorted(TABLES)]
        peer = [dict(tenant="tenant-b", table=k, rows=0, sha256="b"*64) for k in (
            "d4accounting.Receipt", "d4accounting.Posting", "d4accounting.Journal",
            "d4app.AccountingReport", "d4app.AccountingReportLine", "d4app.AccountingCase",
            "d4app.AccountingCorrection")]
        readiness = dict(status=200, body=dict(canClose=False, tripId=self.subject["trip"],
                         work=[dict(sourceKind="D4_RECONCILIATION", sourceId=line)]))
        self.d = dict(runId=browser["runId"], journeys=[dict(subject=self.subject)], finance=dict(
            subject=self.subject, deliveryId=delivery, sourceLineId=line,
            before=before, after=after, browser=browser, businessBefore=business,
            businessAfter=copy.deepcopy(business), businessAfterReadiness=copy.deepcopy(business),
            peerBefore=peer, peerAfter=copy.deepcopy(peer), peerAfterReadiness=copy.deepcopy(peer),
            financeAfterReadiness=copy.deepcopy(after), readiness=readiness))
        (self.browser_dir / "browser.json").write_text(json.dumps(browser), encoding="utf-8")
        (self.browser_dir / "junit.xml").write_text(
            '<testsuite><testcase name="post the original exact-cash B delivery"/></testsuite>',
            encoding="utf-8")

    def verify(self):
        verify_finance(self.d, self.root)

    def test_complete_verifier_fixture(self):
        self.verify()

    def test_posted_is_not_closed(self):
        self.d["finance"]["readiness"]["body"]["canClose"] = True
        with self.assertRaises(SystemExit):
            self.verify()

    def test_wrong_amount(self):
        self.d["finance"]["after"]["postings"][0]["Gross"] = 1
        with self.assertRaises(SystemExit):
            self.verify()

    def test_wrong_original_sale(self):
        self.d["finance"]["before"]["source"][0]["BusinessSourceId"] = uid(99)
        with self.assertRaises(SystemExit):
            self.verify()

    def test_wrong_transport(self):
        self.d["finance"]["after"]["journal"][0]["TransportId"] = uid(99)
        with self.assertRaises(SystemExit):
            self.verify()

    def test_peer_finance_mutation(self):
        self.d["finance"]["peerAfter"][0]["rows"] = 1
        with self.assertRaises(SystemExit):
            self.verify()

    def test_readiness_mutation(self):
        self.d["finance"]["businessAfterReadiness"][0]["rows"] = 2
        with self.assertRaises(SystemExit):
            self.verify()

    def test_browser_skip(self):
        (self.browser_dir / "junit.xml").write_text(
            '<testsuite><testcase name="post the original exact-cash B delivery"><skipped/></testcase></testsuite>',
            encoding="utf-8")
        with self.assertRaises(SystemExit):
            self.verify()


class CloseIdentityTests(unittest.TestCase):
    def fixture(self):
        run, trip = "a"*32, uid(1)
        identities = [
            dict(role=role, actorId=actor, route=route, selectedTrip=selected,
                 tenantId="tenant-a", sessionId=run, businessDate="2026-11-23",
                 sessionHttpStatus=200, permission=True)
            for role, actor, route, selected in (
                ("RECONCILER", "app03-d4-reconciler", "/work/finance", None),
                ("OPS", "app05-tenant-ops", "/work/trip-close", trip))
        ]
        return dict(identities=identities, stage="closure-recovered",
                    ready=dict(canClose=True, state="READY", work=[], revision="r1"),
                    close=dict(request=dict(expectedRevision="r1"),
                               response=dict(closedBy="app05-tenant-ops"))), run, trip

    def test_distinct_signed_actor_scopes(self):
        verify_close_identity(*self.fixture())

    def test_missing_or_wrong_actor_scope(self):
        for key, value in (("actorId", "app03-d4-reconciler"), ("tenantId", "tenant-b"),
                           ("sessionId", "b"*32), ("permission", False), ("sessionHttpStatus", 403),
                           ("businessDate", "2026-11-24"), ("route", "/work/finance"),
                           ("selectedTrip", uid(99))):
            with self.subTest(key=key):
                raw, run, trip = self.fixture()
                raw["identities"][1][key] = value
                with self.assertRaises(SystemExit):
                    verify_close_identity(raw, run, trip)
        raw, run, trip = self.fixture()
        del raw["identities"]
        with self.assertRaises(SystemExit):
            verify_close_identity(raw, run, trip)

    def test_revision_and_closed_by(self):
        for field, value in (("expectedRevision", "r2"), ("closedBy", "app03-d4-reconciler")):
            with self.subTest(field=field):
                raw, run, trip = self.fixture()
                raw["close"]["request" if field == "expectedRevision" else "response"][field] = value
                with self.assertRaises(SystemExit):
                    verify_close_identity(raw, run, trip)


class MismatchCloseTests(unittest.TestCase):
    def fixture(self):
        trip, command = "00000000-0000-0000-0000-000000000001", "00000000-0000-0000-0000-000000000002"
        state = [dict(tenant=t, table=n, rows=0, sha256="a"*64)
                 for t in sorted(TENANTS) for n in sorted(TABLES)]
        finance = [dict(tenant=t, table=n, rows=0, sha256="b"*64)
                   for t in sorted(TENANTS) for n in (
                       "d4accounting.Receipt", "d4accounting.Posting", "d4accounting.Journal",
                       "d4app.AccountingReport", "d4app.AccountingReportLine", "d4app.AccountingCase",
                       "d4app.AccountingCorrection")]
        ready = dict(body=dict(revision="C"*64, canClose=False, blockers=[dict(code="CASH_OFFER_PENDING")]))
        journey = dict(subject=dict(trip=trip), afterReadiness=state)
        row = dict(TenantId="tenant-b", TripId=trip, ActorId="app05-tenant-ops", CommandId=command,
                   Code="TRIP_CLOSE_NOT_READY", PayloadHash="D"*64)
        response = dict(status=409, body=dict(code="TRIP_CLOSE_NOT_READY"))
        proof = dict(tenant="tenant-b", trip=trip, actor="app05-tenant-ops",
                     path="/api/synthetic/app05/trip-close/trips/"+trip+"/close",
                     request=dict(commandId=command, expectedRevision="C"*64), rejected=response,
                     replay=response.copy(), journalBefore=[], journal=[row], replayJournal=[row.copy()],
                     before=state, rejectedState=[r.copy() for r in state],
                     replayState=[r.copy() for r in state], financeBefore=finance,
                     financeAfter=[r.copy() for r in finance])
        return proof, journey, ready

    def test_actual_mismatch_close(self):
        verify_mismatch_close(*self.fixture())

    def test_readiness_alone_does_not_prove_rejection(self):
        proof, journey, ready = self.fixture()
        proof["rejected"] = dict(status=200, body={})
        with self.assertRaises(SystemExit):
            verify_mismatch_close(proof, journey, ready)

    def test_missing_rejection_journal(self):
        proof, journey, ready = self.fixture()
        proof["journal"] = []
        with self.assertRaises(SystemExit):
            verify_mismatch_close(proof, journey, ready)

    def test_rejected_close_effect(self):
        proof, journey, ready = self.fixture()
        proof["replayState"][0]["rows"] = 1
        with self.assertRaises(SystemExit):
            verify_mismatch_close(proof, journey, ready)

    def test_rejected_close_finance_effect(self):
        proof, journey, ready = self.fixture()
        proof["financeAfter"][0]["rows"] = 1
        with self.assertRaises(SystemExit):
            verify_mismatch_close(proof, journey, ready)
