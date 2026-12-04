"""Focused fail-closed tests for Owner preparation evidence primitives."""
import importlib.util
from pathlib import Path
import unittest

path = Path(__file__).resolve().parents[2] / "tools" / "verify_b01e3_owner_preparation.py"
spec = importlib.util.spec_from_file_location("owner_preparation", path)
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)


class OwnerPreparationGateTests(unittest.TestCase):
    def test_inventory_rejects_missing_duplicate_extra(self):
        for rows in ([], [{"name": "a"}, {"name": "a"}], [{"name": "a"}, {"name": "b"}]):
            with self.subTest(rows=rows), self.assertRaises(ValueError):
                gate.index(rows, "name", ["a"])

    def test_guid_normalization_keeps_hashes_and_payload_exact(self):
        guid = "A0000000-0000-0000-0000-000000000001"
        payload = '{"id":"' + guid + '"}'
        value = {"id": guid, "hash": "A" * 64, "payload": payload}
        self.assertEqual(gate.normalized_sql(value), {
            "id": guid.lower(), "hash": "A" * 64, "payload": payload})
        with self.assertRaises(ValueError):
            gate.gid("00000000-0000-0000-0000-000000000000")

    def test_receipt_hash_binds_scope_and_payload(self):
        payload = {"commandId": "10000000-0000-0000-0000-000000000001",
                   "warehouseId": "10000000-0000-0000-0000-000000000002",
                   "sourceNumber": "GR-TEST", "note": "", "confirmed": True,
                   "lines": [{"skuId": "10000000-0000-0000-0000-000000000003",
                              "quantity": "4", "lotCode": "EARLY",
                              "expiry": "2026-11-28", "unitCost": "12000"}]}
        h = gate.receipt_hash("tenant-a", payload)
        self.assertNotEqual(h, gate.receipt_hash("tenant-b", payload))
        self.assertNotEqual(h, gate.receipt_hash("tenant-a", dict(payload, note=None)))
        self.assertNotEqual(h, gate.receipt_hash("tenant-a", dict(payload, confirmed=False)))
        self.assertEqual(len(h), 64)

    def test_next_day_rejects_post_and_write(self):
        row = {"runId": "abc", "phase": "next-day", "tenant": "tenant-a",
               "businessDate": "2026-11-24", "completed": True, "writes": [], "posts": []}
        self.assertEqual(gate.check_writes(row, "next-day", "tenant-a", "abc"), {})
        with self.assertRaises(ValueError):
            gate.check_writes(dict(row, posts=["/api/synthetic/app03/commercial-b/approve"]),
                              "next-day", "tenant-a", "abc")
        with self.assertRaises(ValueError):
            gate.check_writes(dict(row, completed=False), "next-day", "tenant-a", "abc")


if __name__ == "__main__":
    unittest.main()
