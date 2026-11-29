# Issue #188 — DEV-F05 C3 load witness (diagnostic only)

Status: SOURCE_CANDIDATE / ROOT_CAUSE_UNCONFIRMED. Baseline main 16b549a780ad3288b56a0738898466766e77a660. Keep original PR #187 failure, no attempt replacement.

- PR #187 source 0c0384a3, checkout c8663d7e, APP-00A 46224132766 job 141225370400: 5s assertion waiting for loaded 2 EA; role-check SQL cancellation after browser failure. No durable command outcome established.
- PR #187 source 66408c66, checkout f1868fa7, APP-00A 46226459518 attempt 1: required Full CI 10/10 workflows passed, DEV-F05 SQL receipt 15296427269 with six matching checkpoints, MAIN 2 EA / 6667 VND, AR 20000, peer effects zero. Not a root-cause fix.
- APP-03 matrix 46226459408 Field baseline/2: navigation B-only correct, D2 trip list pending; CatalogD1 and ListD2Trips cancellation. Settlement baseline/1: GET C2 catalog timeout at CheckPredecessor before upgrade. Separate windows, no causal link established.

Four fresh hosted Windows cells (baseline/instrumented x 2), original DEV-F05 once each, fail-fast false. Receipt before setup, separate setup/scenario disposition, original browser/SQL/LocalDB and redacted LAB-E02 artifacts. Only diagnostic arm opts in, no change to required workflows, canonical Vite config or package locks. Baseline original launcher without diagnostic headers/observer. Preserve 5s locator, 150s test and all original business assertions.

Reuse fixed same-origin DEV proxy and API trace. Attach correlation to original C3 load, rights/trips, preceding C2 confirm/orders; direct guard confirm/orders use the same protocol. Network start/headers/finished/failed, load assertion boundary, API/proxy events and numeric SQL errors only. No raw URL, token, body, exception text or raw network trace. No interception/retry. Managed observer scoped to owned dev-f05/browser tenant-a with existing startup/cleanup, 250ms cadence, one connection, 90s/2MB bounds. Missing usable samples around the load are INCOMPLETE, not proof of no contention. Other scopes unchanged.

On browser failure, parent may read original C3 command once from outside-workspace private two-GUID handoff. Same-connection ownership/binding guard; bounded read-committed SQL query records command scope, APPLIED/REJECTED counts, manifest source and source ledger counts, and stock quantities; never publishes IDs. File deleted at cleanup and not uploaded. Missing handoff/read/observer is incomplete. A missing row is not proof of rollback, and the read is neither final oracle nor atomic snapshot. SQL samples are temporal, not unique HTTP-to-SPID proof.

Review source/checkout/run/attempt, browser/proxy/API correlation and sample bracket around click/assertion, terminal and cleanup, no additional load; baseline has no diagnostic markers. Inspect all negative receipts. If causal evidence justifies runtime change, propose a separate minimal PR and deterministic regression. No merge or Issue #188 closure on passing samples alone.
