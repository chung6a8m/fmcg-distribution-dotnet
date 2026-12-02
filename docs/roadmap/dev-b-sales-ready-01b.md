# DEV-B-SALES-READY-01B — B-lot quota, opening, load and no-sale exit

Status: **PARTIAL_SOURCE_CANDIDATE / NO_NEW_B_WRITE_ADMISSION / FULL_CI_PENDING**.

Base main `7fa1b2fdc199e2243c05634e655009d615dbd154`. [B01A exact-main closeout](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/225#issuecomment-7337461938) supersedes the historical blocked header without rewriting failure history. [Main APP-00A attempt 2](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46815617980/attempts/2) and nine companions succeeded; retained B01A raw feature evidence and fresh C.6/F04/PWA evidence were verified. Original attempt 1 failure remains unresolved. Parent [B roadmap](dev-b-sales-ready-01.md).

## First source slice: no-sale exit guard before opening quota/load admission

- Use the existing typed F03 right/manifest/ledger proof, D3 return transaction and immutable App03LotUnload and D3BQuotaRelease. No migration or duplicate ledger. No AReservation for B.
- Plan each B-held lot as never-loaded = held - loaded and returned = loaded. Sum matches granted and load totals; disallow negative, fractional, duplicate, unknown or cross-right lot, consumed quantity and existing release. Expired lot is not filtered out of physical return.
- In the integrated business-day settlement profile, detect tracked B even if holds are missing. D3 rejects a tracked B sale or invalid lot lineage before posting. After existing D3 writes, independently compare exact returned lot quantities and manifest binding plus quota release totals in the same transaction; mismatch rolls back the operation. Legacy non-lot B and A paths remain unchanged.
- The existing two-tenant relational lineage fixture now calls the real source-bound planner and asserts 3 held / 2 loaded / 1 never loaded / 2 returned. It is not a public quota/load/unload transaction. New pure tests freeze the 5/4/1 no-sale case, quota-only, fully loaded and invalid facts.
- No new public route, feature flag, catalog change or B sale lane. B01A read-only precheck remains bWriteEnabled=false. Do not use SQL fixture results to claim B01B E2E or open the persistent Owner session.

## Remaining within B01B (not implemented)

1. Shared warehouse free-lot projection for committed B release (prove per-lot return/never-loaded from immutable D3 evidence, distinguish physical and allocation-only effects, preserve expiry/QA/held and A successor math). Verify before quota/load admission; reconcile with owner/close readiness and main pool proofs.
2. D1 grant with exact committed pair, source-bound FEFO B hold, same allocation and lot fences as A, independent negative matrix and original command recovery.
3. Explicit vehicle opening 0/0 for the B right; shared valid A opening may be reused, no reset, no synthetic lot opening. D1 partial load by own B hold and exact manifest, current assignment and business day, no posting.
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

Expected release 5 = 1 never-loaded + 4 returned, exactly one D3 source, 0 AR/COGS/cash and peer unchanged. No public write until evidence proves complete exit. This PR is deliberately incomplete: source slice only, no B01B closeout, no B01C, no physical/PREPROD/production acceptance. Local clone/SDK/Windows LocalDB unavailable; all new tests require hosted execution.
