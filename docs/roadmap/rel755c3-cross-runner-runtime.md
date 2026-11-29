# REL-75.5C.3 — Cross-runner Runtime Reliability (diagnostic only)

Owner authorized this increment after [PR #200 final disposition](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/200#issuecomment-7256063977).
Baseline main `16b549a780ad3288b56a0738898466766e77a660`. PR #200 source `08116800915568090c487426cfa3c78edafdfb8c` and prior experiments are frozen; no merge/rerun of those branches. C.2 candidate compatibility 9/10, original CI 9/10; finance Resume C1 session timeout and D2-09/A timeout (adjacent C2 Confirm SQL cancellation) remain unconfirmed causes.

## Scope and matrix

Eight fresh hosted runner cells: Windows 2022/Legacy15 and Windows 2025/Win2025LocalDb17 × original VerifyFinance and D2 × baseline/instrumented. One original full scenario invocation per cell, no filtering away business assertions or replacing browser/SQL tests. Initial eight cells are exploratory, not statistical assurance; extend with separately identified iterations if needed, never substitute an attempt. D2 baseline retains canonical D2 diagnostics; both D2 arms set the existing opt-in, and only the instrumented arm enables the additional D2-09 scopes. Finance baseline leaves its new witness off. Original ten required workflows still run separately unchanged. This PR is **NONOFFICIAL / NO_MERGE_INTENT**; no runner-default switch.

The candidate bootstrap script and policy mocks are copied byte-for-text from reviewed #200 source; Legacy15 default and all original startup deadlines unchanged. No install, reset, mounts, ACLs, registry, reboot, or fallback. Exact runner build, actual registered engine/launcher, cold receipt and attempt identity. Record before setup, upload on every outcome.

## Witnesses

- Finance: after original refund + SQL checks, start the existing two nonce-owned read-only observer children; cover nextday-1, nextday-2 and rollover C1 GET probes for both tenants, preserve 3 s deadline. Stop/reap before removal; original coverage verifier now recognizes app03-7. Missing later probes after an earlier failure are incomplete, not success.
- D2: add fixed D2-09-A/B scopes and origin/foreign fixture phases only with explicit C.3 diagnostic opt-in. Existing client/proxy/API correlation for C2 Confirm and other fixture routes; read-only SQL samples through the existing two-tenant observer. No command replay, no fixture edits or weakened assertion. Existing D2 investigations retain their inventory.
- Job logs contain Vite/API events; independently match each correlation ID, PIDs, route, phase and UTC with raw client pairs and bounded SQL samples. A temporal DMV bracket does not identify a unique HTTP-to-SPID or prove deadlock. Preserve SQL cancellation and missing evidence; never infer zero effects from empty comparisons.
- Cell verifier checks source, checkout, base, run/attempt, OS, bootstrap, original SQL review and opt-in witness identity. Success status is explicitly review pending, not causal proof. Failed setup/scenario or incomplete evidence cannot pass the diagnostic cell. Artifacts and raw logs remain independently required.

## Closeout gates

Review the eight exact cells including baseline failures, regression receipts, full canonical CI, original SQL/Playwright gates and raw artifacts. Identify cause or document investigation blocked; make runtime remediation only as a separate evidence-backed change. Then repeat full Windows 2025 compatibility (all eight Windows-bearing workflows plus unchanged two Ubuntu workflows, canonical control) on the approved final source. No switch, official REL-75.5 eligibility, G75-02 closure, physical PREPROD or #75 closure from this matrix. Source candidate pending hosted execution and independent review.
