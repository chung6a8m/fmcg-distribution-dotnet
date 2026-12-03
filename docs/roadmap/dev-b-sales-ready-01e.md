# DEV-B-SALES-READY-01E — Integrated B-only and Mixed acceptance

Status: **B01E.1 and B01E.2 CLOSED / MAIN_FULL_CI_VERIFIED (isolated synthetic DEV); B01E.3 ADMISSION_CONTAINMENT_CANDIDATE / CI_NOT_VERIFIED; B01E OPEN; OWNER_LOT_WRITE_DISABLED**.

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

## B01E.1 exact-main closeout — 2026-12-03

[PR #230 closeout](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/230#issuecomment-7370360386): merged main `1438f83bebd48f71f44727036668a092dac9891f`, [Full APP-00A attempt 1](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/47048944509/attempts/1), 10/10 workflows, 6/6 APP-00A jobs, 724/724 .NET tests; [core raw ZIP](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/47048944509/artifacts/15693200729) SHA-256 a07c1d304948271eec0237f663eb8dbd53d01e430efc1a68d434dc7912a98fb1, 212 entries CRC clean; 4/4 receipts directly checked against frozen facts. Scope only signed isolated B-only/mixed-held. No retrospective operational acceptance.

## B01E.2 — candidate scope and frozen oracle

Base `1438f83bebd48f71f44727036668a092dac9891f`. Reuse E1 setup and original four theories. Add two fully mixed theories (both tenants), guarded test host only; C4 mapping solely in existing isolated B01E test mode. Day-one A opens zero vehicle, C3 loads A3, B load4 on same vehicle; sale B2, cash and D4 reconcile, return A3 + B2, release B3, assign and close original. Day two uses the existing APP-05 successor routes on a new OS verifier process with the same database identity and nonce; a fixture-prepared trip and controlled business clock simulate NextDay. Actual Owner NextDay launcher, browser and persistent admission remain E.3, not claimed by this test. EARLY expiry is deliberately 28 Nov in E2 to keep the original lot eligible on 24 Nov; E1 inputs unchanged. F06 open period, trip and actor/profile/address/payment witnesses are explicit synthetic setup only. No new commercial rules. A delivery uses original confirmed 18,000 VND/EA, seven-day terms, not the B quote; no extra cash receipt for A.

| Checkpoint | MAIN EA/VND | Vehicle EA/VND | Pool allocated EA |
|---|---:|---:|---:|
| Day 1 mixed load | 3 / 36000 | 7 / 84000 | 1 |
| B2 issued | 3 / 36000 | 5 / 60000 | 1 |
| Original closed | 8 / 96000 | 0 / 0 | 3 |
| Next-day A3 reloaded | 5 / 60000 | 3 / 36000 | 0 |
| A3 delivered | 5 / 60000 | 0 / 0 | 0 |

B5/2/3 grant/consume/release preserved, original A right3/0/3, successor right3/3/0; transferred returned EARLY3 exactly, no unheld Reserve in this arm (separate B01B successor regression retained). Two deliveries gross 94000; B AR0, A AR54000; COGS 60000 total; physical 5 EA/60000 + issued 5 EA/60000 = initial 10/120000. Original closure snapshot immutable, current open work 0 from source-bound successor delivery; successor closes independently. Historical B lookup, wrong-trip/cross-tenant/conflict and revoked replay/lookup, recovery and peer digest checks. Raw stage data, source/run/attempt/nonces and independent Python gate require 2/2 receipts; E1 4/4 and all predecessor gates retained. No timeout changes. Windows LocalDB execution, independent final-HEAD review and Full CI/raw review not yet verified. No actual browser/launcher, real provider or production claim. If a candidate fails, investigate without weakening gates.

### PR #231 independent review findings

- F231-01 (P1): initial APP-00A run 47054863457 failed in all four build workers with CS0136 in B01E1DailyCloseTests.cs:418 (local `aRight` shadows the outer right identity). Rename only the JSON row variable; keep all E1 assertions and E2 identities.
- F231-02 (P2, evidence): E2 successor completion lacked independent SQL closure/second handoff binding, full final location and delivery identity/cost inventory, independent original terms/due date and no-extra-cash proof. Capture those facts, exact successor close replay/lookup, database ownership identities across restart and per-denial digests; require six distinct E1/E2 fixture nonces. Retain all earlier gates, no runtime, policy, isolation, retry or timeout changes. Hosted Full CI and direct raw artifact review on the resulting HEAD remain pending; no merge until both pass.

- F231-03 (P1, runtime): [exact-head review](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/231#issuecomment-7372307382) records both E2 theories failing HTTP 422 at day2-open-a on 133bdd4, attempts 1 and 2; response reason was not retained. Open now reuses the existing pending HELD candidate and fulfillment lock order, plus existing warehouse compatibility and committed-stock readiness; read projection evaluates opening availability for both materialized and pending rights. Open creates only zero physical opening/balance and its durable command outcome, no source, Reserve, lot, ledger or materialization. The two E2 theories require a transferred-only view, zero opening, exact scoped lookup/replay, role/peer/wrong-right/confirmation/conflict/duplicate denials and raw pre/post business effect counts. HTTP errors are captured before status assertions. Materialization remains inside Load. No fixture shortcut, E1 change, business policy/schema/timeout/CI weakening or normal Owner B-write admission. Source candidate only; Full CI and independent raw verification on the new HEAD required, E3 remains separate.


## B01E.2 exact-main closeout — 2026-12-03

[PR #231 exact-main receipt](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/231#issuecomment-7379718255), main `94b81f62a1d76459ca3a2a6922acedd4dc2ab28a`. [Full CI attempt 3](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/47102145001/attempts/3): 10/10 workflows, APP-00A 6/6; core_sql passed attempt 1 and was carried forward on the same source. [Raw core](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/47102145001/artifacts/15718245722): 728/728 passed, zero failed/skipped, 4 E1 + 2 E2 receipts independently checked, six distinct nonces, both tenant journeys exact. Two failure attempts retained: D.3 browser visibility failure (attempt 1); LocalDB bootstrap InstanceStartFailed (attempt 2). [Reliability recurrence](https://github.com/chung6a8m/fmcg-distribution-dotnet/issues/75#issuecomment-7379719321); no root-cause or physical/production closeout claim. E2 closed only in isolated synthetic DEV.

## B01E.3 — admission containment and persistent Owner launcher candidate

The first source slice starts from the exact verified E2 main. Ordinary API rejects both isolated verifier switches; D2 verifier routes require explicit registration by the separate verifier executable. The launcher strips inherited App03 environment keys in both colon and double-underscore forms. No general lot-write grant, new profile, business/schema change or hidden fixture admission.

`./scripts/Run-App03Dev.ps1 -Action VerifyB01E3Admission` is a new required Full APP-00A app03 step. It uses a fresh nonce-owned two-tenant APP-05 successor session, the real launcher Start/Resume implementation and public PowerShell Stop/NextDay. Three separate Chromium phases (day one, same-day Resume, day two Resume), two tenants each, check normal B sale catalog/UI and reject the isolated preview/sale URLs. Direct loopback probes also require the verifier quota/open/load URLs to be absent. The test deliberately commits one browser-created inactive warehouse per tenant then drops the response; a new browser after Stop/Resume looks up the original server command without resubmitting it, checks UI rows and cross-tenant denial. Raw SQL captures database IDs/create date/ownership, exact warehouse identity/rowversion, actor-scoped command/hash/outcome, peer absence and stock/rights/ledger digests. Actual Stop requires both previous host processes exited; Resume must retain origin and restart with a new signing key. NextDay prepares existing day two; no synthetic B writes are added. New browser contexts are intentional: this does not assert restoration of closed-tab sessionStorage.

Qualification remains incomplete: full browser-created SKU/receipt/approved quote/lot quota/open/load/B sale, actual address and cash witness creation, cashier settlement, fully mixed close and next-day A delivery through the same ordinary Owner session are not yet implemented in this slice. Keep B01E.3 open and normal Owner lot-write admission disabled. Before any activation, use existing server-authoritative customer/ShipTo selection identity with tenant, actor, revision and outlet binding; do not fabricate a D2 address binding or reinterpret free-text ShipTo as authorization. Verified cash must come from an explicit authorized existing operation with source reference, amount/currency, independent verifier and replay/conflict protection; no browser-provided assertion alone or seed insertion as operational evidence. If the locked contract does not define a required authority, record the gap rather than invent policy. Preserve all E1/E2 and existing legacy/A gates. New source requires independent review and exact-head hosted Full CI/raw inspection; no Windows LocalDB/Chromium execution was performed during source authoring.

Independent evidence gate: `tools/verify_b01e3_admission.py` requires the exact source/run/attempt, one containment receipt, six distinct phase/tenant browser records and passing JUnit cases, raw stage inventories, the full direct-denial inventory, same database and command identities, and exact no-effect digests. Unit cases exercise ordinary-host configuration rejection. A failing direct-route status is written before assertion. These are gates, not precomputed results.

### B01E.3 continuation: C1 selection evidence, not admission

F232-01: APP-00A run 47117239020 failed all four build workers with CS4007 (span across await in the Stop SQL digest assertion). Fetch the digest before SequenceEqual; keep the assertion. The next candidate exercises real Customer creation and direct ShipTo selection in Chromium for both ordinary session tenants, original command lookup after Stop/Resume and NextDay, peer denials, and raw C1 actor/command/payload/hash lineage. The protected inventory now also includes ShipToSnapshot, D2ShipToBinding and VerifiedCashEvidence; no operational D2 binding or cash is fabricated. This is C1_SELECTION_ONLY, not full address/payment qualification. Raw gate checks same rows through all phases. Registered revision/outlet, B trip-scoped binding, authorized cash witness issuance/verification, lot-write candidate admission and full role journeys remain open. No changes to application runtime or locked business. 

Authority review: BR-02/SOP-03 permit selection at point of sale; C1 selection does not create the D2 snapshot/binding. BR-11/12 and POL-13 distinguish verified customer payment from custody handover. The existing VerifiedCashEvidence migration explicitly provides no real-money/verifier API, and APP-03 field bootstrap is fixture-only. The role/approval table names Trip Writer for receipt and supervisor/Accountant as reviewer, cashier for handover; it does not define an explicit pre-sale cash-witness issuer/checker grant and scope for this lane. Do not infer that the commercial checker or cashier can create a VERIFIED witness. Resolve the authority contract before any operational payment path; keep OWNER_LOT_WRITE_DISABLED. Hosted final HEAD CI, independent raw review and full B01E.3 remain pending.

### B01E.3 continuation — isolated operational witness candidate

The Owner requested continuation of the address/payment contract and journeys. Scope decision: synthetic DEV qualification only, no production/preprod/payment-provider authority. The new isolated executable routes bind a real C1 selection into the immutable D2 snapshot using the original actor/selection/revision/outlet, current trip writer and server business clock. A C1 command receipt hashes trip/customer/selection/outlet; later cash proposal and sale recheck that binding. Cash proposal is actual explicit counted VND, PENDING only, evidence reference derived from its original command GUID. Independent confirmation requires a signed finance claim, live tenant finance grant and explicit accountant assignment, plus exact original maker/amount/trip/customer/snapshot/selection, non-self and actual separate count confirmation. This is an engineering contract for the isolated candidate, not a general authority implied by ordinary finance, cashier or commercial-checker roles. No new schema or locked business amendment. The three successful commands and their payload hashes form the durable lineage; the original posting transaction verifies both maker/checker proofs for this evidence namespace, then uses the existing single-consumption cash receipt constraint. No early AR/custody or stock effect. Exact replay uses C1 receipts; scoped successful lookup checks live authority and trip binding. Rejected command recovery is exact replay only. The ordinary API and launcher expose none of these routes and cannot enable the verifier flags. Containment direct denial inventory expands to 48.

Four new signed isolated Kestrel theories reuse the complete B-only and fully mixed/next-day E1/E2 business oracles on new scratch databases, replacing fixture address/payment with the three real witness commands. Includes pending and reused payment refusal, amount/role/peer/self/revoked denials, exact replay, process restart and original witness lookup, raw binding/command/hash/witness/receipt and no-effect facts. Predecessor E1/E2 fixtures and gates unchanged. Distinguish these new HTTP+SQL journeys from browser and actual Owner launcher qualification, which remain open.

F232-02: the prior B01D HTTP probe used an ordinary WebApplicationFactory even after removal of ordinary verifier route registration. Move the same requests to the explicit isolated Kestrel executable; record unexpected HTTP status before JSON parsing. Do not restore verifier routes in the normal Program. Previous APP-00A 47119146231 also had a LocalDB bootstrap failure and a SQL timeout; those reliability observations are not claimed resolved by the route correction. No timeout/retry relaxation.

Disposition: OPERATIONAL_WITNESS_SIGNED_JOURNEY_SOURCE_CANDIDATE / FULL_B01E3_NOT_VERIFIED / OWNER_LOT_WRITE_DISABLED. All new code needs final-source hosted compilation, test, raw inspection and separate review. Real persistent positive browser/launcher journey remains required.


### B01E.3 isolated positive browser role qualification (candidate)

F232-03: previous source `9a79204a` compiled and core TRX passed 741/741, with four E3 witness receipts reconciled, but admission failed at Dapper Int16/Int32 DB_ID mapping (APP-00A 47123552808). Cast DB_ID to int; no gate waiver.

Add explicit isolated Kestrel browser variant of the four existing E3 theories. Same nonce-owned SQL pair is retained across the real verifier process stop/restart and simulated business-date advance. Source master/receipt/promotion, initial lot quota/open/load and A setup remain real service/HTTP operations; browser actions cover B price maker/checker, field address selection, independent witness operations, B sale, cash handoff, warehouse return, finance receipt/post/reconcile, assignment/close and Mixed successor operations and Owner projection. The three new witness operations use a fixed test-executable-only qualification form; not the ordinary Owner UI. Product work routes are explicitly allowlisted only on the verifier; ordinary host configuration rejection and containment remain unchanged. New raw gate cross-checks actual browser request/response, roles, nonce, process identity and signed SQL oracle. Separate browser contexts per action; no closed-tab/sessionStorage persistence claim. No Owner lot-write admission, no positive ordinary launcher business qualification, no production/physical acceptance. Required hosted CI and independent exact-head raw review pending.
