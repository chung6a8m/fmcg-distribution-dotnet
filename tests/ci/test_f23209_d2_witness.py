import importlib.util
from pathlib import Path
import unittest

SPEC = importlib.util.spec_from_file_location(
    "verify_f23209_d2_witness",
    Path(__file__).resolve().parents[2] / "tools" / "verify_f23209_d2_witness.py")
V = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(V)


class F23209EvidenceTests(unittest.TestCase):
    def test_identity_inventory_exact(self):
        V.same_inventory(["a", "b"], ["b", "a"], "keys")

    def test_missing_terminal_is_not_complete(self):
        with self.assertRaises(ValueError):
            V.same_inventory(["a", "b"], ["a"], "terminal")

    def test_duplicates_are_not_complete(self):
        with self.assertRaises(ValueError):
            V.same_inventory(["a", "b"], ["a", "b", "b"], "terminal")

    def test_no_command_is_not_rollback(self):
        self.assertEqual(V.durable({"commandCount": 0, "commands": []}),
                         "NO_COMMAND_OBSERVED")

    def test_observed_applied_is_distinct_from_transport(self):
        self.assertEqual(V.durable({"commandCount": 1, "commands": [
            {"status": "APPLIED", "sources": [{"sourceId": "x"}]}]}), "DURABLE_APPLIED")

    def test_rejected_with_source_is_invalid(self):
        with self.assertRaises(ValueError):
            V.durable({"commandCount": 1, "commands": [
                {"status": "REJECTED", "sources": [{"sourceId": "x"}]}]})

    def test_nonterminal_is_not_rollback(self):
        self.assertEqual(V.durable({"commandCount": 1, "commands": [
            {"status": "RECEIVED", "sources": []}]}), "NONTERMINAL_OBSERVED")

    def test_ambiguous_command_rows_invalid(self):
        with self.assertRaises(ValueError):
            V.durable({"commandCount": 2, "commands": [
                {"status": "APPLIED", "sources": []}, {"status": "REJECTED", "sources": []}]})


    def test_sql_null_commands_with_zero_count(self):
        self.assertEqual(V.durable({"commandCount": 0, "commands": None}),
                         "NO_COMMAND_OBSERVED")

    def test_sql_null_commands_with_nonzero_count_rejected(self):
        with self.assertRaises(ValueError):
            V.durable({"commandCount": 1, "commands": None})

    def test_sql_null_sources_for_rejected(self):
        self.assertEqual(V.durable({"commandCount": 1, "commands": [
            {"status": "REJECTED", "sources": None}]}), "DURABLE_REJECTED")

    def test_malformed_array_values_rejected(self):
        for invalid in ("", {}, 0, False):
            with self.subTest(value=invalid), self.assertRaises(ValueError):
                V.durable({"commandCount": 0, "commands": invalid})
            with self.subTest(sources=invalid), self.assertRaises(ValueError):
                V.durable({"commandCount": 1, "commands": [
                    {"status": "REJECTED", "sources": invalid}]})

    def test_missing_field_not_treated_as_empty(self):
        with self.assertRaises(KeyError):
            V.durable({"commandCount": 0})
        with self.assertRaises(KeyError):
            V.durable({"commandCount": 1, "commands": [{"status": "REJECTED"}]})

    def test_boolean_count_not_treated_as_integer(self):
        with self.assertRaises(ValueError):
            V.durable({"commandCount": True, "commands": [
                {"status": "REJECTED", "sources": None}]})


if __name__ == "__main__":
    unittest.main()
