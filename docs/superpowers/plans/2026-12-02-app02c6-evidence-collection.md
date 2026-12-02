# C.6 evidence collection repair

## Disposition and prerequisite

The requested B01A closeout and B01B implementation remain blocked. Main
`42ee0ec8e5f42b0b9b27c2843f09a02e9e6a83c6` passed nine companion workflows,
but [APP-00A attempts 1 and 2](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46793589904)
failed. Both C.6 browser executions passed 3/3 tests, then the collector recursively
entered Playwright's private `.playwright-artifacts-0` directory and received
`UnauthorizedAccessException`. DEV-09, DEV-10, advanced C.6 comparisons and the
generated PWA gate did not complete. Preserve the failed runs and their raw
artifacts; neither successful feature evidence nor a later repair can turn this
exact main SHA into a Full CI pass.

This is a separate collector repair, not B01B implementation. Its branch starts
at the exact main SHA above. The established defect is unnecessary traversal of
runner-owned output; the cause of the intermittent Windows directory access
failure is not established.

## Design

Keep Playwright's output directory, JUnit report, test cases, workers, retries,
timeouts and all acceptance gates unchanged. Write harness-owned JSON into the
existing run directory's `evidence/` sibling, outside `browser/`:

| Test identity | Required files |
| --- | --- |
| A | `A-sql-assertions.json`, `A-http-observations.json`, `A-browser-evidence.json` |
| B | `B-sql-assertions.json`, `B-http-observations.json`, `B-browser-evidence.json` |
| peer | `peer-sql-assertions.json`, `peer-http-observations.json` |

Each writer uses create-new semantics. The collector directly reads these eight
paths, validates nonempty arrays and assertion/browser identity, and hashes the
same bytes it parses. Missing, malformed, misbound or unreadable required files
fail. It never enumerates Playwright output or searches recursively for a
replacement. Recovery uses the exact A delivery command, with both A/B browser
receipts required. The final SQL review includes the eight-file hash inventory.
The existing upload path already includes the whole run directory.

## Implementation and verification plan

1. Preserve the exact-main failure receipt and verify the filesystem regression
   independently of the business database.
2. Add a pure BCL collector and focused filesystem tests for explicit paths,
   required-file failure, malformed or misbound evidence, ignored unrelated
   output, original recovery command and inventory hashes.
3. Move the existing browser JSON writes to the owned paths; replace both
   recursive scans in C.6 completion and recovery. Do not change business
   behavior, dependencies, workflows, schema or the approved matrix.
4. Run available local checks, independent review and all required final-source
   hosted workflows. Inspect actual C.6 raw assertions, complete SQL review,
   security/recovery/advanced cases, inventory hashes and the PWA gate.
5. Present the separate repair PR for merge. After authorized integration,
   verify the resulting main SHA and raw evidence before closing B01A or
   beginning the independent B01B PR. Do not relabel `42ee0ec8` as passed.

## Work ledger

| Task | Owner | Status |
| --- | --- | --- |
| Main evidence and bounded retry | evidence agent | Both failures preserved; B01A feature proof verified, Full CI blocked |
| Repair design | root + independent contract reviewer | Explicit owned evidence protocol selected |
| Collector and browser producer | root | Implemented; local BCL and retained-file probes passed |
| Filesystem regression tests | independent test agent | 52 focused cases implemented; hosted execution pending |
| Final-source review and hosted raw proof | reviewer + evidence agent | Independent source review found no P1/P2; hosted proof pending |
| Merge, new main verification, B01A closeout, B01B | Owner authorization / subsequent execution | Blocked by prerequisite |

## Local evidence and limits

The .NET 10.0.404 BCL probe reproduced `UnauthorizedAccessException` with the
original recursive algorithm against a private directory with no access. With
the same directory still inaccessible, the new collector read the eight owned
files, retained the exact A recovery command and matched every raw-byte SHA-256.
Deleting a required file still failed despite a nested shadow. A separate probe
read all 42 actual assertions and all eight unchanged evidence files retained
from main attempt 2 in the new layout. This validates the collector against the
existing producer data; it is not a new browser or complete C.6 execution.

The TypeScript source passes the local Node 24 parser and `git diff --check` is
clean. Pinned Node 26, the repository xUnit suite, LocalDB, the browser producer
and complete C.6/PWA acceptance require hosted final-source verification. No
local full-solution or business-database PASS is claimed.

### First hosted execution

Source `360836e4173ceb2fd59979869127b33ead356f14`, integration
`f479768de590d1dedeb437b8f301447a28182d08`, [APP-00A run 46811437979](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46811437979)
failed at build: xUnit2031 requires the predicate overload of `Assert.Single`
instead of filtering with `Where`. The follow-up changes that one test call,
retaining the same assertion and all 52 cases. No analyzer suppression or gate
change. No C.6 or new regression execution is claimed for that failed source.
