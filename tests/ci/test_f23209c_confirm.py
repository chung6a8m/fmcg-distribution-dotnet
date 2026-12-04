import importlib.util
import sys
from pathlib import Path
import unittest

TOOLS = Path(__file__).resolve().parents[2] / "tools"
sys.path.insert(0, str(TOOLS))
try:
    SPEC = importlib.util.spec_from_file_location("verify_f23209c_confirm", TOOLS / "verify_f23209c_confirm.py")
    V = importlib.util.module_from_spec(SPEC)
    SPEC.loader.exec_module(V)
finally:
    sys.path.remove(str(TOOLS))


class F23209CTests(unittest.TestCase):
    def identity(self):
        actor = "d1-a-sales"
        command = "a" * 32
        producer = "C2-" + V.sha(actor)
        return {"tenant": "tenant-a", "actor": actor, "producer": producer, "commandId": command,
                "sourceNumber": "C2-" + V.sha(producer + "/" + command),
                "orderId": "11111111-1111-1111-1111-111111111111", "tripId": "22222222-2222-2222-2222-222222222222"}

    def empty(self):
        return {**self.identity(), "commands": None, "commandCount": 0, "draftCount": 1, "draftLines": 1,
                "orderCount": 0, "confirmationCount": 0, "confirmSourceId": None, "confirmedLines": 0, "linkedLines": 0}

    def test_original_key_derivation(self):
        V.key_identity(self.identity())
        with self.assertRaises(ValueError):
            V.key_identity({**self.identity(), "sourceNumber": "forged"})

    def test_no_row_remains_observation(self):
        self.assertEqual(V.sql_outcome(self.empty(), self.identity()), ("NO_COMMAND_OBSERVED", None))

    def test_no_row_with_partial_order_fails(self):
        with self.assertRaises(ValueError):
            V.sql_outcome({**self.empty(), "orderCount": 1}, self.identity())

    def test_wrong_original_trip_fails(self):
        with self.assertRaises(ValueError):
            V.sql_outcome({**self.empty(), "tripId": "wrong"}, self.identity())

    def test_applied_source_and_line_lineage(self):
        identity = self.identity()
        source = "33333333-3333-3333-3333-333333333333"
        row = {**self.empty(), "commandCount": 1, "commands": [
            {"actor": identity["actor"], "commandRowId": "44444444-4444-4444-4444-444444444444",
             "status": "APPLIED", "outcomeCode": "C2_ORDER_CONFIRMED",
             "sources": [{"sourceId": source, "sourceKind": "A_CONFIRM", "sourceNumber": identity["sourceNumber"],
                          "tripId": identity["tripId"]}]}],
            "orderCount": 1, "confirmationCount": 1, "confirmSourceId": source, "confirmedLines": 1, "linkedLines": 1}
        self.assertEqual(V.sql_outcome(row, identity), ("DURABLE_APPLIED", source))
        with self.assertRaises(ValueError):
            V.sql_outcome({**row, "linkedLines": 0}, identity)

    def test_invalid_plan_handles_rejected(self):
        for handle in ("00", "0", "xyz", "1" * 130, None):
            self.assertIsNone(V.plan_key({"planHandle": handle, "statementStartOffset": 0, "statementEndOffset": -1}))

    def test_exact_statement_offsets_are_part_of_key(self):
        base = {"planHandle": "ABCDEF", "statementStartOffset": 0, "statementEndOffset": 20}
        self.assertEqual(V.plan_key(base), ("ABCDEF", 0, 20))
        self.assertNotEqual(V.plan_key(base), V.plan_key({**base, "statementStartOffset": 2}))
        self.assertIsNone(V.plan_key({**base, "statementEndOffset": -2}))

    def test_samples_must_match_spid_and_window(self):
        begin = "2026-12-04T04:00:00Z"
        end = "2026-12-04T04:00:01Z"
        tx = {"spid": 66, "stages": [{"phase": "connection_open", "utc": begin}]}
        sample = {"startedUtc": begin, "utc": end, "rows": [{"spid": 66}, {"spid": 67}]}
        late = {"startedUtc": "2026-12-04T04:00:02Z", "utc": "2026-12-04T04:00:03Z", "rows": [{"spid": 66}]}
        result = V.sample_matches([sample, late], {}, tx, {"utc": begin}, {"utc": end}, 7)
        self.assertEqual(len(result), 1)
        self.assertEqual(result[0]["cacheMatch"], "NO_CACHE_METADATA")

    def test_cached_plan_hash_mismatch_not_attributed(self):
        begin = "2026-12-04T04:00:00Z"
        end = "2026-12-04T04:00:01Z"
        row = {"spid": 66, "planHandle": "ABCD", "statementStartOffset": 0, "statementEndOffset": -1,
               "queryHash": "1" * 16, "queryPlanHash": "2" * 16}
        plan = {"cacheStatus": "MATCHED", "databaseId": 7, "queryHash": "1" * 16, "queryPlanHash": "3" * 16}
        tx = {"spid": 66, "stages": [{"phase": "connection_open", "utc": begin}]}
        sample = {"startedUtc": begin, "utc": end, "rows": [row]}
        result = V.sample_matches([sample], {V.plan_key(row): plan}, tx, {"utc": begin}, {"utc": end}, 7)
        self.assertEqual(result[0]["cacheMatch"], "CACHE_HASH_MISMATCH")

    def test_success_stages_require_both_order_batch_boundaries(self):
        self.assertLess(V.SUCCESS.index("order_batch_enter"), V.SUCCESS.index("order_batch_returned"))
        self.assertLess(V.SUCCESS.index("order_batch_returned"), V.SUCCESS.index("commit_enter"))


if __name__ == "__main__":
    unittest.main()
