# DEV-B-SALES-READY-01B — B-lot quota, opening, load and no-sale exit

Status: **SOURCE_CANDIDATE / INTERNAL_VERIFIER_ONLY / FULL_CI_PENDING**.

Base main `7fa1b2fdc199e2243c05634e655009d615dbd154`. [B01A exact-main closeout](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/225#issuecomment-7337461938) supersedes the historical blocked header without rewriting failure history. [Main APP-00A attempt 2](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46815617980/attempts/2) and nine companions succeeded; retained B01A raw feature evidence and fresh C.6/F04/PWA evidence were verified. Original attempt 1 failure remains unresolved. Parent [B roadmap](dev-b-sales-ready-01.md).

## First source slice: no-sale exit guard before opening quota/load admission

- Use the existing typed F03 right/manifest/ledger proof, D3 return transaction and immutable App03LotUnload and D3BQuotaRelease. No migration or duplicate ledger. No AReservation for B.
- Plan each B-held lot as never-loaded = held - loaded and returned = loaded. Sum matches granted and load totals; disallow negative, fractional, duplicate, unknown or cross-right lot, consumed quantity and existing release. Expired lot is not filtered out of physical return.
- In the integrated business-day settlement profile, detect tracked B even if holds are missing. D3 rejects a tracked B sale or invalid lot lineage before posting. After existing D3 writes, independently compare exact returned lot quantities and manifest binding plus quota release totals in the same transaction; mismatch rolls back the operation. Legacy non-lot B and A paths remain unchanged.
- The existing two-tenant relational lineage fixture now calls the real source-bound planner and asserts 3 held / 2 loaded / 1 never loaded / 2 returned. It is not a public quota/load/unload transaction. New pure tests freeze the 5/4/1 no-sale case, quota-only, fully loaded and invalid facts.
- No new public route, feature flag, catalog change or B sale lane. B01A read-only precheck remains bWriteEnabled=false. Do not use SQL fixture results to claim B01B E2E or open the persistent Owner session.

## Continuation source slice and remaining verification

1. Shared free-lot projection now restores only a committed full no-sale B release, with existing main-pool ledger/command proof and exact per-lot/manifest proof. A, A successor and B readiness use the same release math only in the business-day settlement schema. Invalid release blocks allocation. Expired returned stock is not FEFO-eligible.
2. Internal `GrantB01BQuota` reuses D1 source/right/command/ledger and the existing allocation lock, tenant receipt gate and lot fence; exact committed warehouse/SKU pair, EA/step 1, single unit, non-gift and full pool/lot proof; no public legacy route change.
3. Internal `OpenB01BVehicle` writes an immutable command/right-bound zero snapshot and balance, no posting; `LoadB01B` reuses D1 partial load with exact B right/manifest/lot proof and explicit opening. D3 quota-only exit permits missing vehicle custody only if absence is proven; no implicit zero opening. Both commands keep normal D1 outcome lookup; distinct hash domains prevent legacy write replay substitution. Internal entry requires IntegrationTest + App03:B01BVerifier, guarded successor/settlement/business-day profiles and existing nonce and role checks; normal launcher and all HTTP write routes unchanged.
4. Dedicated isolated verifier using public catalog/receipt/promotion and existing guarded command services, including all no-sale exit paths. Keep new B writes unavailable outside verifier until all gates pass.
5. Raw SQL receipts on both tenants with fixed expected values before execution, no financial effects; verify concurrency with A/receipt, rollback, UNKNOWN/replay, revocation, Stop/Resume, zero/expired/QA, legacy regression, and independent final-HEAD Full CI.

## Frozen no-sale acceptance values (not observed)

Per tenant warehouse 10 EA / 120000 VND (EARLY 4, LATE 6), A holds 3 EARLY, B quota 5 (EARLY1/LATE4), B load 4 (EARLY1/LATE3); no A load in this isolated exit fixture.

| Stage | MAIN Q/V | Vehicle Q/V | Pool on hand/allocated/free | B held/loaded | A held |
| --- | --- | --- | --- | --- | --- |
| Before | 10/120000 | 0/0 | 10/3/7 | 0/0 | 3 |
| B grant | 10/120000 | 0/0 | 10/8/2 | 5/0 | 3 |
| B load | 6/72000 | 4/48000 | 6/4/2 | 1/4 | 3 |
| D3 no-sale exit | 10/120000 | 0/0 | 10/3/7 | 0/0 | 3 |

Expected release 5 = 1 never-loaded + 4 returned, exactly one D3 source, 0 AR/COGS/cash and peer unchanged. No public write until evidence proves complete exit. This PR remains a source candidate, not an accepted increment: no B01B closeout, no B01C, no physical/PREPROD/production acceptance. Local clone/SDK/Windows LocalDB unavailable; all new tests require hosted execution.

## Internal command journey verifier (2026-12-02)

- Historical HEAD `0d86ec039b12bf6048f05ea59033e640bb837872`: [APP-00A](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46831377045/attempts/1) core_sql 696/696 succeeded and web_sales succeeded; distribution failed in D.2 incomplete/failed case evidence. Nine companion workflows succeeded. Preserve that failure; no causal conclusion or timeout/test/CI relaxation.
- Hardened admission for the internal verifier: a trip with B lot quota needs D3 cashier scope and one shared warehouse anchor; other verifier-mode allocations cannot introduce another warehouse after B lot hold. Current role, assignment and existing business-day guards remain. D3 with B lots must prove the actual vehicle opening if present; never-loaded-only still permits absence. The verifier-mode A/legacy B allocation acquires the same tenant receipt gate before command/stock locks, so the test cannot introduce an unfenced A/B allocation path. Not a production lock design.
- New mandatory .NET theory runs on isolated nonce-owned LocalDB pairs for tenant A and tenant B, using actual catalog/receipt/promotion/commercial/A reserve and B command services (not HTTP/UI claims). Fixed raw SQL checkpoints before/after quota, opening, partial load, return and quota-only exit; two competing quota requests; legacy/disabled/wrong-role/unassigned/stale/fraction/over-quota negatives; real SQL fault after stock movement, exact digest and original-command lookup/retry; new service instance durable read and replay; role revocation; new-trip reuse and expiry; D3 report and peer digest. Raw receipt `DEV_B01B_SQL_JOURNEY_V1` includes expected/actual/diff, IDs, source/workflow SHA and attempt, partial comparisons retained on failure.
- Pending hosted execution and independent raw review. Real HTTP lost ACK, browser UI, OS restart/Resume, actual A-vs-B/receipt race and all remaining matrix cases are not claimed by this test. New B writes remain internal-only; no B01B closeout or B01C.

## Independent review round F227 (2026-12-02)

Reviewed `bb33b46f620944b5ca41219d9e3186bc4fac61ab`: [APP-00A](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46834280829/attempts/1) all six jobs and nine required companion workflows succeeded. Raw [core artifact 15582790237](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46834280829/artifacts/15582790237) SHA-256 `1423ec887a254280b05fc77dafb0b9bb77f54d2151438f4e4a2ba58e9d8560c9` verified from ZIP bytes. TRX 698/698, two B01B JSON receipts complete, 120/120 comparisons per tenant, source/workflow/run/attempt agree, distinct owned fixture nonces, both rollback error 51998 with equal digests, peer digests unchanged. Prior distribution failure remains historical. Non-gating REL-75.4 run 46834280901 failed; no causal inference or waiver. These are predecessor-HEAD observations only.

- F227-01 (P1): one-warehouse exit guard previously omitted APP-05 successor reserve, transfer and C3 materialization; pending transfer from another warehouse could also predate B quota. Shared guard now considers unmaterialized transfers, is called by all these paths and remains inert when no lot-B right is present (except explicit new B admission). In verifier mode successor writes join the same tenant receipt gate before trip/stock locks. Negative test uses an independently created and promoted second warehouse/SKU plus the shared guard against a real held B right. Full successor HTTP scenario still required before user-facing admission.
- F227-02 (P2): shared positive-only A lot filter could mask a negative lot after proven B release; fail closed when a released-B pair has negative adjusted availability. Retain original behavior for pairs without B releases. B readiness retains signed quantities.
- F227-03 (evidence): original tests covered partial and quota-only actual exit, but not full-load expired-at-return or late D3 rollback. Added actual late trigger fault 51997, digest/UNKNOWN/retry, full load of six LATE then business clock past expiry, return six/72000 and free seven / eligible zero. Two added fixed SQL checkpoints per tenant (now 160 per tenant, 320 total expected). Public HTTP lost ACK, OS Stop/Resume, actual directed A-vs-B/receipt contention, full APP-05 mixed scenario remain pending; no PASS claimed from source.

No public B lot admission, no merge, no B01C. Final HEAD requires fresh Full CI and raw review.
