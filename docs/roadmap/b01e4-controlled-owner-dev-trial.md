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

Required APP-00A core SQL gate checks exactly two receipts, distinct tenant/nonce, candidate source/checkout/run/attempt, expected literal cells and journal/hold/replay/peer facts. Python mutant tests exercise fail-closed verification. No PASS is claimed until hosted execution and raw review.

## Admission remains blocked

- Existing owner qualification is constrained to internal evidence runner (observer, exact run, successor profile); do not expose that flag as a trial switch or accept inherited environment authority.
- W3C maker/checker grants and trip assignments in the evidence runner are scratch-only. Implement separately governed product role provisioning; no implicit checker or reuse of fixture grants. W2.01–03 cash rules remain unchanged.
- W3D cutoff helper is test-only; design an explicit DEV-only clock action, with stopped session, exact source, owned bindings, durable manifest-first publication, retry and bounded monotonic cutoff. Do not expose controlled-fault hooks.
- Implement persisted explicit opt-in for a fresh disposable session: profile, source, run, nonce, both tenant databases and current day; deny default/legacy/mismatched/old-day writes; bind Resume, Stop and NextDay without widening permissions. Review profile migration and ownership; no live database conversion or fallback to a test route.
- Complete ordinary public/UI negative coverage, role switching, recovery, separate raw evidence and exact-HEAD Full CI. Review and merge only once source gates are satisfied; separately verify main before laptop acceptance. Actual physical Owner trial is not established by CI.

## Safe preflight (candidate only)

`pwsh -NoProfile -File scripts/Run-App03Dev.ps1 -Action CheckOwnerTrial`

Reports exact checked-out source, clean-source/Windows indicators and explicit BLOCKED reasons, returns nonzero. It is not a readiness certificate and performs no build, LocalDB start, session creation or mutation. No Start trial command is authorized yet. Do not enable internal qualification flags manually.

No business tree, policy, CI timeout, oracle or required predecessor gate relaxation. Do not close #246 or claim OWNER_TRIAL_READY based on this slice.
