# B01E.3-W3A — Atomic B cash sale and writer-count witness

Status: **CLOSED / MAIN_FULL_CI_RAW_VERIFIED** (synthetic DEV only).

Post-merge closeout 2026-12-08: PR #237 merged at `b96060d37dc66aaff23d0c34878b5ab66df2ed4f`.
[Main APP-00A run 47999622731 attempt 1](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/47999622731/attempts/1):
10/10 workflows, 6/6 APP-00A jobs, FULL push classification, 856/856 TRX
(no skips). [Core SQL ZIP 16140748138](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/47999622731/artifacts/16140748138)
and [classification ZIP 16140397159](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/47999622731/artifacts/16140397159)
CRC/SHA-256 verified, 222 entries. Independently compared 56/56 SQL cells,
4/4 server-derived cash references, two distinct scratch nonces, original
source/command linkage, 51997 rollback and peer digest equality, one applied
and one quota rejection per tenant. Prior failed attempts remain historical
failures. No physical, Product UI, W3C/W3D or production acceptance is implied.
Next: [W3B product sale and persistent session](b01e3-w3b-product-cash-sale.md).
Base: `main` `000d1c3532054bb03b6b01eeb16a7fa12aef7106`.
Scope: synthetic DEV only, ordinary **nonce-owned** APP-03 successor IntegrationTest profile;
this is a distinct implementation PR. **Owner W2.01–W2.03 approved 2026-12-06**,
following the decisions recorded on PR #236.

## Authorized W3A behavior

The assigned **Trip Writer** explicitly confirms the **actual whole-VND cash counted**
at the moment they post an ordinary B sale. The cash count, B sale, delivery, stock
issue by FEFO, B quota/right consumption, priced receivable, cash receipt, AR
allocation, COGS and **CUSTODY** ledger effect are committed in **one existing
Serializable transaction**. A transaction failure rolls back everything, including
the writer-count evidence and the durable BusinessCommand row.

This is **not** independent pre-sale Accountant/Cashier verification. It does not
create an AP-06 `CASHIER_ACCEPTED` or move custody into the fund. The cashier later
counts the handover independently, and the Owner's W2.03 strict equality / discrepancy
CASE belongs to **W3C**. `VerifiedCashEvidence` is reused solely as the existing
CashReceipt foreign-key source; W3A rows are explicitly namespaced
`B01E3-W3A-<SHA256(tenant, producer, command)>`, with `VerifiedBy` equal to the
signed **writer**, never represented as an independent checker. Ordinary legacy
posting paths reject the W3A reference namespace. The W3A sale accepts no external
`VerificationEvidenceRef`, `VerifiedBy`, unit price, scope or custody approval.

The earlier W2 `B01E3_CASH_PROPOSE` `PENDING` proposals are never silently elevated,
consumed, converted, deleted or represented as money received. The separate
isolated B01E3 verifier remains isolated and AP-06 handover unchanged.

## Existing transaction owners and authority

- The original `App01c2BPostingService.PostSale` is the only sale/posting owner.
  W3A adds one atomic count mode in its existing `D2PostingContext`, not a
  second financial transaction or accounting implementation.
- `B01DLotSale` provides the original locked FEFO lot plan, issue lineage,
  committed stock-pair/source reconciliation and no oversale.
- The B01C approved price is read and frozen server-side, quantity must be
  positive whole EA, cash must equal the exact payable amount, currency `VND`,
  and the count confirmation must be explicit `true`.
- Live Sales grant and exact `C4DeliveryWriter` trip assignment are checked
  within transaction. Synthetic tenant/actor are read from signed identity;
  producer must match actor. Revoke means deny even the original outcome lookup.
- W1 address provenance is checked from the **original immutable C1 binding command**:
  its payload hash must bind the signed writer, selected ShipTo, outlet and
  **exact trip**. A valid legacy D2 address or a W1 binding for another trip
  cannot be substituted in W3A. This is rechecked inside the posting tx.
- Shared command lock, payload hash and `BusinessCommand` enforce same-payload
  replay / changed-payload conflict. The receipt reference additionally binds
  tenant + producer + command; another command cannot consume it.
- No new SQL schema or migration. No change to `business/`,
  `business.lock.json`, stock/ledger pricing contracts or prior oracle fixtures.
  Ordinary host remains 404 unless `B01OwnerWarehouseAdmission` admits the
  exact IntegrationTest nonce-owned successor profile. Isolated verifier flags
  remain forbidden in this ordinary profile.

## API contract (only inside the qualified ordinary host)

`POST /api/synthetic/app03/b-cash/sales`:

```json
{
  "producerId": "signed-trip-writer",
  "commandId": "original-command-id",
  "sourceNumber": "original-source-number",
  "tripId": "00000000-0000-0000-0000-000000000000",
  "customerId": "00000000-0000-0000-0000-000000000000",
  "shipToSnapshotId": "00000000-0000-0000-0000-000000000000",
  "selectionId": "00000000-0000-0000-0000-000000000000",
  "outletId": null,
  "tripManifestLineId": "00000000-0000-0000-0000-000000000000",
  "skuId": "00000000-0000-0000-0000-000000000000",
  "baseQuantity": 2,
  "countedCashAmount": 40000,
  "currency": "VND",
  "counted": true
}
```

The GUIDs above are **contract placeholders only**, not valid posted inputs.
All are source-bound and validated by the server. Unknown JSON members are
rejected, and the server derives unit price and cash-evidence identity.

`GET /api/synthetic/app03/b-cash/sales/{tripId}/{producerId}/{commandId}`
reads the durable, assigned actor/trip-scoped original BusinessCommand outcome,
including rejected commands, without posting or changing any source. The
W3A-specific terminal outcome codes are `B01E3_W3A_POSTED` and
`B01E3_W3A_REJECTED` (canonical status and rejection reason remain unchanged).
Both are persisted in the original transaction and exact actor, producer,
command, trip and W3A profile are required on lookup; a legacy B sale
outcome is never returned as a W3A result. No schema change is needed.

## Acceptance matrix — synthetic Windows LocalDB

- **2 physical tenant databases**, one independent `SqlScratch` nonce per theory:
  create real receipt lots EARLY 4 / LATE 6, promote, approve B price VND 20,000,
  bind actual W1 address, grant quota 5 and load 4 using existing warehouse
  transaction owners. Preserve one unrelated original W2 PENDING proposal.
- **Negative/auth:** default ordinary route/connection not authorized; warehouse
  cannot post; peer cannot use the trip; explicit count, currency, cash amount and
  ShipTo all required; prior B, independently verified cash and policy gates unchanged.
- **Rollback:** SQL trigger `51997` faults after lot issue; compare all B01D
  accounting/stock/business tables before and after, with no durable original outcome.
- **Replay/recovery:** rebuild service on same DB; lookup original, exact-id replay,
  changed amount/confirmation conflict; live Sales grant revocation denies lookups
  and replays.
- **Race:** two independent commands compete for the last 2 EA; one commits, one
  is rejected without ghost cash or double stock issue.
- **SQL oracle:** exact sale quantity 4, cash 80,000, cash applied 80,000,
  AR outstanding 0, custody 80,000, fund 0, FEFO EARLY 4 / LATE 0, writer
  counted rows 2 and original W2 PENDING 1. Per sale: 2 EA / VND 40,000,
  COGS VND 24,000. In addition, actual quota counter and quota ledger consumption
  are each 4 EA, COGS ledger total is VND 48,000, net CUSTODY is VND 80,000,
  and both FUND ledger row count and cashier acceptance count are zero.
  Peer DB digest unchanged.
- Required `APP-00A core_sql` tests plus `tools/verify_b01e3_w3a.py`
  and 32 negative mutants (56/56 literal SQL cells). The Python gate re-derives the server-reference hash,
  literal SQL values, two original source rows and source/run/attempt provenance;
  it fails closed for missing or duplicate tenant receipts.
- Full required CI at **final source HEAD**, independent inspection of raw
  receipts and blocking-findings resolution **before merge**. After merge a
  separate main Full CI receipt is required. No `PASS` is claimed from
  source-only or static checks.

## Excluded work

**W3B:** Product sale screen, real Chromium, deliberate lost ACK, Windows host
Stop/Resume across new processes and browsers, UI source lookup.

**W3C:** strict independent AP-06 handover count / discrepancy CASE,
assignee/due-date/evidence and forward-only correction.

**W3D:** B-only + fully Mixed A/B, returns, close, D4, NextDay and complete
integrated acceptance.

This PR does not enable normal owner production sale/write admission,
credit, bank transfer, overpayment, refunds, partial cash acceptance, implicit
verified proposals, offline business writes or any real-money Pilot/Go-Live.

## Independent review findings (2026-12-08)

- F237-01: on source `8eb16226`, APP-00A run `47659553182` attempt 2,
  both W3A SQL theories failed at the non-existent ShipTo negative case
  (854/856 .NET PASS, raw artifact `15998225756`). The existing eligibility
  guard correctly rejected before D2 selection validation. Keep that guard;
  assert its actual reason and exercise the D2 selection guard separately
  using an existing ShipTo and invalid selection. Retain the real other-trip W1 negative.
- F237-02: ID-only W3A lookup previously selected any terminal D2 sale scope
  for the same writer/trip. Persist and require explicit W3A terminal outcome
  codes, including rejections; bind exact case-sensitive identities. Regress
  legacy rejection and reserved evidence namespace, W3A rejected lookup,
  wrong-trip lookup, posted replay and original SQL source linkage.
- F237-03: raw verifier previously accepted any string original source and
  did not prove lookup-to-row provenance. Require source linkage and W3A
  outcome-profile evidence with additional negative mutations.

- F237-04: on source `42f3cb0a`, APP-00A run `47954076220` attempt 2,
  both W3A theories failed at the first aggregate SQL oracle (SQL error:
  ambiguous AppliedAmount and BaseQuantity). Raw artifact `16123826443`
  contains 854/856 passing TRX tests and two incomplete receipts, each with
  a successful 51997 rollback digest witness. Qualify allocation, receivable,
  and delivery-issue columns by their originating table aliases. Keep all
  literal expectations and original assertions.
- F237-05: the oracle filtered fund by nonexistent-for-acceptance effect key
  CASH-FUND, whereas AP-06 writes FUND-IN with LedgerKind=FUND; the prior
  custody sum also only counted incoming effects. Use ledger kinds FUND and
  CUSTODY to measure net balances. Assert zero fund rows and zero
  CashHandoverAcceptance rows (even offsetting entries cannot hide acceptance).
  Independently check consumed quota counter, quota ledger quantity and COGS
  ledger total. Five additional literal cells per tenant, five negative
  mutants, no changes to runtime or existing gates.

Prior attempts and incomplete receipts remain historical failures. These
changes are source fixes only until final-HEAD hosted Full CI and independent
raw review succeed. W3B–W3D and production gates remain outside W3A.
