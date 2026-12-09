"""Compatibility wrapper exercises real canonical gate semantics."""
import json
import unittest

from tools.verify_rel755c2_companions import COMPATIBILITY_FILES, evaluate_compatibility
from test_doc_ci_companion_jobs import payload
from test_app00a_jobs import PR_CONTEXT, PUSH_CONTEXT

REPO = "owner/repo"


class CompatibilityGateTests(unittest.TestCase):
    def evaluate(self, filename, needs, context=PR_CONTEXT, ref=None):
        if ref is None:
            ref = f"{REPO}/.github/workflows/rel755c2-{filename}@refs/pull/200/merge"
        return evaluate_compatibility(json.dumps(needs), filename, context, REPO, ref)[0]

    def test_exact_full_inventory_and_identity(self):
        self.assertEqual(len(COMPATIBILITY_FILES), 7)
        for filename in COMPATIBILITY_FILES:
            with self.subTest(file=filename):
                self.assertTrue(self.evaluate(filename, payload(filename)))
                self.assertFalse(self.evaluate(filename, payload(filename),
                    ref=f"{REPO}/.github/workflows/{filename}@refs/pull/200/merge"))
                self.assertFalse(self.evaluate(filename, payload(filename),
                    ref=f"other/repo/.github/workflows/rel755c2-{filename}@refs/pull/200/merge"))
                self.assertFalse(self.evaluate(filename, payload(filename), ref=""))
                self.assertFalse(self.evaluate(filename, payload(filename, "docs-only")))
                self.assertFalse(self.evaluate(filename, payload(filename, context=PUSH_CONTEXT), PUSH_CONTEXT))
                self.assertFalse(self.evaluate(filename, payload(filename),
                    dict(PR_CONTEXT, source_head_sha="f"*40)))
                self.assertFalse(self.evaluate(filename, payload(filename),
                    dict(PR_CONTEXT, workflow_sha="f"*40)))

    def test_worker_failure_skip_cancel_missing_and_extra(self):
        for filename in COMPATIBILITY_FILES:
            for job, entry in payload(filename).items():
                for disposition in ("success", "failure", "cancelled", "skipped"):
                    if disposition == entry["result"]:
                        continue
                    needs = payload(filename)
                    needs[job]["result"] = disposition
                    self.assertFalse(self.evaluate(filename, needs))
                needs = payload(filename)
                del needs[job]
                self.assertFalse(self.evaluate(filename, needs))
            needs = payload(filename)
            needs["extra"] = {"result": "success"}
            self.assertFalse(self.evaluate(filename, needs))
        self.assertFalse(self.evaluate("app02b2-runtime.yml", payload("app02b2-runtime.yml")))
