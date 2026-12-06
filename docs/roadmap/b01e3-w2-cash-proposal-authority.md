# B01E.3-W2 — Cash proposal & independent checker authority

**Status:** SOURCE_CANDIDATE / FULL_CI_AND_INDEPENDENT_RAW_REVIEW_PENDING / CASH_CHECKER_OWNER_DECISION_REQUIRED / OWNER_LOT_WRITE_DISABLED.

**Base:** W1 merged main aead98de2ac61ff15be0959719131903a0915d7c. Scope: synthetic DEV, ordinary APP-03 successor executable explicitly nonce-qualified in IntegrationTest. This is not authorization for normal independent cash verification, B lot sale, Pilot, PREPROD, production, or real-money operations.

## Scope implemented

- A signed currently assigned Sales Trip Writer selects an original immutable C1-to-D2 W1 address binding for their exact trip/customer/selection/outlet/snapshot. The user enters strictly positive whole-VND cash amount and explicitly checks **counted** (unchecked by default).
- The new ordinary API prefix **/api/synthetic/app03/b-cash** is mapped only in the nonce-qualified APP-03 host. GET trips, GET a trip's scoped bindings and original proposals, POST proposals and GET original command outcome are allowed; **no verify/approve/sale route is mapped**.
- POST reuses original B01E3_CASH_PROPOSE C1 transaction, SHA-256 canonical request hash, serializable lock/idempotency, current actor/tenant/trip checks and the original one-to-one evidence reference. The only new business row is **VerifiedCashEvidence PENDING** with **VerifiedBy NULL**, not a verified receipt or payment.
- The new **/work/b-cash** screen is gated by ownerBCashProposal and signed Sales; remembers original CommandId and full body before POST, supports explicit original GET and exact same-ID replay after lost ACK, never auto-retries or creates business writes offline. A new browser after Stop/Resume reads the original PENDING row without POST.
- Session exposes **ownerBCashChecker=false**, and catalog reports **checkerAuthority=OWNER_DECISION_REQUIRED**. Accountant, Cashier, Owner, Commercial Checker and general Finance roles do not implicitly gain checker authority. The isolated executable's verification endpoint remains isolated.

## Open Owner decision (not implemented)

The locked role contract specifies Trip Writer, Accountant, commercial review and independent Cashier AP-06 custody handover, but does not approve the **independent pre-sale cash witness verifier** and its ordinary live assignment scope. Before introducing ordinary verify or VERIFIED transitions, Owner must explicitly decide:

1. Which dedicated grant/assignment authorizes pre-sale verification, whether trip-scoped or tenant-wide, and how revocation is checked at transaction time.
2. What independent actual-count/source evidence, expiry and correction criteria apply and who may revoke approval.
3. How the later B sale consumes approved witness exactly once, with original actor/tenant/trip/customer/binding/amount/currency/hash, non-self verification and safe recovery.

Existing isolated synthetic Accountant-based verifier does **not** confer ordinary Owner authority; AP-06 cashier acceptance is a separate later custody transfer, not pre-sale payment verification. Any Owner-unapproved credit, bank transfer, overpayment, expiry or refund behavior remains unchanged and disabled here.

## Verification contract

The new **VerifyB01E3W2Cash** runner creates two fresh nonce-owned Windows LocalDB tenants; exercises Start, Stop, Resume and a second Stop/Resume with fresh signing credentials and the same owned databases. It creates actual C1 customer/selection and W1 D2 binding, sends original browser cash proposal with dropped ACK after commit, recovers the original in Chromium and queries raw SQL, replays the exact command, rejects same-ID changed amount, rejects cross-tenant and wrong-trip operations, and proves ordinary/isolated checker route absence. Fresh Chromium reads original PENDING after restart without posting.

For each tenant SQL must show one source-bound proposal with original request hash, correct pending reference, **VerifiedBy NULL**, no verifier command and no CashReceipt, AR or SaleDelivery. No-effect snapshots include stock, ledger and business source tables. Peer database must have no leaked original identity. All four Chromium receipts and JUnit cases, four SQL checkpoints, 28 explicit denied outcomes and three process stages are retained along with source/check-out SHA/run/attempt. Failure receipts must be written before owned scratch cleanup. The fail-closed gate is **tools/verify_b01e3_w2.py**, with negative-mutation tests that reject fabricated VERIFIED, checker grants, wrong amount/hash/source, duplicated money and ledger/AR effects.

APP-00A keeps all predecessor W1, B01D/E1/E2 and original approval gates; it adds mandatory W2 runner, independent Python gate and artifact upload on failure. No SQL migration, business snapshot, isolation/timeout/retry weakening, or default lot-write admission.

## Independent review: F236-02 — Checker-route absence probe

On W2 first compiling HEAD `c9a6d08`, APP-00A app03 failed with `W2 containment failure isolated-checker-absent: 200` (run 47589647870). The test sent a **GET** to `/__b01e3-witness/verify` through the Vite web URL. The canonical Vite config proxies `/api` but not `/__b01e3-witness`; Vite's SPA fallback can return index HTML with HTTP 200. That is a false test route probe, **not evidence that ordinary Kestrel mapped a checker endpoint**.

The review fix sends malformed **POST** bodies directly to the owned loopback Kestrel URL for both ordinary `/api/synthetic/app03/b-cash/verify` and isolated `/__b01e3-witness/verify`, using a signed Sales/tenant-scoped Accountant probe respectively. A mapped endpoint would reject the malformed contract with a non-404 status; an absent API route must return 404. Raw denials now record both `method` and `transport`. The Python gate rejects checker-absence receipts unless both are `POST / API_DIRECT` on the exact route, and three independent negative mutants detect downgraded GET, Vite fallback or wrong-route probes.

This addresses the testing weakness without adding any ordinary checker delegation, verification endpoint or business posting. Preserve earlier failure attempts. **Fix status: SOURCE_FIXED; hosted W2 and Full CI verification remain mandatory.**

## Independent review: F236-03 — Exact raw W2 provenance

On source `e7e50e2`, APP-00A run 47592769956 completed with 9/10 required workflows successful and 837/837 .NET tests passed. All LocalDB bootstrap workers succeeded. APP-03.2 failed before W2 at the existing concurrent `PromoteSalesStock` scenario (3-second HTTP timeout; cancellation in `ReadSalesReadiness`). The production method and predecessor harness are byte-identical to W1 main. The immediately preceding SQL error 51296 is the deliberate rollback injection, not a proven cause of the subsequent timeout. Preserve the original failed run; root cause remains unconfirmed. Do not change the timeout, retry, SQL isolation or business logic to make this predecessor green.

Independent source review found that the V1 W2 raw gate accepted the correct total denial count with one tenant missing; a replay/conflict and zero-effect assertion were also not independently reconstructable from the report. The SQL checkpoint copied subject identities rather than selecting the exact W1 command/snapshot, and counted only the original evidence reference. These are evidence findings, not established runtime money effects.

The V2 receipt records per-tenant denial stage/credential role and exact routes (still 28 probes), both original replay/conflict response bodies, all 16 before/after stock/ledger/source table digests, the actual SQL-bound W1 address identity/hash and cash identity/hash, payment method, null verification timestamp, and exact applied-proposal counts. The runner retains a pre-cleanup receipt and the post-cleanup acceptance receipt separately. The gate rejects V1 receipts and incomplete V2 inventories; negative mutants cover tenant/stage/role substitution, wrong paths, missing or changed digests, replay failures, wrong address hash, verification timestamps and duplicate applied proposals. No ordinary checker authority, payment posting, B lot sale, migration or predecessor gate changes are authorized. Hosted W2 execution and independent raw artifact inspection remain required.

## Acceptance and next step

Require hosted Full CI on **final PR source HEAD**, independent inspection of raw Chromium and SQL evidence, and findings remediation. Then merge only if gates all pass and capture a separate main Full CI receipt. W2 positive PENDING proposal cannot close full B01E.3 or authorize checker/verified money flow. The unresolved checker business decision remains explicitly **OWNER_DECISION_REQUIRED**, never silently set to Accountant/Cashier/Owner.


## Owner follow-up — W2.01–W2.03 and W3A (2026-12-06)

The original W2 checker question above remains historical context for the
**separate pre-sale verification design**. The Owner has since approved a
different **atomic writer-count** path for cash-only B sale: W2.01 Trip Writer
counts money / Cashier independently accepts the later handover; W2.02 sale
and received cash must post in the same transaction; W2.03 handover must
match the offered amount or create a discrepancy CASE. No ordinary pre-sale
independent verifier grant is introduced. The W2 PENDING command/rows and
their evidence stay immutable and **do not** become paid or VERIFIED by this
decision. W3A implementation is in
[b01e3-w3a-atomic-cash-sale.md](b01e3-w3a-atomic-cash-sale.md), while UI,
discrepancy CASE and complete journey are W3B–W3D. The earlier W2 raw review
and historical attempts are not retroactively reclassified as W3A verification.
