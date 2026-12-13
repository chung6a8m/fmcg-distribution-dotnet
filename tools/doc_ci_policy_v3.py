"""DOC-CI-02D.1 candidate path policy; NOT a CI route or proof of eligibility.

Caller must verify complete source/integration comparisons and all old/new
blobs, consumer audit and governance review before using a reduced route.
No workflow or v2 verifier imports this candidate in 02D.1.
"""
from .classify_app00a_pr import is_docs_only_change

# Exact scope from PR #212. No wildcard for decisions or roadmaps.
GOVERNANCE_MODIFY = frozenset({
    "AGENTS.md",
    "README.md",
    "docs/roadmap/app-02c-operations-debt.md",
    "docs/roadmap/app-05.md",
    "docs/roadmap/docs-pr-ci.md",
    "docs/roadmap/localdb-ci-bootstrap.md",
    "docs/roadmap/rel75-a11-reproduction.md",
})
# Exact new decision and stable, future non-executable governance registers.
# The latter require consumer/boundary review before any activation in 02D.2.
GOVERNANCE_ADD_OR_MODIFY = frozenset({
    "docs/decisions/owner-reliability-debt-2026-11-30.md",
    "docs/governance/decisions.md",
    "docs/governance/roadmap.md",
})
FIELDS = {"path", "status", "old_mode", "new_mode"}


def change_kind(change):
    if not isinstance(change, dict) or change.keys() != FIELDS:
        return "full"
    if not all(isinstance(v, str) for v in change.values()):
        return "full"
    if is_docs_only_change(change):
        return "docs-only"
    path = change["path"]
    modes = (change["status"], change["old_mode"], change["new_mode"])
    if modes == ("M", "100644", "100644") and path in (
        GOVERNANCE_MODIFY | GOVERNANCE_ADD_OR_MODIFY
    ):
        return "docs-governance"
    if modes == ("A", "000000", "100644") and path in GOVERNANCE_ADD_OR_MODIFY:
        return "docs-governance"
    return "full"


def candidate_mode(changes):
    """Path-only proposal over verified records; never authorizes skipped work."""
    if not isinstance(changes, list) or not changes:
        return "full"
    kinds = {change_kind(change) for change in changes}
    if "full" in kinds:
        return "full"
    return "docs-governance" if "docs-governance" in kinds else "docs-only"
