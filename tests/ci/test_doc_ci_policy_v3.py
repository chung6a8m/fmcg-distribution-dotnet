"""02D.1 shadow policy tests; live v2 classification remains unchanged."""
import unittest
from tools import classify_app00a_pr as v2
from tools.doc_ci_policy_v3 import candidate_mode, change_kind


def change(path, status="M", old_mode="100644", new_mode="100644"):
    return dict(path=path, status=status, old_mode=old_mode, new_mode=new_mode)


class CandidatePolicyTests(unittest.TestCase):
    def test_exact_pr212_shape(self):
        records = [change(p) for p in (
            "AGENTS.md", "README.md", "docs/roadmap/app-02c-operations-debt.md",
            "docs/roadmap/app-05.md", "docs/roadmap/docs-pr-ci.md",
            "docs/roadmap/localdb-ci-bootstrap.md", "docs/roadmap/rel75-a11-reproduction.md",
        )]
        records.append(change(
            "docs/decisions/owner-reliability-debt-2026-11-30.md", "A", "000000"))
        self.assertEqual(candidate_mode(records), "docs-governance")
        # Two complete comparisons can contain the same public records.
        self.assertEqual(candidate_mode(records + records), "docs-governance")
        self.assertFalse(any(map(v2.is_docs_only_change, records)))

    def test_descriptive_and_mixed_documentation(self):
        records = [change("docs/status/app-05-status.md"),
                   change("docs/receipts/app-05-receipts.md")]
        self.assertEqual(candidate_mode(records), "docs-only")
        self.assertEqual(candidate_mode(records + [change("README.md")]), "docs-governance")

    def test_stable_registers_allow_add_or_modify_not_delete(self):
        for p in ("docs/governance/decisions.md", "docs/governance/roadmap.md"):
            with self.subTest(path=p):
                self.assertEqual(change_kind(change(p, "A", "000000")), "docs-governance")
                self.assertEqual(change_kind(change(p)), "docs-governance")
                self.assertEqual(change_kind(change(p, "D", "100644", "000000")), "full")

    def test_control_and_unreviewed_inputs_remain_full(self):
        for p in (
            "business/business-rules.md", "business.lock.json",
            "docs/security/issue59-conditional-risk-policy.json",
            "docs/decisions/owner-issue59-conditional-risk-reclassification-2026-11-19.md",
            "docs/decisions/owner-issue59-solo-owner-security-acceptance-2026-11-19.md",
            "docs/decisions/owner-unreviewed.md", "docs/roadmap/unreviewed.md",
            "docs/roadmap/app-02c6-localdb-acceptance-matrix.md",
            "docs/roadmap/app-02d2-dev-contract.md", "docs/roadmap/app-05-7-fixture.json",
            "docs/roadmap/app-02e-ev-p0/e-sim-01.md", "docs/ui-ux/tokens/tokens.css",
            "docs/governance/agents.md", "docs/governance/other.md",
            "tools/doc_ci_policy_v3.py", "tools/classify_app00a_pr.py",
            "tools/verify_app00a_jobs.py", "tests/ci/test_doc_ci_policy_v3.py",
            ".github/workflows/app00a.yml", ".github/actions/doc-ci-classify/action.yml",
            "src/runtime.cs", "web/package-lock.json", "readme.md", "./AGENTS.md",
        ):
            with self.subTest(path=p):
                self.assertEqual(candidate_mode([change("README.md"), change(p)]), "full")

    def test_mode_type_add_delete_and_rename_fail_closed(self):
        for record in (
            change("AGENTS.md", "A", "000000"),
            change("README.md", "D", "100644", "000000"),
            change("README.md", "M", "100644", "100755"),
            change("README.md", "T", "100644", "120000"),
            change("README.md", "R"),
            change("docs/governance/roadmap.md", "A", "000000", "120000"),
            change("docs/status/app-05-status.md", "A", "000000"),
        ):
            with self.subTest(record=record):
                self.assertEqual(candidate_mode([record]), "full")

    def test_malformed_and_empty_records(self):
        for records in (None, [], {}, [None], [{}], [change("README.md") | {"extra": 1}],
                        [change("README.md") | {"path": []}]):
            with self.subTest(records=records):
                self.assertEqual(candidate_mode(records), "full")


if __name__ == "__main__":
    unittest.main()
