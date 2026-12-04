"""Negative evidence regressions for F234-04 (synthetic verifier inputs only)."""
import copy
import unittest
from tools.verify_b01e3_owner_warehouse import validate_observations, validate_browser, TENANTS, STAGES, PREPARATION, API

ID = "00000000-0000-0000-0000-000000000001"
SRC = "00000000-0000-0000-0000-000000000002"


def fixture():
    r = {"pairs": [], "observations": []}
    for t in sorted(TENANTS):
        r["pairs"].append({"tenant": t, "trip": ID})
        for s, n in STAGES.items():
            for _ in range(n):
                r["observations"].append({"tenant": t, "stage": s})
        rows = [x for x in r["observations"] if x["tenant"] == t]
        for row, path in zip((x for x in rows if x["stage"] == "preparation"), PREPARATION.elements()):
            row.update(path=path, outcome={"code": "APPLIED"})
        next(x for x in rows if x["stage"] == "sale-containment").update(tripId=ID, httpStatus=200, lotLines=0)
        request = dict(commandId=ID, tripId=ID, producerId="actor", sourceNumber="B01W-U-"+ID)
        next(x for x in rows if x["stage"] == "unload").update(input=request, replayInput=copy.deepcopy(request),
            httpStatus=200, replayHttpStatus=200, outcome=dict(status="APPLIED", replayed=False, sourceId=SRC),
            replay=dict(status="APPLIED", replayed=True, sourceId=SRC))
    r["observations"].append({"tenant":"both","stage":"finance-containment"})
    return r


class ObservationGateTests(unittest.TestCase):
    def test_valid_inventory(self):
        validate_observations(fixture())

    def test_reject_missing_duplicate_foreign_and_mismatched_evidence(self):
        for case in ("missing", "duplicate", "foreign", "sale", "sale-trip", "unload-trip", "replay-command",
                     "source", "status", "replay-flag", "preparation"):
            with self.subTest(case=case):
                r = fixture()
                rows = r["observations"]
                sale = next(x for x in rows if x["stage"] == "sale-containment")
                unload = next(x for x in rows if x["stage"] == "unload")
                if case == "missing": rows.remove(sale)
                elif case == "duplicate": rows.append(copy.deepcopy(unload))
                elif case == "foreign": sale["tenant"] = "tenant-c"
                elif case == "sale": sale["lotLines"] = 1
                elif case == "sale-trip": sale["tripId"] = SRC
                elif case == "unload-trip": unload["input"]["tripId"] = SRC
                elif case == "replay-command": unload["replayInput"]["commandId"] = SRC
                elif case == "source": unload["replay"]["sourceId"] = ID
                elif case == "status": unload["replay"]["status"] = "REJECTED"
                elif case == "replay-flag": unload["replay"]["replayed"] = False
                elif case == "preparation": next(x for x in rows if x["stage"] == "preparation")["path"] = "/wrong"
                with self.assertRaises(AssertionError):
                    validate_observations(r)

    def test_reject_partial_browser_receipt(self):
        with self.assertRaises(AssertionError):
            validate_browser({"status": "INCOMPLETE_OR_FAILED"}, {}, {}, ID)


if __name__ == "__main__":
    unittest.main()
