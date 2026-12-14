# B01E.4 — Controlled Owner DEV Trial Admission

Status: PARTIAL_SOURCE_CANDIDATE / OWNER_LOT_WRITE_DISABLED / NOT_ADMITTED.
Scope: disposable synthetic DEV, cash-only B and Mixed A/B, two tenants. No production, PREPROD, bank, credit, overpayment or refund authority.

## Baseline

Exact main: `1a76cb229402547b4564bfa15813de007effff30`.
[W3D main closeout](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/243#issuecomment-7674451080),
[main CI](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/49065064429),
[owner admission issue #246](https://github.com/chung6a8m/fmcg-distribution-dotnet/issues/246).
W3D scoped main evidence: 10/10 workflows, APP-00A 6/6, 859 .NET tests and 32 Chromium cases, D1/D2/D3 28/36/36. Historical failures and reliability issues #75/#176/#188 remain separate. This is not an independent re-verification of all predecessor raw artifacts.

## Applicable-negative mapping

Prior qualification is scoped to the named path. It is not a blanket PASS for an ordinary Owner trial. All entries need exact candidate review; missing ordinary-lane evidence remains blocking.

| Original B01 negative | Existing qualification / gap |
|---|---|
| Zero, receive-only/unapproved pair, fractional step, gift | B01B isolated quota guards; ordinary admission matrix incomplete |
| Expired, QA, A-held lots | B01B scoped; W3A ordinary FEFO; new E4 cross-trip contention covers A-held protection only; expiry/QA require ordinary review |
| Stale availability/assignment, missing vehicle opening | B01B / W3D scoped; ordinary stale authority and opening matrix incomplete |
| Missing/non-B/expired price | W3A commercial preparation and W3B scoped; negative inventory not fully mapped |
| Unverified cash, excess quota | W3A count/mismatch, competing last-stock sale; new E4 quota competition; verify other cases |
| Wrong manifest/right/customer/ShipTo | W3A wrong ship/selection and cross-trip probes; full reference matrix pending |
| Mixed currency, direct legacy API | W3A currency and ordinary default-off tests; verify all public legacy routes |
| Concurrent reserve/quota/load/sale | W3A competing sale, B01B isolated competition, W3D same-ID transfer, new E4 distinct-trip quota; reserve/load and cross-operation races not closed |
| Receipt race; rollback after early write | W3C CASE vs acceptance race, W3A SQL fault 51997, W3D transfer rollback; other relevant injection boundaries pending |
| Exact replay vs conflict; lost ACK | W3A and W3D scoped recovery; actual Owner session profile recovery pending |
| Revoked role lookup/replay; old-day write | W3A revoked role and W3D scoped revocation/continuity; full ordinary matrix pending |
| Stop/Resume; return/release twice | W3D scoped lifecycle and settlement; actual dedicated trial lifecycle and repeated-exit coverage require review |

## First source slice: ordinary shared-lot quota competition

New two-tenant service/SQL regression: use owned synthetic databases and ordinary owner-qualified command service, not the isolated quota route. Reserve A3 EARLY from 10 EA / VND 120000; issue two distinct B quota requests for 5 EA on different trips, same pool. Seven free units cannot satisfy both.

Frozen result per tenant: one applied, one rejected without right/source; physical 10 / VND 120000 unchanged; pool allocated 8, free 2; A3 EARLY unchanged; winner B5 EARLY1/LATE4; loser no right; no load/sale/AR/financial effect. Compare winner/loser before and after, 20 independent SQL cells per observation, 80 per tenant; null is not zero. Bind command journal and original source/right, check exact replay/conflict and unchanged peer digest. The concurrent calls are not proof of deterministic overlap or a particular lock wait.

Required APP-00A core SQL gate checks exactly two receipts, distinct tenant/nonce, candidate source/checkout/run/attempt, expected literal cells and journal/hold/replay/peer facts. Python mutant tests exercise fail-closed verification. Hosted APP-00A run [49125006978](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/49125006978) on earlier PR HEAD `955a945f`: core SQL 861/861 tests, zero skipped, and quota raw gate 160/160 cells. This is prior-source hosted execution evidence, not final-HEAD raw acceptance. B.7 run 49125006952 failed LocalDB InstanceStartFailed before backup/restore; retain the failure and require exact final-HEAD Full CI.

## Admission remains blocked

- Existing owner qualification is constrained to internal evidence runner (observer, exact run, successor profile); do not expose that flag as a trial switch or accept inherited environment authority.
- W3C maker/checker grants and trip assignments in the evidence runner are scratch-only. Implement separately governed product role provisioning; no implicit checker or reuse of fixture grants. W2.01–03 cash rules remain unchanged.
- W3D cutoff helper stays test-only. A separate preparation-only bounded DEV cutoff action is now a source candidate (see below); exact-HEAD qualification remains required.
- Preparation-only fresh opt-in metadata and lifecycle are now a source candidate. Actual admission, old-day business write negatives, product role provisioning, and positive Owner journey remain blocked. No live database conversion or fallback to a test route.
- Complete ordinary public/UI negative coverage, role switching, recovery, separate raw evidence and exact-HEAD Full CI. Review and merge only once source gates are satisfied; separately verify main before laptop acceptance. Actual physical Owner trial is not established by CI.

## Safe preflight (candidate only)

`pwsh -NoProfile -File scripts/Run-App03Dev.ps1 -Action CheckOwnerTrial`

Reports exact checked-out source, clean-source/Windows indicators and explicit BLOCKED reasons, returns nonzero. It is not a readiness certificate and performs no build, LocalDB start, session creation or mutation. No admitted Start trial command is authorized yet. The preparation-only Start option below is not an admission command. Do not enable internal qualification flags manually.

No business tree, policy, CI timeout, oracle or required predecessor gate relaxation. Do not close #246 or claim OWNER_TRIAL_READY based on this slice.


## Second source slice: persistent preparation only and bounded DEV cutoff

Status: SOURCE_CANDIDATE / PREPARATION_ONLY / OWNER_LOT_WRITE_DISABLED.

The new explicit `-OwnerTrialPreparation CashOnlyB|MixedAB` option uses a fresh APP-05 successor DEV session and records the chosen scenario and creating SHA in the session manifest and both nonce-owned databases (`LocalApp03OwnerTrialPreparation`, installed only during fresh Start). This marker does not enable any product permission. Existing ordinary sessions have no marker; a marked database cannot be resumed as an unmarked session. Ready is published only after both markers exist. Resume verifies exact creating SHA, mode and ownership, rejects qualification-only authority, and preserves data and origin. Remove retains the existing owned-database fences and is allowed for cleanup on a different source. Source-bound preparation intentionally does not support cross-SHA Resume or upgrade in this slice.

Preparation candidate commands (for qualification, not Owner acceptance):

```powershell
pwsh -NoProfile -File scripts/Run-App03Dev.ps1 -Action Start -OwnerTrialPreparation CashOnlyB
# Or create a separate fresh MixedAB preparation session.
pwsh -NoProfile -File scripts/Run-App03Dev.ps1 -Action Stop -RunId <run-id>
pwsh -NoProfile -File scripts/Run-App03Dev.ps1 -Action AdvanceTrialCutoff -RunId <run-id> -BusinessDate 2026-11-23
pwsh -NoProfile -File scripts/Run-App03Dev.ps1 -Action Resume -RunId <run-id>
# Stop before NextDay or Remove.
```

Cutoff accepts only the current supported fixture date, stopped owned preparation, exact clean creating source, and 09:00 -> 10:00 ICT (02:00 -> 03:00 UTC). Same-date retry is idempotent; publish manifest first, then the clock file; Resume converges the published clock. No arbitrary clock change, test-only fault switch or business posting. Existing NextDay semantics remain intact.

Required APP-00A app03 gate: `VerifyB01E4Preparation` and independent `verify_b01e4_preparation.py`. Two separate modes, three lifecycle stages each, two distinct tenant DBs per mode, 72 direct restricted-route denials, old credentials rejected on each restart, unchanged protected rows across probes and same-day cutoff/Resume, eight negative lifecycle witnesses per mode, stable DB identity and owned cleanup. Start/Resume exercise the same session entry point with a test observer (not the interactive clipboard or browser UI); Stop, cutoff and NextDay use the actual PowerShell script. No test-only Owner authority enabled. Raw inventory and mutation tests enforce scope, mode, source/run/attempt, dates, routes, SQL digests and cleanup. The counts describe the required oracle, not execution results. Windows C#/PowerShell and final candidate hosted CI have not yet been verified.

Remaining admission blockers: complete applicable ordinary-lane negative matrix and cross-operation races, product CASE role provisioning, exact final-source hosted qualification and independent raw review, actual ordinary role/UI cash-only and mixed integrated journeys including lost-ACK recovery, and separate Owner physical laptop acceptance. Do not merge or close #246 on preparation evidence alone.


## F247-01 and explicit product CASE provisioning (source candidate)

HEAD d2037201: APP-00A run 49128277128 failed build on all four workers, CS4007 at B01E4PreparationEvidence.cs:265; B.6 run 49128277113 failed LocalDB InstanceStartFailed, distinct reliability blocker. F247-01 separates the awaited stopped snapshot from the unchanged equality assertion (96e2d94f). Hosted verification remains mandatory.

Separate stopped-session operator action `ProvisionTrialCaseRoles` accepts an explicit tenant and trip of an existing exact-source ready B01E.4 preparation session. It verifies both nonce-owned bindings and the selected current nonclosed prepared trip, grants only the existing cashier_supervisor and case_checker roles to two distinct trip-specific synthetic actors, records the explicit scope and source in a local provenance table in the same transaction, and accepts exact unchanged retry only. No implicit grant, fixture reuse, revoked-role repair, credential issuance or product route admission. Existing ordinary sessions, W3C test flag and business rules stay unchanged. The command is preparation-only, not an Owner admission command. No live Owner database has been modified by this source change.

Candidate negative lifecycle witnesses add invalid tenant, empty/unknown trip, wrong source and live-session provisioning refusal in both modes. The existing denial gate and original business row oracle are unchanged. Added positive and refusal witness source: both modes × both tenants, two exact grants and trip assignments per selected trip, row-count/digest peer invariance, exact replay, rejected cross-tenant trip, revoked checker retry and persistence across Resume/NextDay, old-day refusal. The existing required preparation raw gate now checks separate CASE SQL proof inventory and corresponding verifier mutations. No new permissions are issued to a browser by this candidate. Actual signed product CASE role switching, remaining ordinary business negatives/races, hosted raw verification, Full CI and physical acceptance remain required; do not claim complete provisioning qualification or admission.


## F247-03 — independent process identity review

Exact HEAD c53a91883fbddde68fd8f0485ddb1a72f5364c87: APP-00A run 49132993077 attempt 1 failed core_sql and web_sales LocalDB InstanceStartFailed and app03 W3D positive raw gate; distribution and nine companion workflows passed. F247-01 compilation no longer blocks workers that reached build. Artifact 16685558871 CRC 588 entries and SHA-256 1a453db57af48f64f9bfe56b131a264c95301ba079e43ae0e7047c24353f6c92 checked. Both W3D positive receipts COMPLETE/removed; mixed reused Vite PID 1180 after recorded Stop. PID alone cannot establish process identity. Candidate captures OS creation and exit UTC ticks and requires matching PID+creation time, observed exit, and no overlap between stages in W3B/W3C/W3D gates; mutations reject wrong identity, missing exit and overlapping processes. Historical raw evidence lacks timestamps; do not reinterpret it as PASS. No business oracle or scenario relaxation. B01E.4 preparation and quota gate not executed at this HEAD; full hosted evidence still mandatory.


## Signed CASE identity preparation (source candidate, no CASE write admission)

The explicit local console choice `case-maker tenant-a <trip-guid>` or `case-checker tenant-b <trip-guid>` resolves only current provisioned, source/nonce/tenant-owned trip actors with one live role grant and one active assignment. New purpose-specific signed identities are confined to GET app03/session; they do not contain ordinary cashier_supervisor or case_checker business claims. The server independently checks the SQL provenance, grant, scope and current date on each session read. Ordinary QA/finance/warehouse/cashier/CASE routes are not enabled by these credentials. The workspace displays preparation identity and no action controls. This is signed role identity switching only, not admitted product CASE work; no general role escalation, owner qualification flag, or default grant. Actual CASE work/UI journey and admission still require their separate gates.

Candidate receipt extends both preparation modes with exact signed maker/checker session bodies, four existing protected business endpoint denials per role, wrong tenant/trip issuance refusal, live checker revocation and stale credentials after NextDay. Independent gate checks separate raw signed identity inventory and CASE/cash table digests. No signed credential is retained in artifacts. The 5-minute mode deadline and existing predecessor oracles remain unchanged. Hosted execution and review pending.

## Ordinary service negative continuation

Added nine explicit ordinary-service guards per tenant to the existing quota competition fixture: zero, fractional, excess after A hold, unknown SKU, old business day, wrong role, unassigned trip, missing vehicle opening and unconfirmed vehicle opening. Each candidate captures an independent fixed 20-cell before and after SQL projection, expected rejection/authorization disposition, zero business source for the exact command, distinct command identities and peer invariance. The prior 160-cell competition oracle remains intact; the new independent raw gate requires 18 cases and 720 additional negative cells. This does not close the full original matrix (receive-only/unapproved/gift, expired/QA and other stock and cross-operation races still need ordinary qualification); no production or Owner lot admission, timeout/retry or business policy changes. No hosted execution yet.


## F247-04/F247-05 — exact source review 1971f5bb

APP-00A 49140602698 (attempt 1, checkout e8f77ac8682579dfa8eba71f9042a678926b97e9): 859/861 .NET tests passed, no skips. Both E4 receipts are incomplete; 160 fixed quota race cells match, but both missing-opening probes failed at C3_STALE_WAREHOUSE_HELD. Input expected-held=1 was stale against actual held=5; preserve this as an independent stale-held case, then exercise missing opening with expected-held=5. Persist partial negative observations and actual reason even on assertion failure. W3B failed at Process.get_ExitTime (Stop:383) after first live stage; both default-off denials matched, cleanup succeeded; do not infer browser or E4 success. Explicitly acquire live process handles before Stop in both W3B and E4 preparation; retain exact PID/start/exit evidence and existing non-overlap oracle. B.6 failed LocalDB InstanceStartFailed, separate reliability blocker. Raw artifacts 16688501092, 16689206989, 16687615882, 16687686472: all 685 entries CRC checked and SHA-256 matched. These are historical evidence, not final-HEAD qualification. Candidate fixes preserve policy, timeout/retry, prior assertions and admission disabled.

## Directed ordinary-service cross-operation continuation

After the fixed quota-race and negative/replay oracle, the separate cross-operation continuation uses the same owned pair and real ordinary command service. Four directed gates per tenant: A Reserve vs B Quota for last 2 free LATE units (either legal serialization); B Load vs ordinary inbound Receipt; B Load vs D3 with load-first and D3-first explicitly directed by the existing role-key/gate chain. Require real two-session DMV evidence, exact holder/waiter linkage, rollback release, independent literal SQL before/after, winner source/no loser source, exact THIRD hold/load/return, D3 same-ID recovery and peer/initial A-hold invariance. Added 8 race scenarios / 320 new cells, without substituting these for the preceding 160 cells and 20 negative cases/800 cells. Current evidence is source candidate only, no claim of executed interleavings or admission.

## Ordinary eligibility negatives (source candidate)

Unapproved pair, receive-only and gift exclusion use the actual ordinary quota service with a new C1 catalog/receipt/promotion pair; only F07 program metadata and its QA location are fixture setup. The existing independently verified QA received/approved and partial/full expiry journeys retain their original guards and add separate ordinary-service denial probes with new command identities, fixed SQL state, no source, full business-effect digest and peer digest. Required raw verifier must bind 3 pair states and 4 QA/expiry probes per tenant. No actual product admission, no modification of locked business policy and no claim of hosted PASS. Other original matrix paths remain tracked until independently qualified.

The independent raw gate now requires 14 additional eligibility probes and 248 literal cells (120 pair, 72 QA, 56 expiry), including four separate existing-fixture receipts with distinct nonces. Totals on this candidate: 160 quota competition + 800 base negative + 320 cross-operation + 248 eligibility = 1,528 SQL cells, with 34 denial cases and eight cross-operation scenarios across two tenants. All are source requirements, not test execution results. Retain other original-matrix paths (commercial/price/reference/payment, actual product HTTP/UI, recovery, etc.) as separately mapped predecessor evidence or unqualified gaps, not blanket PASS.


## Independent exact-HEAD review a8ce724e and F247-06

APP-00A [49195592648](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/49195592648) attempt 1, FULL, source `a8ce724e583c10722a02103d7c52e4a41eab0fc4`, checkout `60326c75fbe81b3b65b79e4658018a5851e86d53`: nine companion workflows PASS; core_sql PASS, TRX 861/861, no skip. Independently downloaded and checked five ZIPs (16710553204, 16712224267, 16710193764, 16709523530, 16709574702): 851 entries CRC-clean and SHA-256 matches metadata. Independent literal comparison of six complete nonce-bound SQL receipts: 160/160 quota, 800/800 base negatives, 320/320 cross-operations, 248/248 eligibility; 34/34 ordinary denials, 8/8 required directed lock chains, 58 unique command identities checked. Both tenant allocation races had A win, B reject without source. Holder SPIDs 60/61; each direct pair SPIDs 65/70 (X, blocked by holder), each ordered exit chain SPID 65 (X, holder) then SPID 70 (U, blocked by 65). D3 replay and peer digests unchanged; peerCompletedWhileHeld=false throughout, so no claim of concurrent peer completion. F247-04 service probe fix verified. This is scoped SERVICE_SQL_QUALIFICATION_ONLY, not admission.

F247-05 process handle fix: APP03 reached E4 after predecessor W3 gates, CashOnlyB Start/Stop captured valid creation/exit ticks, but E4 incomplete. CashOnlyB receipt is INCOMPLETE_OR_FAILED, removed=true, 1 completed stage, 14 lifecycle refusals, 2 provisioned CASE pairs, cutoff proof, no signed CASE proof; MixedAB not executed. APP03 failed in ReadEligible on first Maker issuance (SQL 468, collation conflict SQL_Latin1_General_CP1_CI_AS vs Latin1_General_100_BIN2). F247-06 makes cross-table tenant/actor/role string comparisons explicitly BIN2 in the preparation-only query, including count and scope predicates; no DB-wide collation changes, no permission broadening. Extend signed CASE gate to bind the positive session date and prove live Maker trip-scope revocation with role still active, separately from Checker role revocation; require both revoked states survive NextDay and provisioning retry, independent fail-closed receipt mutations. Windows runtime and new raw gate require fresh hosted verification.

Other attempt-1 failures: web_sales APP-02C.1 customer ShipTo selection did not become visible within original 5-second assertion, controls disabled in failure snapshot; root cause unconfirmed. distribution LocalDB cold InstanceStartFailed (before tests). Preserve failures and all predecessor gates; no blind retries/timeout changes. Remaining original commercial/reference/payment/legacy route/rollback/UNKNOWN paths need exact-source mapping and actual admitted two-mode signed role/CASE/ordinary UI journeys; no Owner lot-write enablement or physical acceptance. Keep Draft / NOT_ADMITTED; no merge or close #246.


## B01E.4 ordinary sale safety — next source candidate

Exact source `3d30c10f15c6c0785dc5eda8de571250d75f5429`, APP-00A [49214134226](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/49214134226) attempt 1, checkout `47556571eb2527ec14c8420dd1b5b254f40a7fb4`: Core SQL 861/861, independent comparison of six complete receipts 1,528/1,528, 34/34 negative cases and eight directed lock chains with 58 distinct command IDs, no peer drift. Both allocation races A won. Core ZIP 16718768892 (231 CRC-valid entries), classification 16718162624 and failed distribution 16717942507 match SHA-256. Distribution COLD InstanceStartFailed, SQL 5173 and event 528, zero readiness attempts. Web sales passed; APP-03 still running at candidate preparation, so preserve current exact-head evidence and do not cancel it with a new PR push.

Add two fresh owned ordinary-service fixtures reusing the W3A setup without modifying existing W3A/W3C execution/receipts. Per tenant: 17 actual rejection probes (missing/A-only/expired B plan with literal SQL plan facts, mismatched customer/ship/selection/trip/manifest/right, uncounted/incorrect currency/short/over cash, quantity and legacy reference); each records exact input, original durable rejection, lookup/replay, no source, independent literal stock/cash/AR/ledger cells, protected-row digest and peer digest. Two command-bound scratch SQL triggers after writer count and receipt allocation require actual errors 51998/51999, rollback, no journal/source and cleanup. Reuse the exact original command for successful sale and read-only service reconstruction/lookup, exact replay/conflict and revoked-role refusal. New independent raw gate: 34 denials, four rollback cases, two service-recovery cases, 1,440 literal before/after SQL comparisons and 102 price-plan count comparisons in addition to the existing 1,528; mutation tests fail closed. No claim of HTTP lost ACK, actual UI, OS restart or E4 admission. No product permission, policy, timeout or existing gate changed. Staged source only until prior APP-03 receipt is reviewed; new exact-HEAD hosted verification required. Keep Draft/OWNER_LOT_WRITE_DISABLED/NOT_ADMITTED.


## Independent exact-source review bc9e1066 and F247-07

Source `bc9e106621b63abbffe03ced89843a5f3e7d8b3c`, checkout `8b9c79f05665f38ba931e439414c251185731af5`, [APP-00A 49231409146](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/49231409146) attempt 1 FULL, all six APP-00A jobs and nine companions SUCCESS. Classification artifact 16725382370 (1 CRC-valid entry), core SQL 16726057947 (233 entries), APP03 16728413632 (612 entries): ZIP SHA-256 matches GitHub metadata and CRC validation complete. TRX 863/863, no skips. Both new tenant ordinary-sale test rows actually executed; two complete nonce-bound receipts. Independent Python Decimal literal reconciliation (not the hosted gate output): per tenant 17 denial probes/612 stock-cash-AR-ledger comparisons, 2 rollback probes/72 cells, one service recovery/36 cells, and 51 price-plan counts. Total 34/34 negatives, 4/4 rollback, 2/2 service recovery, 1,440/1,440 SQL + 102/102 price facts = 1,542/1,542, 36 distinct command IDs and distinct posted sources. Actual reason, input changes, rejection journal/scope count deltas, protected digests and peer invariance checked; SQL51998/51999 each tenant matched, trigger removed, no lookup/journal for failed original command. Same original command subsequently APPLIED, lookup and exact replay point to same source, changed amount conflict has exact IDEMPOTENCY_PAYLOAD_MISMATCH, and live revoked-role lookup/replay refused. Previous 1,528-cell gate also succeeded in hosted core_sql log; not a new independent literal replay of that older inventory here. APP03 raw E4 preparation-review receipts for CashOnlyB and MixedAB both PREPARATION_VERIFIED, 3 stages each, ownerLotWriteAdmission DISABLED, removed=true; not actual CASE or lot-write admission.

F247-07 (evidence gate): original recovery digests bounded the combined lookup/replay/conflict and combined revoked calls rather than each boundary; changes between them could escape the final equality test. Original verifier checked conflict status and null source but not exact outcome code, reason or replay flag. Candidate adds eight ordered SQL checkpoints per tenant (posted, lookup, replay, conflict, revoked, revoked-lookup, revoked-replay, restored), each with protected-row digest, full sale digest and durable command/scope counts, binds them to the original receipt fields and rejects any drift. Require exact conflict tuple and distinct posted source IDs across tenants. Twelve focused synthetic mutations exercised locally against extracted checkpoint/conflict validator logic (one synthetic positive control, historical receipt without checkpoints refused); new complete repository Python suite and C#/Windows LocalDB execution remain pending. No retrospective new-checkpoint PASS, no reduction of the 1,542 original comparisons, no product runtime, schema, authorization, timeout or retry change. Preserve source and evidence history; next exact HEAD requires fresh Full CI and independent raw review of all new checkpoints before proceeding with actual controlled admission, signed CASE work, HTTP/UNKNOWN and integrated two-mode journeys. Keep Draft / OWNER_LOT_WRITE_DISABLED / NOT_ADMITTED; do not merge or close #246. Physical trial is separate.


## B01E.4 continuation — separate CASE-work admission boundary (source candidate)

Exact predecessor `3ce7cd1a68e3f036cb6c914f978c9a3f3dc2cb51`: [independent attempt-2 closeout](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/247#issuecomment-7694586345), required 10/10 workflows and 6/6 APP-00A jobs; retained core TRX 863/863, F247-07 1,542/1,542 and 16 ordered checkpoints; distribution reexecuted with D1/D2/D3 28/36/36, 3,588 comparisons, 102 checkpoint hashes and 16 browser tests. Retain original D2-06 failure and unresolved #176; no root-cause or physical acceptance claim.

This slice separates the candidate CASE-work server boundary from Owner warehouse qualification. A preparation configuration or marker alone grants no CASE business action. Startup now verifies the exact source/mode/nonce binding in both databases, also rejecting markers whose config was stripped. A distinct CASE-work admission requires a separately persisted source/mode/nonce/tenant/version marker and the exact ordinary successor configuration, incompatible with qualification flags. The public launcher still does not install the admission marker or issue work credentials: do not manually enable it. This is a source candidate, not partial Owner activation.

Preparation tokens remain restricted to GET session. Distinct prospective signed work Maker/Checker purposes are restricted to session, exact CASE list/actions/command lookup paths, with no general role claim and no warehouse/offer/accept/recount/finance authority. On each work operation the same Serializable SQL transaction verifies the admission marker, exact provisioned actor, role, live grant, unique trip assignment and current nonclosed business date. The existing W3C transaction uses a locally scoped principal only; it does not mutate the bearer or HttpContext identity. List is limited to the one provisioned trip, and writes/lookup reject a different trip before reading a case. Original independence, append-only history, same-ID conflict and live grant checks stay in the existing work service. CASE-work routes are distinct from discrepancy/recount and cannot enable lot writes. Default ordinary and W3C qualification paths remain separate.

Remaining: fresh persisted admission creation with manifest/dual-marker lifecycle and safe rollback, actual signed issuer/assignee/report and product CASE/discrepancy/recount journey, ordinary HTTP lost ACK/UNKNOWN, positive two-mode real UI and independent raw gates, exact new-HEAD Full CI and physical Owner trial. Keep Draft / OWNER_LOT_WRITE_DISABLED / NOT_ADMITTED. No production, policy, timeout/retry or predecessor oracle changes.

The new source also defines four fresh owned service fixture arms (CashOnlyB/MixedAB × tenant-a/tenant-b), using the existing W3A/W3C service setup for a real discrepancy and investigator report. Only candidate metadata and provisioned role/scope rows are fixture setup. On a distinct candidate connection without qualification/verifier flags, require both DB bindings; preparation, stripped, wrong tenant/source/mode and mixed qualification settings fail closed. Exercise Maker proposal, Checker approval, exact source/history and replay/conflict; refuse normal and preparation roles, peer trip, wrong role, wrong trip, live Maker assignment and Checker role revocation, old day, and changed admission marker. Require unchanged financial/stock/AR effects, original three-action history and peer digest. Separate source/run/nonce-bound raw receipts; do not replace the original W3A/W3C receipts or treat this as signed HTTP, full product CASE handling or actual Owner trial. Exact path/method unit regression includes default-off and multi-role denial. The candidate work request checks the signed actor's trip before acquiring the requested trip lock and rechecks the durable binding and authority inside the operation transaction using the SQL session business instant. Local execution is not claimed; hosted and independent raw review are required.
