# DEV-SALES-READY-01A — A stock readiness contract

**Date:** 30/11/2026. **Scope:** APP-03 synthetic/nonproduction. **Disposition:** CONTRACT / SOURCE_CANDIDATE / REVIEW_CI_PENDING. Owner requested design and implementation of DEV-SALES-READY-01A on new main in an independent PR. The exact preceding proposed scope was not recoverable; the engineering split below is deliberately conservative and does not imply approval of new commercial/authorization rules.

## Baseline and boundaries

- Main `2af0a91984d7d6420de43dc8df95b948d428dab6` includes [PR #220](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/220), reviewed source `1479e189dce20c93d2c5038cf3d623dde32a6098`, Full CI 10/10 [46444490248/1](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46444490248/attempts/1). Its independent raw review recorded real predecessor-binary upgrade, two-tenant checks, receive-only 4 / 54,000 and allocation denials. Main automatic B.3 [46460011308](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46460011308) and B.5 [46460011055](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46460011055) failed cold LocalDB bootstrap (InstanceStartFailed, NativeProcessTimeout respectively). Main Full CI is not verified. Preserve all failures and keep existing gates. Bounded product work is separate from parked reliability investigation; no main/merge waiver.
- Read [DEV-GOODS-RECEIPT-01](dev-goods-receipt.md), [APP-02C.2](app-02c2-confirm-reserve.md), [APP-03](app-03.md), [F03](app-02-dev-f03.md), [F04](app-02-dev-f04.md), [UI/UX](../ui-ux/README.md). Locked business baseline, tenant/nonce safety and online-only writes remain unchanged.
- 01B receive-only has inactive catalog-created masters, immutable readiness, zero opening and real receipt facts, no F03Unit/StockPool/StockRight. Do not change that historical evidence, reset Q/V, manufacture F03LotOpening, or infer sale eligibility from a successful receipt.
- In current [receipt SQL](../../src/FmcgDms.Api/Persistence/App03GoodsReceipt.cs), the active branch requires F03LotOpening while the receive-only branch requires inactive masters, original warehouse rowversion and no unit/pool/right. Simply enabling IsActive will break receiving for promoted pairs. C2 draft/catalog use active SKU; Confirm requires approved F04 plan and exact customer/SKU quote. B field deliberately excludes lot-tracked/F03Unit SKU. C3 may require destination custody initialization; do not let warehouse readiness imply vehicle/Load readiness.

## Proposed stock preparation scope (A only)

| State | Meaning |
|---|---|
| RECEIVE_READY | Existing 01B receive-only state; no allocation or sale admission. |
| PRECHECK_PASSED / BLOCKED | Read-only assessment at SQL asOf/business date; not durable authorization, not stock-ready and not a promise that later submission succeeds. |
| A_STOCK_READY (future write) | Explicit source-bound promotion of one isolated SKU/warehouse pair with audited base unit and allocation pool, no additional physical receipt, no right or quota. Requires reviewed writer and direct lane fences before enabling master flags. |
| COMMERCIAL_READY (separate scope) | Existing approved C2/F04 policy contract, not supplied by stock preparation. No invented price, discount, VAT, cap, terms, maker/checker or default plan. |

The Owner's continuation instruction authorizes implementing SR-03–05 in PR #221. Warehouse claim and current SQL grant authorize only this bounded transition of an isolated pair. Commercial configuration and vehicle opening remain separate; no new business policy, B admission or changes to business/.

### Precheck (implemented in this PR)

Warehouse claim AND current warehouse SQL grant in existing APP-03 business-day/nonce-bound read transaction. GET `/api/synthetic/app03/goods-receipts/sales-readiness`, no-store, no tenant selection or mutation. Read all immutable 01B readiness rows of authenticated tenant, including blocked rows. Snapshot business date and asOf from server SQL. Each row exposes readiness ID, SKU/location IDs/codes, base UoM/step, physical Q/V (nullable if missing), inbound receipt-line count, reason codes and PRECHECK_PASSED/BLOCKED.

Conditions (all required, fail closed):
1. Pair still satisfies original RECEIVE_READY predicates (including correct version, inactive masters, exact zero-opening provenance, no allocation/unit/right); successful C1 GR_RECEIVE_READY command binds actor, command and readiness ID.
2. First scope is one-to-one: no other readiness/opening/balance at either SKU or warehouse, no pool/right at either, no F03 lot opening. Reject mixed/multi-pair instead of silently making unrelated pairs active.
3. At least one real receipt line and Q>0, V>0. Current physical Q/V equals sum of immutable inbound line Q/V exactly; no use of a rounded average to compute balance.
4. Every inbound line has same UoM/step as readiness; every lot-basis quantity is positive and the exact total equals Q; no expired lot in the first promotion scope. No fake lot/opening; date from current server business clock.
5. Each line has the exact RECEIPT-IN / PHYSICAL_STOCK ledger effect, matching location/SKU/quantity/amount, source kind GOODS_RECEIPT and committed APPLIED command. No extra effects in SKU/warehouse scope.

UI: in Kho → Nhập hàng, explicit button Kiểm tra chuẩn bị bán A, compact table with status/reason, source ID, Q/V and asOf. Explicit selected-row confirmation before Prepare A stock; no offline writes or automatic re-send. Pending original payload is scoped by RunId/tenant/actor and recovered by same-ID exact replay. Clear snapshot on tenant/session, connectivity or receipt refresh; use shared controls/themes. PRECHECK_PASSED display must say still not opened for sale.

### Writer contract — source candidate

Warehouse stock preparation is distinct from Sales commercial admission; no automatic role escalation or self-approved commercial policy. On an explicit command, check exact original payload and actor/tenant (C1 pattern), readiness ID, original warehouse version and current expected Q/V; guard same ID/same payload and conflict. Acquire existing APP03:GR:WRITE then stock-allocation and F03 lot locks in consistent order; review C1 vs receipt/Reserve/Load lock order. Re-evaluate all precheck conditions under the mutation transaction (GET is never authority), reject stale state. Preserve existing receipt and opening, create exactly one factor=1 F03Unit matching readiness step and exactly one allocation pool initialized from current physical Q with allocated=0; add durable source-bound transition evidence. No physical or financial ledger effect for configuration. Ensure subsequent receipt treats promoted pair as allocation-capable via real lineage, not fake F03LotOpening; pool and custody update together. Any master activation must be atomic with eligibility fences across C2 catalog/draft/Confirm, A Reserve/Load, B D1/D2 quota and legacy routes. C3 Load remains blocked by existing PHYSICAL_OPENING_REQUIRED until a separate legitimate destination opening exists; no auto-create or bypass. Existing legacy active pairs remain unchanged. No direct SQL setup on Owner session. Rollback all on failure; no implicit retries.

### Acceptance/evidence plan

| Gate | Expected |
|---|---|
| SR-01 precheck | Actual new 01B pair at 0/0 BLOCKED (NO_RECEIPT_STOCK); after 2.5 × 12,000, exact 2.5/30,000 and PRECHECK_PASSED, still receive-only. Repeated read no mutation. |
| SR-02 precheck negatives | Independent rule tests plus API missing/withdrawn role, peer tenant, stale version, mismatched Q/V, unexpected effect, incompatible lot/step, multiple pairs, expired lot. Rule-unit tests are not SQL negative execution. |
| SR-03 writer | Real atomic transition: initial 4/54,000 → same Q/V/opening/line/ledger; F03Unit factor 1, step 0.5, pool 4/0, zero rights and quota. New receipt 1 × 16,000 → 5/70,000, pool 5/0, no duplicate opening or new fake lot opening. |
| SR-04 lanes | New SKU cannot Confirm without actual approved quote and plan; direct B quota denied, no unsupported legacy admission; after separately authorized valid commercial setup, A Reserve uses actual FEFO; C3 Load only after legitimate destination readiness, with cost and independent SQL oracle. |
| SR-05 recovery | Stale/tampered input, same ID replay/conflict, lost ACK, second actor, concurrent receipt and promotion, injected rollback, Stop/Resume, peer and unrelated effects unchanged. |
| SR-06 regression | Existing 01A/01B real upgrade and original oracles unchanged; Full CI final HEAD, raw evidence and independent review, separate main receipt. No PREPROD, EV/P0, Pilot or production claim. |

This PR extends the existing receipt browser test and preserves its original 01B receive-only pair. Hosted precheck-only source 46216a6c passed 10/10 workflows; that evidence does not cover the writer. Migration 202611300003 adds an immutable transition row with original readiness/warehouse version, actor, command, Q/V and business date. C1 exact replay, atomic activation/unit/pool, promoted receipt lineage, explicit B grant fence and UI UNKNOWN recovery are source candidates. Independent scratch verifier adds stale/peer/role negatives, controlled rollback, competing actor promotion, exact replay, 4/54000→5/70000, missing commercial policy denial, isolated test-only approved quote/plan, FEFO A Reserve and direct Load denial without vehicle opening, and resumed SQL proof. The earlier 01A predecessor upgrade now expects both additive sidecars; actual 01B-binary upgrade still needs explicit predecessor evidence. New source also adds a separate real browser lost-ACK/reload/exact replay scenario and simultaneous receipt/promotion with both legal commit orders checked. All added evidence remains hosted-pending; paired submissions do not establish a deterministic lock wait. Local .NET/Windows/LocalDB unavailable; no hosted runtime PASS on the new source claimed.

### Independent review of 78e544db — source corrections

- F221-01: Raw core TRX, run [46468651604/1](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46468651604/attempts/1), recorded 610/611 passing and the APP-05.3 ordered profile regression. Keep all six successor steps and assert all three receipt sidecars. Fixed at 879938438761c660bef491e700d779a7d26920b5; new hosted evidence required.
- F221-02: Preserve actual 01A binary proof and add actual merged 01B binary (2af0a91984d7d6420de43dc8df95b948d428dab6) in a distinct nonce-owned session. 01B receipt/opening/lot/ledger hashes must survive addition of exactly 202611300003 in both tenants; replay old readiness/receipt IDs, no automatic promotion, repeat Resume.
- F221-03: Seven SR-02 negatives run after the 01B preservation proof, against independent pairs in that hosted scratch only: changed warehouse version, mismatched value, lot opening, unexpected effect, wrong receipt step, expired lot, shared warehouse. Each actual GET must identify the reason without writes; actual POST with current Q/V must return SALES_READY_BLOCKED, one durable rejection, unchanged domain/peer rows. No trigger or constraint disabled.
- F221-04: Read-side eligibility must agree on exact committed source lineage. A fabricated transition referring to a different C1 kind/result must not expose SKU or warehouse in C2 or the pair in receipt catalog, even with a fake lot opening. The shared source joins validate both committed C1 outcomes and profile identity; the actual scratch negative is separate from a runtime admission.
- F221-05: FEFO oracle now uses two independently received lots with distinct expiries and asserts both available inbound lots and the single earlier hold. All original Q/V, zero opening, commercial fence and recovery comparisons stay unchanged.

The previous source's raw APP-03 SQL and browser artifacts (15401939520 / 15402483681) confirm SR-01, positive promotion 4/54,000, follow-on 5/70,000, A Reserve, B/vehicle denials, lost ACK and receipt-first race; they are historical evidence only. New source corrections require fresh Full CI and raw review; no gate waiver, PREPROD or production claim.
