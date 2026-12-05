# B01E.3-W1 — Ordinary Address Binding

**Disposition:** SOURCE_CANDIDATE / WINDOWS_SQL_BROWSER_CI_PENDING. **Base:** `main` at `cad71d165ebec626aaec0eec7bd59846a55b5b36` (PR #234 merged). This increment is independent of any isolated `/__b01e3-witness` executable.

## Authorized boundary

This slice reuses the approved existing **C1 SHIP_TO_SELECT → D2 immutable ShipToSnapshot + D2ShipToBinding** transaction. It admits only a signed Sales actor with a **live role grant**, an exact `C4DeliveryWriter` assignment and a current `PREPARED/IN_PROGRESS` trip of the business date. The tenant comes from the signed identity and the server's nonce-owned database catalog; never from the browser command. The address must be the actor's exact committed C1 selection; registered address revision, outlet, immutable canonical payload hash, active customer and one-time selection binding are checked inside the serializable transaction. Existing `C1Command` stores SHA-256 kind + canonical JSON and carries the trip-scoped immutable request hash. No migration or modified stock, ledger or cash table.

The ordinary API maps `/api/synthetic/app03/b-address` **only when** `B01OwnerWarehouseAdmission.Enabled` permits the specifically owned APP-03 successor qualification: `IntegrationTest`, exact nonce matching C1/D4, ordinary host with **both isolated verifier flags prohibited** and complete existing feature/day bootstrap. Default ordinary host/production must not map any W1 endpoint.

| Endpoint | Contract |
|---|---|
| `GET /trips` | Only signed writer-assigned D2 trips; UI filters to current `canSell` |
| `GET /trips/{tripId}` | Current actor + exact trip; eligible committed C1 selections and immutable bound snapshots |
| `POST /bind` | `{commandId,tripId,customerId,selectionId,outletId}`; exact C1 provenance; 200 APPLIED or durable 400/404/409 |
| `GET /trips/{tripId}/commands/{commandId}` | Historical applied result only for same actor, assigned trip and exact original kind/hash; no cash lookup |

The W1 screen is `/work/b-address`, visible only with **`ownerBAddressBinding` + Sales** capability. It offers no free-form address or snapshot IDs. Its offline and pending states block new commands; it saves the full immutable request identity *before* POST and exposes original lookup/same-body replay, never auto-retries after an unknown response. A new browser after Stop/Resume reads the bound result without posting. Existing C1 customer screen continues to own address creation/selection.

## Intentionally excluded

- No B01E3 isolated `/cash`, `/verify`, `/__b01e3-witness` routes on ordinary host; **cash maker/checker authority remains undecided (W2)**.
- No lot-sale, payment, invoice, AR, stock or physical posting; `B01D` isolated verifier remains isolated.
- No general owner production write admission, persistent real customers, pilot or Go-Live.
- No weakening of auth, idempotency, Serializable, C1/D2 triggers or existing business fixture and SQL oracle.

## Acceptance matrix

**Independent Windows LocalDB/Chromium:** `./scripts/Run-App03Dev.ps1 -Action VerifyB01E3W1Address`. The runner starts a fresh owned two-tenant successor session, proves W1 route 404 by default; signs C1 customer and direct selection from ordinary Sales; stops and resumes with explicitly qualified W1; checks warehouse-only/foreign-scope rejection; drives **one original W1 POST through real Chromium with deliberately dropped ACK**, recovers original through the UI, compares durable C1Command/Snapshot/Binding, original SHA-256 and exact same-ID replay/409 conflict; stops/resumes again, uses new token, browser reads same snapshot without POST; checks stale host token 401 and peer/stock/ledger/cash/AR containment. Original receipts and SQL facts are written even on failure, and cleanup removes only the owned databases.

**Required gates:** APP-00A Full CI must PASS at final source HEAD. `tools/verify_b01e3_w1.py` re-derives the hash from the captured original browser JSON and compares it with the raw SQL `RequestHash`; verifies 4 browser receipts, 6 SQL facts, 12 denied outcomes, 3 process identities, unchanged owned DB identities, no business effects, JUnit and source/run/attempt. Mutation tests must fail on altered body, hash, duplicate binding or cash. Artifact uploaded on failure; no PASS from receipt label alone. Independent reviewer then validates raw evidence and merge gate; after merge require `main` Full CI receipt.

### Status vocabulary

`SOURCE_CANDIDATE` = code pushed, **not** runtime verified. `FINAL_HEAD_FULL_CI_VERIFIED` requires actual hosted Full CI plus independently checked raw SQL/browser artifacts on **the final commit**; `MAIN_VERIFIED` requires a separate main run after merge. Do not infer W2 or final B01E.3 completion from W1.

## Local developer test

Run W1 only against the **fresh owner-run scratch session**, never against another local DEV database. `VerifyB01E3W1Address` creates its own GUID-named pair and removes those only. No automatic retry of failed business commands, missing evidence, timeout or Playwright steps. The W1 runner is an admission test and not a persistence/production authorization mechanism.

## Independent review — 2026-12-05

- **F235-01 (P1, source remediation):** Hosted APP-00A on `6b16b499` stopped at resume tenant-a; raw JUnit reports a 120-second `response.json()` timeout after HTTP 200. The initial screen already displayed the bound snapshot. The resume test now checks the initial UI read and performs one explicitly bounded, body-validated original outcome GET without an overlapping refresh; it does not skip the lookup or relax the browser assertion.
- **F235-02 (P1, evidence):** The raw verifier previously checked JUnit existence without verifying browser success. The gate now parses every JUnit suite and case fail-closed, and hashes the exact captured canonical browser JSON bytes. Added negative-mutation tests.
- **F235-03 (P2, tenant isolation):** A source-database `TenantId <> @Tenant` count cannot witness a physically separate tenant DB. The SQL evidence now independently reads the verified peer DB for leaked selection/command/snapshot/binding identities. Warehouse-only denial uses a correctly scoped signed tenant-b warehouse token, not the tenant-a receiver token.

**Disposition:** `SOURCE_FIXED / HOSTED_FINAL_HEAD_RECHECK_REQUIRED`; these findings are not `FIX_VERIFIED` until the new HEAD passes required Full CI and independent raw W1 verification. Keep the PR Draft and do not merge prematurely. The previous failing run/artifact remains part of the history.
