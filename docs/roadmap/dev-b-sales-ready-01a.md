# DEV-B-SALES-READY-01A — source candidate and verification contract

Status: **DRAFT / SOURCE_CANDIDATE / NOT_VERIFIED**. Base main `f75e1fb6e2f7867a579a25809cef7a1ec317280b`; [Main Full CI attempt 2](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46666121840/attempts/2) succeeded. Preserve [attempt 1](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46666121840/attempts/1) APP-05.3 failure and original bounded-rerun disposition; not a root-cause closeout. Parent: [B roadmap](dev-b-sales-ready-01.md). PR #225.

## Boundary

- Read-only GET `/api/synthetic/app02c3/b-readiness?warehouseId=...&tripId=...` in integrated synthetic APP-03 field/settlement/F03 business-day profile. Existing signed warehouse identity/current SQL role; when trip supplied, current C3TripWriter and current prepared business day/vehicle; tenant-bound joins. No-store; no command ID or business effects.
- Expose committed receipt → A stock-ready lineage, EA/step 1, physical Q/V, pool total/allocated/free, FEFO available lots and expiry, opening presence, asOf/business date and reasons. Missing facts are not zero. `bWriteEnabled=false` even for PRECHECK_PASSED; do not expose B quota/load/sale or treat the read as admission.
- Reuse one warehouse free-lot equation in the existing A allocator and B witness. Keep A reserve lock and FEFO order/eligibility; B read reconciles all signed free quantities, even expired, separately from eligible positive unexpired quantity. Only released QA returns enter free stock. No changes to schema, migrations, CI gates, business baseline or D1/D2/D3 fences.

## Consumer audit and B01B design handoff

| Consumer | Existing contract | B01A disposition / follow-up |
| --- | --- | --- |
| App02DevF03Lots / PlanLotHold | receipt basis/opening minus holds, released returns, APP05 closure/transfer; FEFO | Shared warehouse read; original A allocation lock, step check and FEFO filter unchanged. |
| ReadHeldLots / ReadLoadedLots / PlanLotLoad / PlanLotIssue | right/manifest IDs; A line step, reservation binding and A issue selection | Do not pass B to A-specific helpers. Before B01B/B01D extend typed source checks and right/manifest binding; no synthetic A reservation for B. |
| App02d1GrantRoutes / App02d1LoadReads / App02c3Load | scoped writer, quota source, APPLIED command, source+ledger/right identity | Preserve old fences; B01B must bind committed pair and source to B right, lock same SKU/location before FEFO, enforce exact 0/0 vehicle opening and partial-load conservation. |
| App02d2Reads / App02d2Posting / App03FieldB | D1 quota source, field assignment, legacy non-lot gate | Unchanged. B01D only after B01B/B01C; issue FEFO inside B's loaded right with server-approved B policy and atomic posting. |
| App02DevF05Returns / App05AFulfillment.Lots / App05CloseReadiness.Sql / App03OwnerReport.Sql | QA release; A remainder and held transfer; trip closure and report projections | Preserve current A-only and legacy B contracts. B01B needs independent per-lot release/return effects and report/readiness reconciliation before exposing any new B write. |

B01B acceptance design: quota 5 on eligible lots, load 4, leave 1 held warehouse. Unload 4 in the no-sale exit; release the never-loaded 1 and returned 4 exactly once, with source-bound immutable right/manifest/lot records. Physical return restores warehouse Q/V and pool; never-loaded release only changes allocation. Expired returned lot remains physical but not FEFO-eligible; unreleased QA stock never becomes eligible. Future sale case (B01D): issue 2 of 4, return 2 and release 1 never loaded, total released 3 and issued 2, no double release. Reconcile source, movement, pool, lots, rights and report under one transaction and original-command replay; preserve unrelated A and peer tenant. No schema or command admission approved by this design.

## Verification candidate (not results)

- Unit rules: invalid/missing facts, step/profile, gift, pool/lot drift, expiry boundary, nonpositive lot, trip/opening state.
- Existing guarded APP-03.2 receipt checkpoints extended: receive-only 4 EA/54000 VND blocked without pool; browser-created promoted 2 EA/20000 VND with assigned trip and absent opening, GET only; journey A hold 1 out of 3 EA/36000 VND leaves 2 available, then A Load leaves 2 EA/24000 VND with 0 allocated and opening present. Existing raw SQL expectations independently compare custody; precheck snapshots compare both tenants before/after. Finance, peer, invalid warehouse, removed trip assignment and revoked warehouse grant denied. Existing regression suite must remain intact.
- Pending final-HEAD independent review, Full CI, raw SQL/Playwright/checkpoint review. Second-tenant public creation and natural day rollover now have a dedicated 5 EA/50000 VND SQL checkpoint: 2 expire between day 1 and day 2, eligible stock falls from 5 to 3 with unchanged pool/physical; QA location is rejected. Actual unreleased/released QA quantities for a promoted SKU and typed shared B right/manifest/source helpers beyond this warehouse-read extraction remain open acceptance gaps. Do not close B01A or begin B01B before addressing roadmap exit; no physical PREPROD/production claim.
