# REL-75.5C.2 — Windows 2025 CI Compatibility Verification (2026-11-29)

**Owner authorization:** implement REL-75.5C.2, compatibility experiment only. C.1 #199 reviewed source `28d77050f15cefecd9929c6b87b868051ba0ae9b`, [independent disposition](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/199#issuecomment-7255306828). C.1 remains frozen evidence, no merge/rerun; 24/24 valid cold cells, 22 READY / 2 failed, Windows2025 12/12 at 4K (18/18 including #190). Windows2022 10/10 at 4K, 0/2 at 8K: one corroborated SQL5178 file-sector mismatch, one unresolved 5173. No matched Windows2025 >4K sample; not proof of causal remediation. #197/#198 mount route remains rejected, no diagnostics expansion.

**Baseline:** main `16b549a780ad3288b56a0738898466766e77a660`. This is a separate draft, **NONOFFICIAL / NO_MERGE_INTENT**. Main and existing required workflow files unchanged. Do not merge experimental workflow copies. Owner must separately authorize any default runner switch after evidence review.

## C.2a — Explicit runner/engine policy

- Existing `Initialize-LocalDb.ps1` default Legacy15 remains unchanged in behavior, sequence, 60s deadline and classified readiness retry. Explicit Win2025LocalDb17 requires hosted Windows PR execution and actual build 26100. No automatic fallback. LocalDB target remains MSSQLLocalDB; no nonhosted invocation, install, reset, shutdown, registry, ACL, mount, reboot or geometry filtering.
- Candidate reads sole registered SQL Server 2025 17.0.x.y inventory and matches executable file version before any mutation, including warm path. Validate create/start response, exact instance metadata and exact SQL SERVERPROPERTY ProductVersion + IsLocalDB + master. Preserve original native exit/error/deadline classification, raw-free receipts and legacy diagnostic outputs. All existing scratch ownership/nonce protections untouched.
- Policy-specific mock regression suite covers cold and warm success, wrong runner/event/host/target, invalid inventory, wrong launcher/instance patch, create failure/family and SQL readiness mismatch. Original Legacy15 regressions retained unchanged.

## C.2b — Dedicated cold/warm witness

`rel755c2-bootstrap.yml`: fixed one fresh Windows2022 control and one fresh Windows2025 candidate, one cold create, same-runner warm verification with no create/start. Source-bound original receipts and SHA256 summary. No rerun or substitution on failure; retain diagnostics. Parity plan proves base and checkout, unchanged canonical workflows and business/runtime trees. Geometry/root-cause coverage remains C.1 scope, not inferred from runner labels. C.2 is compatibility, not another sector matrix.

## C.2c — Full compatibility CI

Eight PR-only non-gating workflow copies with distinct workflow and job display names:
- APP-00A foundation (core_sql, web_sales, app03, distribution and aggregate).
- B.3 Identity, B.4 Tenant, B.4 Web, B.5 Authorization, B.6 Policy, B.7 Recovery, B.8 Audit.
- The two all-Ubuntu canonical workflows (B.2 and Security) run unchanged on the same PR, completing the ten-workflow-equivalent scope.

Exact text projection test requires only changes to name, PR trigger, Windows2022 to Windows2025 explicit policy argument, and candidate-only companion verifier entrypoint. The candidate verifier binds the actual rel755c2 workflow path, reuses the unchanged canonical exact dependency/receipt evaluator, and rejects Light. Retain every original job ID, dependency, classifier, command, condition, timeout, test assertion and artifact upload. Thirteen Windows job definitions in the copies (eleven Full workers, two Light-only workers expected skipped). Ten SQL bootstrap jobs; APP-00A core also has warm check. No replacement of required checks; original 10 workflows execute independently on the same PR with Legacy15 defaults. Candidate Full route, all expected jobs, original SQL oracle, two tenants, recovery, browser, auth, backup/restore, PWA and security evidence must be checked on exact source/workflow and attempt. A green candidate is not a substitute for an original failure; distinguish environmental/control versus candidate regressions.

## C.2d — Decision gate (pending independent review)

1. Verify base/head and all workflow parity, hosted regression results and cold/warm receipts.
2. Independently review exact attempt raw artifacts and original expected SQL/browser/security evidence; confirm Full route and permitted Light skips only. Retain all failure signatures. Compare control required CI separately.
3. If all candidate checks succeed, recommend Windows2025 as a runner policy candidate, not proven prevention of all 5173/5178, HTTP timeouts or physical PREPROD. Missing/failed/partial evidence remains blocked. No automatic policy adoption; propose a separately scoped production-CI configuration PR only after Owner authorization.
4. Official REL-75.5 matrix NOT_RUN, REL-75.4 59/60 incomplete, G75-02 and Issue #75 OPEN. No runtime/application/locked business changes, no gate waiver, no default switch.

Status at source creation: SOURCE_CANDIDATE / HOSTED_VERIFICATION_PENDING / NO_MERGE_INTENT.


## Independent review disposition (initial HEAD 5cad81ba)

- F200-01: seven companion aggregate gates rejected the experiment workflow path (identity mismatch); execution workers passed. Corrected via a dedicated compatibility-only wrapper and exact projection/regression tests, leaving canonical gate code untouched.
- F200-02: standalone receipt verifier accepted missing/reordered pre-readiness stages and did not check launcher identity. Tightened exact stage order and tool version with negative tests; original receipts retained.
- Initial attempt 1 remains frozen: standalone run 46259818679 passed; candidate APP-00A 46259818629 failed D3-14/A (3-second HTTP timeout), canonical B.7 46259818565 failed LocalDB InstanceStartFailed. Neither is waived or attributed to Windows 2025 without causal evidence. No runtime changes, no automatic retries or gate relaxation. New HEAD needs independent complete compatibility and canonical CI with raw evidence before any recommendation.
