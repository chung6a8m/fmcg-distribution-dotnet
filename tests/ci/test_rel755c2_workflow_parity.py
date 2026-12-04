"""Byte-for-text parity contract for non-gating REL-75.5C.2 workflow copies.

Allow only workflow/check names, PR-only trigger, Windows runner and explicit
bootstrap policy and compatibility-only gate entrypoint changes. No rewriting
worker commands, steps, dependencies or gate semantics.
"""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = ROOT / ".github" / "workflows"
COPIES = {
    "app00a.yml": (4, 5),
    "app02b3-identity.yml": (1, 1),
    "app02b4-tenants.yml": (1, 1),
    "app02b5-authorization.yml": (1, 1),
    "app02b6-policy-governance.yml": (1, 1),
    "app02b7-recovery.yml": (2, 1),
    "app02b8-audit-operations.yml": (1, 1),
    "app02b4-web-regressions-with-known-debt.yml": (2, 0),
}
ORIGINAL_TRIGGER = "on:\n  pull_request:\n  push:\n    branches: [main]"
CANDIDATE_TRIGGER = ("on:\n  pull_request:\n    branches: [main]\n"
                     "    paths:\n      - '.github/workflows/rel755c2-*.yml'")
BOOTSTRAP = "./scripts/Initialize-LocalDb.ps1"
POLICY = " -EnginePolicy Win2025LocalDb17"


def render(text, filename):
    stem = filename.removesuffix(".yml")
    assert text.count(ORIGINAL_TRIGGER) == 1
    head, jobs = text.split("\njobs:\n")
    head = re.sub(r"^name: (.*)$", lambda m: f"name: REL755C2 {stem} — {m[1]}",
                  head, count=1, flags=re.M)
    head = head.replace(ORIGINAL_TRIGGER, CANDIDATE_TRIGGER)
    jobs = re.sub(r"^  ([a-zA-Z0-9_-]+):\n(?:    name: (.+)\n)?",
                  lambda m: f"  {m[1]}:\n    name: rel755c2-{stem}-{m[2] or m[1]}\n",
                  jobs, flags=re.M)
    jobs = jobs.replace("runs-on: windows-2022", "runs-on: windows-2025")
    jobs = jobs.replace(BOOTSTRAP, BOOTSTRAP + POLICY)
    jobs = jobs.replace("run: python3 -B tools/verify_doc_ci_companions.py",
                        "run: python3 -B tools/verify_rel755c2_companions.py")
    return head + "\njobs:\n" + jobs


class CompatibilityParityTests(unittest.TestCase):
    def test_exact_workflow_projection_and_inventory(self):
        expected = {f"rel755c2-{name}" for name in COPIES} | {"rel755c2-bootstrap.yml"}
        self.assertEqual({p.name for p in WORKFLOWS.glob("rel755c2-*.yml")}, expected)
        names = []
        for filename, (windows_jobs, invocations) in COPIES.items():
            with self.subTest(workflow=filename):
                original = (WORKFLOWS / filename).read_text(encoding="utf-8")
                actual = (WORKFLOWS / f"rel755c2-{filename}").read_text(encoding="utf-8")
                self.assertEqual(original.count("runs-on: windows-2022"), windows_jobs)
                self.assertEqual(original.count(BOOTSTRAP), invocations)
                self.assertEqual(actual, render(original, filename))
                self.assertEqual(actual.count("runs-on: windows-2025"), windows_jobs)
                self.assertEqual(actual.count(BOOTSTRAP + POLICY), invocations)
                self.assertNotIn("runs-on: windows-2022", actual)
                names += re.findall(r"^    name: (.+)$", actual, flags=re.M)
        self.assertEqual(len(names), len(set(names)))
        self.assertTrue(all(n.startswith("rel755c2-") for n in names))


if __name__ == "__main__":
    unittest.main()
