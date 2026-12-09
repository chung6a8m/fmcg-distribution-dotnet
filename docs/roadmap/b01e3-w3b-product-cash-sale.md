# B01E.3-W3B — Product UI & Persistent Session

Status: **CLOSED / MAIN_FULL_CI_RAW_VERIFIED** (synthetic DEV only).

Post-merge closeout: [PR #240 main raw review](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/240#issuecomment-7537007811), main `e0e198023bee41bf79d5539ebd078c967d72263b`. [APP-00A 48089307847 attempt 2](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/48089307847/attempts/2), 10/10 workflows, 6/6 jobs. FULL classification 16180793021 and core SQL 16182846252 from attempt 1: 856/856 TRX and 56/56 W3A SQL cells. Main APP-03 16187896874 and browser 16187248544 from attempt 2: 4/4 standalone Chromium/JUnit cases, 6/6 SQL checkpoints, 108/108 numeric cells, 72/72 source-row fields, two recomputed references, 192 digest comparisons, 14 denials, both revocations/restores and both owned DBs preserved across six distinct processes; owned cleanup. Fourteen W3B files match across archives. Six ZIPs including attempt-1 evidence match SHA-256/CRC (2,160 entries). Attempt 1 predecessor warehouse gate failed on repeated Vite PID 2672 (16180949701); attempt 2 passed unchanged. Root cause not established; retain failure. Simultaneous-tab/isolated failed-refresh residual coverage remains. No physical or production acceptance. Next: [W3C cash handover discrepancy](b01e3-w3c-cash-handover-discrepancy.md).
Base: main `b96060d37dc66aaff23d0c34878b5ab66df2ed4f` (W3A main raw verified).
Owner W2.01–03 remain binding. Synthetic nonce-owned ordinary successor only.

## Product path

- `/work/b-cash-sale` is the field product lane in the exact ordinary qualified
  host using the existing signed Sales capability (same admission as W3A).
  The FieldTrips link uses this lane when qualified. The legacy D2 catalog,
  isolated verifier, W2 PENDING proposal page and their gates stay intact.
- New read-only `GET /api/synthetic/app03/b-cash/trips/{tripId}/sale-workspace`
  uses the original live actor/trip writer and locks. With all W1 binding
  identifiers it proves immutable address provenance, calculates FEFO available
  quantity using the B01D read helper and reads B01C approved price. The POST
  continues to be the single W3A transaction; price is never supplied by client.
- Positive whole EA, positive exact whole VND, explicit unchecked actual cash
  count. No payment witness selector, bank/credit/refund or AP-06 acceptance.
- Strict local original JSON journal by signed session/tenant/actor; write and
  read back before POST, Web Lock per journal key, refuse writes if unavailable,
  no automatic retry. Explicit GET original or same-body replay; conflict,
  uncertain response and inaccessible storage retain/lock the original.
- Server history (50 most recent posted W3A sources) and scoped original
  GET support a fresh browser after host restart. Same browser profile retains
  unresolved original; a different browser cannot reconstruct an uncommitted
  command that never reached the server. No offline write or credentials in
  the journal. Current authorization and W3A outcome code are authoritative.
- SQL service regression extends the two existing W3A scratch theories with
  read-only quote/FEFO/binding and source history checks. No W3A assertions removed.

## Required before W3B acceptance

Real Chromium in both physical nonce-owned synthetic LocalDB databases, with
actual ordinary DEV executable (not isolated verifier and not mocked API):
prepare W1 address + real approved B price, receipt lots, grant quota, open
vehicle and load; confirm cash only via Product UI, intercept one POST after
real commit and drop response, assert original exact JSON retained and no
automatic POST; Stop API/Vite processes, Resume same owned databases and fresh
credentials, open new browser and use UI source history/GET to verify original.
Also exercise same-browser journal recovery and explicit same-ID replay,
changed payload conflict, revoked and cross-tenant actor/trip, malformed saved
journal, offline and count-reset guards. Independently capture raw SQL before
and after post and resume: exact stock/lot/quota/AR/cash/custody/COGS source
linkage, no duplicate, W2 PENDING unchanged, FUND and cashier acceptance zero,
peer digest unchanged, actual DB identity/nonce and process exits, exact
source/run/attempt. Keep failure artifacts before cleanup and add fail-closed
inventory verification to APP-00A; no weakening of existing CI gates.

The integrated browser/SQL runner and verifier remain mandatory before merge.
W3C discrepancy CASE and W3D mixed integrated journey remain separate.

### Integrated candidate added

`VerifyB01E3W3BProduct` now runs against the ordinary owned DEV host: default-off Start, approved price and receipt preparation, qualified Resume with W1/PENDING W2/quota/open/load, real browser sale with lost ACK and original journal lookup, same-body replay and conflict, then Stop/Resume with fresh Chromium and source-history lookup. The independent Python gate checks browser inventory, literal stock/cash/AR/custody/COGS, source linkage, original cash reference, DB ownership and unchanged peer/restart table digests. Source candidate only; CI and independent raw review are still mandatory before merge. No hosted execution is claimed yet.


### Independent review follow-up (PR #240)

Initial Full CI run 48049590955 attempt 1, source aeac2b53059592ce7f7f20de6bbdc785f35e4c13, failed before W3B Chromium at tenant-b quota grant. The scratch day bootstrap assigns its C3 writer to the existing dual-role peer actor, not the peer warehouse-only Receiver. Use the assigned credential for preparation; keep the separate warehouse-only credential for Sales denials, verify C3 writer assignment and retain structured HTTP/outcome preparation receipts. No role or assignment is widened.

Require explicit same-body browser replay after real lost ACK, another lost replay ACK followed by GET, malformed journal retention, offline/count-reset guards, and current Sales revocation of a real held lookup on owned scratch with restoration. Require the four standalone Chromium receipts and four JUnit results to match the aggregate, unique old-host credential/stage coverage, and distinct process identities. Failed quote reload clears the previous confirmation; concurrent-tab writes must not queue stale confirmations. These are source fixes only, pending final-HEAD Full CI and independent raw verification.
