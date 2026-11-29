# REL-75.5C.1 — Non-mount runner/engine comparison (2026-11-29)

Status: OWNER_AUTHORIZED / NONOFFICIAL_DIAGNOSTIC_SOURCE_CANDIDATE / NO_MERGE_INTENT.

## Decision and frozen evidence

Owner directs freeze of #198 as investigation evidence, reject instance-mount and pivot to REL-75.5C.1. [Independent B.8 review](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/198#issuecomment-7255067272) and [Owner disposition](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/198#issuecomment-7255151232): #198 `1cba946d4b6ee90822e84057fae4b9c321dc5eee`, #197 `eea240c3d6d4547814eb1b6d9a86cff54eab67ff`, diagnostic run 46253126676 attempt 1 (2/2 controls READY; 0/2 mount READY, at 4096 bytes; PRE-LOG and ACCESS_DENIED). F198-01/02/03 are unresolved research limitations, deferred with the rejected candidate; no registry/token/tail enhancement, no waiver. Full CI 46253126606 9/10; APP-02D.1 HTTP timeout is separate and retained. Do not change predecessor refs, rerun or merge those PRs.

[PR #190 exploratory receipt](https://github.com/chung6a8m/fmcg-distribution-dotnet/issues/75#issuecomment-7252018917): source `0117d24800d1d73916ba766a352dba83a6d42c55`, run 46234292251/1, 22/24 READY; win22-auto 11/12, win22-named 5/6, win25-auto 6/6; all 22 READY at 4K, both failures at 8K with SQL5173/528. Association only, not the exact cause; engine/image co-vary. New independent diagnostic candidate starts from #190, not from mount work and not for merge into #190 or main. #180 V2 original native collector and #190 validator remain byte-identical. Baseline main `16b549a780ad3288b56a0738898466766e77a660`.

## Fixed first comparison

| Arm | Hosted runner | Instance | Planned fresh cells |
|---|---|---|---:|
| win22-auto | windows-2022 | MSSQLLocalDB, existing 15.x control | 12 |
| win25-auto | windows-2025 | MSSQLLocalDB, actual installed sole supported engine | 12 |

No mount, profile redirect, junction, VHDX, registry/ACL intervention, engine installation or reboot. Windows2025 is a combined runner/image/engine/bootstrap-path comparison; it does not isolate engine version from other changes. Actual image, engine and before/after same-VM physical atomicity/performance, logical/effective sizes are recorded by unchanged V2 collector, not inferred from runner label. One cold create per fresh disposable hosted runner, existing 60s budget and guarded readiness policy unchanged. No rerun/replacement/exclusion of failures or selection based on geometry. Six parallel jobs maximum. Balanced 12+12 exploratory allocation is a technical choice, not a statistical acceptance threshold. No named arm here (prior named result retained); no installation/remediation yet.

## Evidence and decision boundary

Separate workflow and artifact prefix `rel755c1`; exact source/checkout/workflow/run/attempt/arm/iteration proof, original receipt SHA-256 binding, native/legacy guards, file metadata, numeric SQL signatures, events, timeout progress and sector consistency. Preserve every failure or partial/invalid/missing cell; no raw paths, secrets or database contents. Separate statuses READY, BOOTSTRAP_FAILED, NOT_COLD, NOT_EXECUTED, INCOMPLETE. Aggregate by arm, actual image/engine and full four-sector tuple; LE_4K / GT_4K / UNVERIFIED. Unverified geometry stays incomplete. Shared geometry classes indicate coverage, not matched pairs or randomized causal comparison. Report absent GT_4K coverage explicitly even if 24/24 ready. No automatic selection or official eligibility; failed bootstrap/partial receipt makes diagnostic workflow non-success. Upload original receipts and summary regardless of job failure; export ZIPs and SHA-256 manifest before retention expiry.

Independent review must download original ZIPs, verify CRC/digest against GitHub and exact source/attempt, confirm all 24 planned cells (including failure/setup), recompute strata, analyze 5173/5178/528 and timeout classes separately. If no matched high-sector stratum, record that limitation and decide next experiment before any runner default change. If win25-auto remains viable, propose separately authorized compatibility/full-suite validation on Windows2025 with original two-tenant SQL/browser/security invariants before policy change. Required workflows unchanged, full failures retained separately; no main merge, official REL-75.5 matrix or G75-02 acceptance. REL-75.4 remains 59/60 incomplete, Issue #75 OPEN.
