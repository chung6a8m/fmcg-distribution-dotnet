"""NONOFFICIAL compatibility gate: preserve the canonical evaluator."""
import os
import sys

if __package__:
    from .verify_doc_ci_companions import context_from_env, evaluate_companion
    from .verify_app00a_jobs import load_json, verified_mode
else:
    from verify_doc_ci_companions import context_from_env, evaluate_companion
    from verify_app00a_jobs import load_json, verified_mode

COMPATIBILITY_FILES = frozenset((
    "app02b3-identity.yml",
    "app02b4-tenants.yml",
    "app02b4-web-regressions-with-known-debt.yml",
    "app02b5-authorization.yml",
    "app02b6-policy-governance.yml",
    "app02b7-recovery.yml",
    "app02b8-audit-operations.yml",
))


def evaluate_compatibility(raw_needs, filename, context, repo, workflow_ref):
    if filename not in COMPATIBILITY_FILES or not repo or (
        workflow_ref.partition("@")[0] != f"{repo}/.github/workflows/rel755c2-{filename}"
    ):
        return False, ["Compatibility workflow identity mismatch"]
    if context.get("event_name") != "pull_request":
        return False, ["Compatibility verification requires pull_request"]
    passed, messages = evaluate_companion(raw_needs, filename, context)
    if not passed:
        return passed, messages
    try:
        needs = load_json(raw_needs)
        if verified_mode(needs["classify"]["outputs"], context) != "full":
            return False, ["Compatibility requires Full execution"]
    except (ValueError, TypeError, KeyError, RecursionError):
        return False, ["Compatibility receipt rejected"]
    return True, messages + ["NONOFFICIAL compatibility Full gate passed."]


def main():
    if sys.argv[1:]:
        print("Unexpected arguments")
        return 1
    passed, messages = evaluate_compatibility(
        os.environ.get("DOC_CI_NEEDS_JSON"),
        os.environ.get("DOC_CI_COMPANION"),
        context_from_env(),
        os.environ.get("GITHUB_REPOSITORY", ""),
        os.environ.get("GITHUB_WORKFLOW_REF", ""),
    )
    print("\n".join(messages))
    return 0 if passed else 1


if __name__ == "__main__":
    raise SystemExit(main())
