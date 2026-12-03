# PR #231 — Reliability investigation (2026-12-03)

## Boundary

Preserve F231-03 at `4286382ef700d161c672372554dadf9a65862629` and all B01E.1/E.2 tests and raw oracle gates. [Historical review](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/231#issuecomment-7374066321) reports 725/726 tests, six complete business receipts; Full CI failed in core_sql and distribution. Neither historical failure is proof of a defect in F231-03.

## REL-75.6 observer deadlock

Original [core log](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/47068340874/job/144121371565) identifies SQL deadlock victim 58 in the read-only due-time polling query. Exact competing session and lock cycle are not recorded. Do not label the cycle confirmed without a matching redacted engine graph.

Candidate: explicit SNAPSHOT transaction for one consistent committed observation in the two nonce-owned scratch DBs of the existing regression only. Enable ALLOW_SNAPSHOT_ISOLATION before seed; preserve worker transactions, runtime isolation, 30s retry, 8s scheduler window and independent oracle. A controlled uncommitted update must remain invisible to the observer while its writer lock is held. No NOLOCK, retry, or changed production migration. Mixed-PID XE projection requires both actual worker and test PIDs and one exact DB; unrelated/unprojectable events are not evidence of zero deadlocks. Persist projected graph, capture counters, victim/observer SPIDs and provenance; do not persist XML/inputbuffer. Capture after the original outcome while the process remains alive. A failed or incomplete graph is not root-cause proof. Non-gating exact-source comparison runs one locking control and one snapshot candidate on fresh Windows runners; retain failures, never substitute for Full CI. A passing control means not reproduced.

## APP-02D.2 setup B Load

Original [distribution log](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/47068340874/job/144121371518) identifies the first B Load during SeedD2, 3-second HttpClient timeout with SocketException 995. The existing initial-session witness ended before SeedD2; no causal evidence of the original command state. Add an opt-in setup scope reusing managed SQL observer and proxy/API correlation. Record original C2-derived producer, command ID, source number, trip, right and expected quantity before sending. On failure read the owned SQL DB as the existing SELECT-only oracle user in one bounded consistent transaction; preserve command/source/manifest/ledger/movement/balance rows, never resend. A committed exact APPLIED source and manifest is post-commit with response not observed; a committed rejection is separate. Missing committed command at observation remains UNKNOWN until terminal rollback/nonexecution evidence is correlated. A blocked or failed snapshot is UNKNOWN. The explicitly marked setup Load now records bounded in-memory transaction stages (commit enter/returned, rollback enter/returned/not confirmed, SQL error number) inside the existing opt-in API correlation end record, not additional synchronous sink calls at the commit boundary. A terminal successful rollback before commit plus absent committed state can establish precommit failure; commit return plus exact committed effects establishes postcommit response not observed; absent/ambiguous terminal evidence stays UNKNOWN. Client terminal witness is recorded before SQL diagnostic collection. Do not infer HTTP-to-SPID from temporal proximity alone. Keep all prior deadlines and gates.

The existing REL-75.6B controlled-rollback regression also uses the shared due-time poller; explicitly enable snapshot only in its separately owned tenant-b scratch DB, preserving its original intentional 47/48 oracle and all other test paths. Both A and B of the main due-recovery test exercise the uncommitted-writer proof.

## Merge gate

- Independent review of candidate and actual raw evidence, including historical failures, redacted XE control/candidate, outcome classification, and no unresolved material reliability finding.
- Full 10/10 required workflows on final source, all 726 .NET tests executed and passing with zero skip, existing six distinct raw E1/E2 receipts and hosted verifier.
- No Owner B-write admission, E3, production or physical acceptance claim. No merge until evidence is available. Initial state: SOURCE_CANDIDATE / HOSTED_PENDING.
