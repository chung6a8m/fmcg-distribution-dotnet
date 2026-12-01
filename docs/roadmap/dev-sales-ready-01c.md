# DEV-SALES-READY-01C — A sales journey on user-created data

Scope: APP-03 / SYNTHETIC_NONPRODUCTION. Source candidate; independent review and hosted evidence pending. Baseline main `3a9ff7adecb5d1ccf990ac4618beaa2cd0f14a0b`: PR #222 merged and all ten main workflows passed on attempt 1 ([APP-00A](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46570804428)). Retain existing reliability debt. Owner asked to implement 01C; the prior proposed outcome is SKU, customer, warehouse, receipt, stock readiness, approved price, A order, reserve, Load, delivery and AR on the same data. This is not a production/Pilot/EV/P0 authorization.

## Narrow preparation contract

The existing C3 Load must still reject a missing physical opening; 01A's negative oracle remains mandatory. A separate explicit warehouse action in the existing Load workspace prepares only the trip's active VEHICLE and a SKU of an eligible, committed A reservation from an authentic 01A stock-ready pair. No arbitrary quantity, amount, tenant, vehicle or SKU may be supplied. Only 0/0, no fake F03LotOpening, warehouse pool, B quota, source or ledger posting. The existing current SQL warehouse grant and C3 trip assignment, prepared current-day trip, existing C3 eligibility, promoted pair lineage, no preexisting opening/balance/pool/lot opening, and explicit confirmation are checked inside the serializable command transaction. Shared APP03 receipt/load tenant gate and existing trip lock order are retained. Existing command hash, scope, actor, and exact replay/outcome rules govern this new request; the immutable opening SnapshotCode identifies the BusinessCommand row. Existing opening, including nonzero balance, is never reset; a new request cannot reopen it. No migration or new role; other profiles cannot use the writer. Existing C3 Load and C4 posting remain authoritative.

UI: in /work/load the eligible line exposes a separate unchecked confirmation and action. Preserve unresolved exact request by existing actor/tenant/session pending storage, recover via original C3 outcome or exact replay. Do not send Load automatically. No offline writes. No new dependencies or theme.

## Acceptance

Use a newly created catalog/receipt pair, promoted stock, new customer and explicit approved C2/F04 quote/plan. Verify missing opening denial, current warehouse/trip authority, explicit confirmation, peer/role fences, same-ID replay and conflict, no mutation of old opening or financial state. Real Load then Delivery, with independent SQL comparisons of physical custody, FEFO, cost, frozen terms, AR, source/ledger, peer digest and replay/Resume. Retain all prior receipts, original test cases, business snapshot and CI gates. No production or physical acceptance. Full CI final source, independent review of raw SQL/browser receipts and separate main receipt required.

### Candidate evidence added to existing Full APP-03.2 verifier

The existing 01A and 01B checks are preserved, including the original reserved pair, missing-opening denial and commercial/stock Resume checks. The independent 01C journey uses the separate RACE pair, created through the real SKU/warehouse/receipt/promotion APIs with 3 EA / 36,000 VND after the existing receipt/promotion race. New customer and checker-approved policy use explicit 20,000 VND, zero tax/discount, seven-day terms. Browser uses the existing load workspace to lose the original opening ACK, reload, disable recovery offline, then lookup without a second POST. The verifier checks exact replay and conflict, role/peer/invalid right and unconfirmed denials, duplicate opening, original command row/actor/scope, immutable 0/0 and unchanged posting facts.

| Checkpoint | Independent expected values |
| --- | --- |
| 19-01c-vehicle-opening | Warehouse 3/36,000, allocated 1; vehicle missing then 0/0; no new source or ledger. |
| 20-01c-load | Warehouse 2/24,000, pool 2/0; vehicle 1/12,000; exactly paired physical ledger legs, source-bound lot; no AR/delivery/B. |
| 21-01c-delivery | Warehouse 2/24,000, vehicle 0/0; fulfilled order, AR 20,000 due +7 days, COGS 12,000; four exact ledger effects, lot issue and source, peer hashes unchanged. |
| 22-01c-resume | Same raw custody, delivery, AR and ledger; revoked warehouse lookup/replay denied. |

Hosted execution is required to verify these expectations, including real Chromium and raw receipt contents. The new browser case covers the new opening UI; prior suite covers general Load/Delivery UI, whereas new SKU Load/Delivery is driven via public HTTP. The full user-created journey is not yet a single UI-only acceptance; do not conflate this candidate with that evidence. No new migration, no scope or gate waiver.

### Independent review follow-up

F223-01 (verification gap): the original denial probes did not isolate current C3 trip assignment from warehouse role, and raw checkpoints omitted observed denial statuses, exact opening row-count deltas and post-Resume ledger rows. Strengthen the existing scratch verifier with assignment-only revocation/restoration (new command, replay and lookup must all be 403 while warehouse role remains active; command/domain digests unchanged), cross-role/peer lookup, exact +1 opening and balance rows, browser counters/flags, and actual reopen/Resume opening and ledger witnesses. No runtime or CI policy changes. Original candidate APP-03 run `46581279193/1` provided checkpoints 19–22 and browser JUnit; core SQL failed LocalDB bootstrap before SQL tests. These are historical partial results; final-HEAD Full CI and raw re-review remain mandatory.

## Proposed next DEV track — Module B

See [DEV-B-SALES-READY-01](dev-b-sales-ready-01.md) for the proposed expansion of B on self-created stock and lot provenance. It is a separate contract/roadmap, not B admission by 01C or a change to the A acceptance scope.
