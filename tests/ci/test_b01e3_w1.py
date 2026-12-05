"""Verifier mutation tests; no SQL/Chromium mocks count as acceptance."""
import copy
import json
import unittest
from pathlib import Path
import importlib.util

spec = importlib.util.spec_from_file_location("w1", Path("tools/verify_b01e3_w1.py"))
w1 = importlib.util.module_from_spec(spec)
spec.loader.exec_module(w1)

RUN = "1" * 32
SOURCE = "a" * 40
WORKFLOW = "b" * 40
REQUEST = {"commandId": "11111111-1111-4111-8111-111111111111",
           "tripId": "22222222-2222-4222-8222-222222222222",
           "customerId": "33333333-3333-4333-8333-333333333333",
           "selectionId": "44444444-4444-4444-8444-444444444444", "outletId": None}


class W1VerifierTest(unittest.TestCase):
    def test_rejects_changed_original_request(self):
        b = {"tenant": "tenant-a", "phase": "bind", "trip": REQUEST["tripId"],
             "customer": REQUEST["customerId"], "selection": REQUEST["selectionId"],
             "commandId": REQUEST["commandId"], "snapshotId": "55555555-5555-4555-8555-555555555555",
             "requestJson": json.dumps(REQUEST, separators=(",", ":")), "posts": 1, "lookups": 1, "status": "PASS"}
        r = dict(b, phase="resume", posts=0)
        subject = {**b, "actor": "sales-a"}
        import base64
        import hashlib
        h = hashlib.sha256(("B01E3_ADDRESS_BIND\n" + b["requestJson"]).encode()).digest()
        f = dict(tenant="tenant-a", trip=b["trip"], customer=b["customer"], selection=b["selection"],
                 command=b["commandId"], snapshot=b["snapshotId"], actor="sales-a",
                 recipient="W1", address="Duong W1", bindingCount=1, snapshotCount=1, commandCount=1,
                 sales=0, cashWitnesses=0, receivables=0, cashReceipts=0, crossTenantCount=0,
                 hashMatches=True, requestHashBase64=base64.b64encode(h).decode())
        facts = [dict(f, phase=phase) for phase in ("bound", "replayed", "resumed")]
        self.assertTrue(w1.verify_binding(b, r, facts, subject))
        for mutate in ("request", "hash", "duplicate", "cash"):
            with self.subTest(mutate=mutate):
                altered = copy.deepcopy((b, r, facts))
                x, y, z = altered
                if mutate == "request":
                    x["requestJson"] = x["requestJson"].replace("22222222", "99999999")
                elif mutate == "hash":
                    z[1]["requestHashBase64"] = base64.b64encode(b"x" * 32).decode()
                elif mutate == "duplicate":
                    z[1]["bindingCount"] = 2
                else:
                    z[1]["cashWitnesses"] = 1
                with self.assertRaises(AssertionError):
                    w1.verify_binding(x, y, z, subject)

    def test_junit_must_prove_original_browser_case_passed(self):
        valid = ('<testsuites tests="1" failures="0" errors="0" skipped="0">'
                 '<testsuite tests="1" failures="0" errors="0" skipped="0">'
                 '<testcase name="ordinary writer binds immutable C1 selection and recovers after new host">'
                 '</testcase></testsuite></testsuites>')
        self.assertTrue(w1.verify_junit(valid))
        invalid = [
            valid.replace('failures="0"', 'failures="1"', 1),
            valid.replace('errors="0"', 'errors="1"', 1),
            valid.replace('skipped="0"', 'skipped="1"', 1),
            valid.replace('tests="1"', 'tests="0"', 1),
            valid.replace('</testcase>', '<error message="timeout"/></testcase>'),
            valid.replace('name="ordinary writer', 'name="another test', 1),
        ]
        for mutated in invalid:
            with self.subTest(mutated=mutated):
                with self.assertRaises(AssertionError):
                    w1.verify_junit(mutated)

    def test_invalid_guid_is_refused(self):
        with self.assertRaises(AssertionError):
            w1.uid("00000000-0000-0000-0000-000000000000")


if __name__ == "__main__":
    unittest.main()
