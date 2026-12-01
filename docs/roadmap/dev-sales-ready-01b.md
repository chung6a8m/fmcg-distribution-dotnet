# DEV-SALES-READY-01B — A commercial configuration

Status: SOURCE_CANDIDATE / HOSTED_VERIFICATION_PENDING. Scope: APP-03 synthetic/nonproduction. Predecessor: DEV-SALES-READY-01A, PR #221. This document is not an Owner decision or a production admission.

## Contract and scope

Use the existing C2CommercialPolicy, F04PricePlan and F04PlanQuote records and existing Confirm path (see app-02c2-confirm-reserve.md and app-02-dev-f04.md). No separate price calculator, direct financial posting, reserve, vehicle opening, B quota, invoice or real provider. The existing A confirmation and stock/lot/FEFO checks remain authoritative.

- New configurations are limited to active customers whose prior quote/plan history is empty or belongs to committed 01B approvals, and active SKU with committed A stock readiness (excluding gift SKU where applicable). Legacy and B/mixed plans are not edited by this increment.
- A Sales actor proposes a complete version: exact Customer/SKU, VND base-unit price, explicit tax mode/rate, whole-VND order discount, payment days (0–365), per-order value cap, UTC half-open interval, seller zone Asia/Ho_Chi_Minh. All values are explicit; zero is not a default. Per-unit discount remains zero under F04. Cap is not a customer balance/credit facility.
- Separate synthetic checker actor app03-commercial-checker with current tenant-scoped commercial_checker grant reviews the immutable proposal/hash. This is a narrow DEV technical role; no Sales, CASE, accounting or production authority is inferred. The one-time owned migration seeds the grant; Resume must not re-enable a revoked grant.
- Pending proposal does not populate quote/plan tables. Approval atomically commits C1 outcome, immutable approval, approved C2 quote versions, F04 plan and exact quote links. Maker and checker must differ, and scope/version/time must still be valid. No backdating; next version must retain the complete previously configured SKU set. Future/expired and stale plans remain governed by the existing C2/F04 rules.
- Outcome lookup/replay is tenant/actor scoped; same original command/body replays, changed body conflicts. UI retains unresolved request and does not auto-resubmit. No offline write.

## Use on the laptop after review and verification

Start or Resume the existing APP-03 run, using scripts/Run-App03Dev.ps1 and its existing session arguments. With Sales/source credentials open /work/commercial-a (Giá và điều khoản A); select eligible customer, fill every commercial field and submit a proposal. In the DEV launcher select commercial-checker to obtain the separate checker credential, open the same workspace, review the exact proposal and approve. peer-commercial-checker is the independent peer-tenant test credential. Switch back to Sales and create/Confirm an A order. Confirm may still reject for existing policy, stock or other business requirements; no bypass of Load readiness.

## Evidence and gates

Migration 202611300004 is a forward-only APP-03 sidecar for proposal, approval and checker grant. Existing profile migration tests, predecessor upgrade and readiness oracle are extended; locked business baseline and existing CI gates are unchanged. The APP-03 session verifier replaces the old test-only direct SQL price fixture for its isolated A case with public propose/approve operations. It checks explicit missing-field denial, role and peer denial, hash/version binding, replay/conflict, no pre-approval policy effects, approved quote/plan values by direct SQL, stock/ledger/peer invariants, existing Confirm/Reserve/FEFO and Stop/Resume evidence. New checkpoints 16/17 hold source IDs and comparison data.

Required: review independent of author; Full CI on exact final HEAD; inspect raw receipts for new checkpoints and retained regression results. Browser verification of the new workspace and predecessor upgrade from the actual 01A binary must be separately established before claiming full acceptance. No local SQL execution or physical verification is claimed by this source candidate. Do not merge or mark accepted without evidence.
