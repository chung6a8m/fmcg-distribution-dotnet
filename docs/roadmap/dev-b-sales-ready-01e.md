# DEV-B-SALES-READY-01E — Integrated B-only and Mixed acceptance

Status: **B01E.1 SOURCE_CANDIDATE / CI_NOT_VERIFIED; B01E OPEN**.

Base: `649d2c959098fa1d9e032797faa1d237e68991a0`. [B01D exact-main closeout](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/229#issuecomment-7368592704) remains isolated synthetic DEV only. No change to locked business baseline, normal Owner launcher, production admission, operating policy, old B paths, or reliability disposition.

## Qualification slices

- B01E.1 (this PR): two tenant × B-only / mixed-held isolated Kestrel journey. New SKU, MAIN, receipts (EARLY4+LATE6 at VND12000), customer/address and explicit approved prices via existing services; trusted D2 address/cash witnesses and actor/trip/profile grants are fixture setup only. Mixed retains A3 HELD at MAIN; it does **not** load A onto the vehicle. BQuota5, explicit 0/0 opening, Load4, B sale2 at VND20000, exact sale replay, guard unsettled unload, offer/accept40000, return B2 and release3 (including never loaded1), synthetic D4 receipt/post/reconcile, APP-05 readiness, assignment if mixed, close and replay, source-bound Owner report. Signed HTTP over real loopback for sale through close; catalog/setup service calls are not browser evidence.
- B01E.2: fully mixed A/B vehicle journey; retain/reload A using existing APP-05 follow-up and successor workflow on next day, resolve pending work without reset; qualify negative cases, historical/revoked scope, original-command recovery and conservation through next-day transition.
- B01E.3: integrated browser/launcher admission gate and persistent Owner Stop/Resume on both bound DBs, key user-created operations (including warehouse, checker, field, cashier, close and next day); explicit operational address and payment witness contract. No partial enablement. Retain prior gates; if admission cannot be proved keep isolated lane disabled in ordinary Owner sessions.

These are engineering slices, not authorization for new business policies or later credit/bank/overpayment lanes.

## Frozen B01E.1 expected final facts (not results)

| Fact | B-only | Mixed-held |
| --- | ---: | ---: |
| MAIN EA / VND | 8 / 96000 | 8 / 96000 |
| Vehicle EA / VND | 0 / 0 | 0 / 0 |
| Pool on hand / allocated / free | 8 / 0 / 8 | 8 / 3 / 5 |
| B granted / consumed / released | 5 / 2 / 3 | 5 / 2 / 3 |
| B never loaded released | 1 | 1 |
| Return EA / cost VND | 2 / 24000 | 2 / 24000 |
| Returned lot | EARLY | LATE |
| A held | 0 | 3 |
| Gross / AR net / COGS | 40000 / 0 / 24000 | 40000 / 0 / 24000 |
| Custody / fund | 0 / 40000 | 0 / 40000 |
| D4 | RECONCILED_OK | RECONCILED_OK |
| Close | CLOSED | CLOSED_WITH_OPEN_CASES (assigned A_REMAINDER) |

## Verification boundary

Four exact-source/run/attempt/nonce-bound SQL receipts; independent Python fail-closed checks of raw balance/right/release/return/AR/finance and Owner source rows; current Full CI including old B01D 4 core and 4 browser cases unchanged. No weakening of timeout, retry, or assertions. Require independent review, actual hosted CI and raw inspection on final HEAD before merge; main confirmation afterwards. Do not infer runtime/physical/PREPROD/production qualification. New test executable mode only; ordinary API/launcher is untouched. New B01E.1 acceptance code has not yet executed in Windows LocalDB in this authoring session.

### Independent review corrections

- F230-01 (P1): initial Full CI run 47042689382 failed xUnit2031 in all four APP-00A build workers; use the predicate overload of Assert.Single without relaxing the assertion.
- F230-02 (P2): compare original close receipt with same-command replay and closure lookup; independently bind SQL closure, handoff, assignment and due date to HTTP results. Verify raw cash receipt/offer/acceptance and custody/fund ledger cardinality, amount and acceptance lineage. Extend peer digest to the newly exercised APP-05 and D4 accounting tables. No runtime, timeout, retry or predecessor gate changes. Hosted final-HEAD execution and raw evidence inspection remain required.
