"""Mutation checks for fail-closed W3A SQL receipt verification."""
import copy
import hashlib
import importlib.util
from pathlib import Path
import unittest

spec = importlib.util.spec_from_file_location("w3a", Path("tools/verify_b01e3_w3a.py"))
w3a = importlib.util.module_from_spec(spec)
spec.loader.exec_module(w3a)
SOURCE, CHECKOUT, RUN, ATTEMPT = "a"*40, "b"*40, "123", "1"
TRIP = "11111111-1111-4111-8111-111111111111"
CUSTOMER = "22222222-2222-4222-8222-222222222222"
SHIP = "33333333-3333-4333-8333-333333333333"


def fixture(tenant="tenant-a"):
    rows = []
    for n in ("cmd1", "cmd2"):
        actor = "b01b-sales"
        key = hashlib.sha256((tenant + "\0" + actor + "\0" + n).encode()).hexdigest().upper()
        rows.append(dict(producerId=actor, commandId=n, actorId=actor,
                         sourceId="source-" + n,
                         commandStatus="APPLIED", outcomeCode="B01E3_W3A_POSTED",
                         evidenceRef="B01E3-W3A-" + key, verifiedBy=actor,
                         verificationStatus="VERIFIED", verifiedAmount=40000,
                         receivedAmount=40000, appliedAmount=40000,
                         payableAmount=40000, baseQuantity=2, costAmount=24000,
                         tripId=TRIP, customerId=CUSTOMER, shipToSnapshotId=SHIP))
    return dict(schema="B01E3_W3A_ATOMIC_CASH_SQL_V1",
                complete=True, sourceHeadSha=SOURCE, workflowSha=CHECKOUT,
                runId=RUN, attempt=ATTEMPT, tenant=tenant,
                fixtureNonce=("1" if tenant == "tenant-a" else "2")*32,
                observations=[
                    dict(stage="rollback", error=51997,
                         beforeFault="A"*64, afterFault="A"*64),
                    dict(stage="posted-atomic", tenant=tenant,
                         trip=TRIP, right="right", source="source-cmd1", replay=True,
                         originalCommandId="cmd1", lookupSource="source-cmd1",
                         lookupCode="B01E3_W3A_POSTED",
                         rejectedLookupCode="B01E3_W3A_REJECTED", legacyLookupMissing=True,
                         peerBefore="B"*64, peerAfter="B"*64,
                         values=dict(w3a.EXPECTED), stock=dict(quantity=0, value=0),
                         rows=rows, race=[
                             dict(status="APPLIED", outcomeCode="B01E3_W3A_POSTED", reasonCode=None),
                             dict(status="REJECTED", outcomeCode="B01E3_W3A_REJECTED", reasonCode="B_QUOTA_INSUFFICIENT"),
                         ]),
                ])


class W3AReceiptMutationTests(unittest.TestCase):
    def test_valid_both_tenants(self):
        for tenant in w3a.TENANTS:
            with self.subTest(tenant=tenant):
                self.assertEqual(28, w3a.verify(fixture(tenant),
                                                  SOURCE, CHECKOUT, RUN, ATTEMPT))

    def test_mutants_fail_closed(self):
        cases = {
            "wrong_source": lambda r: r.update(sourceHeadSha="c"*40),
            "wrong_run": lambda r: r.update(attempt="2"),
            "missing_tenant": lambda r: r.update(tenant="tenant-c"),
            "incomplete": lambda r: r.update(complete=False),
            "rollback_drift": lambda r: r["observations"][0].update(afterFault="C"*64),
            "peer_drift": lambda r: r["observations"][1].update(peerAfter="C"*64),
            "lost_replay": lambda r: r["observations"][1].update(replay=False),
            "legacy_lookup_visible": lambda r: r["observations"][1].update(legacyLookupMissing=False),
            "legacy_lookup_code": lambda r: r["observations"][1].update(lookupCode="B_SALE_DELIVERY_POSTED"),
            "legacy_rejection_code": lambda r: r["observations"][1].update(rejectedLookupCode="REJECTED"),
            "lookup_wrong_source": lambda r: r["observations"][1].update(lookupSource="source-cmd2"),
            "original_wrong_source": lambda r: r["observations"][1].update(originalCommandId="cmd2"),
            "row_legacy_code": lambda r: r["observations"][1]["rows"][0].update(outcomeCode="B_SALE_DELIVERY_POSTED"),
            "race_legacy_code": lambda r: r["observations"][1]["race"][1].update(outcomeCode="REJECTED"),
            "missing_ledger": lambda r: r["observations"][1]["values"].update(custody=0),
            "ar_drift": lambda r: r["observations"][1]["values"].update(outstanding=40000),
            "fefo_wrong_lot": lambda r: r["observations"][1]["values"].update(late=1),
            "cashier_premature": lambda r: r["observations"][1]["values"].update(fund=80000),
            "offsetting_fund_effects": lambda r: r["observations"][1]["values"].update(fundEffects=2),
            "cashier_acceptance_without_fund": lambda r: r["observations"][1]["values"].update(cashierAcceptances=1),
            "quota_counter_drift": lambda r: r["observations"][1]["values"].update(quotaConsumed=3),
            "quota_ledger_drift": lambda r: r["observations"][1]["values"].update(ledgerQuotaConsumed=3),
            "cogs_ledger_drift": lambda r: r["observations"][1]["values"].update(ledgerCogs=24000),
            "cash_count_missing": lambda r: r["observations"][1]["values"].update(counted=1),
            "pending_auto_verified": lambda r: r["observations"][1]["values"].update(pending=0),
            "wrong_cash_ref": lambda r: r["observations"][1]["rows"][0].update(evidenceRef="B01E3-W3A-"+"0"*64),
            "separate_checker": lambda r: r["observations"][1]["rows"][0].update(verifiedBy="accountant"),
            "duplicate_source": lambda r: r["observations"][1]["rows"][0].update(
                commandId=r["observations"][1]["rows"][1]["commandId"],
                evidenceRef=r["observations"][1]["rows"][1]["evidenceRef"]),
            "double_collection": lambda r: r["observations"][1]["rows"][0].update(receivedAmount=80000),
            "oversell": lambda r: r["observations"][1]["values"].update(sold=6),
            "race_bypass": lambda r: r["observations"][1]["race"][1].update(status="APPLIED"),
            "duplicate_stage": lambda r: r["observations"].append(copy.deepcopy(r["observations"][1])),
        }
        for name, modify in cases.items():
            with self.subTest(mutant=name):
                r = fixture()
                modify(r)
                with self.assertRaises(ValueError):
                    w3a.verify(r, SOURCE, CHECKOUT, RUN, ATTEMPT)


if __name__ == "__main__":
    unittest.main()
