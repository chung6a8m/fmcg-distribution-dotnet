# Issue #244 — December 2026 .NET security servicing

Status: SOURCE_FIXED / FINAL HEAD CI AND RAW REVIEW PENDING. Base: `8325902605a0539347e0d5973d99c1e88b46da80`. Scope is nonproduction servicing only; no merge authorization, physical PREPROD or production acceptance.

## Observed baseline failure

PR #243 at source `98b446a45651da8c4ffb150abe90c31aac701f20`, checkout `46941f1fe04df1f8cfe8bc1bccaecf94f5c9bf91`:
- [B.2 runtime](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/48514664954/job/149041722707)
- [B.7 source safety](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/48514665207/job/149041704743)

Both errors originate in the shared baseline (not a demonstrated W3D regression). NU1902 Identity EF 10.0.15 and NU1903 Microsoft.Bcl.Cryptography 10.0.2 must be eliminated, not suppressed.

## Servicing selection

- [Microsoft December .NET servicing release](https://dotnet.microsoft.com/en-us/download/dotnet/10.0): SDK 10.0.405, .NET/ASP.NET Core 10.0.16, released 2026-12-08.
- [GHSA-47j5-f64q-w7xc](https://github.com/advisories/GHSA-47j5-f64q-w7xc): Identity.EntityFrameworkCore fixed at 10.0.16; [NuGet](https://www.nuget.org/packages/Microsoft.AspNetCore.Identity.EntityFrameworkCore/10.0.16).
- [GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg): Bcl.Cryptography fixed at 10.0.16; [NuGet](https://www.nuget.org/packages/Microsoft.Bcl.Cryptography/10.0.16).

Advance the existing .NET 10.0.15 framework package pins to 10.0.16 together; explicitly reference the fixed Bcl.Cryptography package in the affected Identity project with central version management. Do not enable solution-wide central transitive pinning, change target framework/feature band, upgrade unrelated major/minor packages, or alter warning/audit policy. Align SDK setup/assertions and API/Worker build/runtime images; preserve historical predecessor sources and tests.

## Verification (required before merge)

1. Inspect full diff against exact main base; immutable business contract, application logic, migrations, test expectations, workflow triggers/required job names and existing gates must be preserved. Verify all executable SDK/runtime pins.
2. Full B.2 job runs `tools/audit_dotnet_servicing.py` using a fresh NuGet package/HTTP cache. It enumerates all tracked csproj files (including outside the slnx), requires audit-as-error for direct/transitive packages, records versioned complete and vulnerable-only inventories and verifies the affected resolved versions. Receipt and raw logs/JSON are included in existing CI evidence. The predecessor bridge inventory targets the current source only; actual historical binary integration remains an independent existing gate.
3. Verify both actual API/Worker OCI runtime inventories contain Microsoft.NETCore.App and Microsoft.AspNetCore.App 10.0.16, and retain runtime negative and TLS Vault ACL/audit tests. SDK/install image availability and compatibility must be established by successful hosted restore/build, not merely release metadata.
4. Full CI: require all original jobs, especially B.2, B.3 identity (including LocalDB), B.5 authorization, B.7 recovery, and APP-00A original regressions. Independently inspect raw TRX, SQL, OCI and security receipts and bind to PR source SHA, actual checkout SHA, run ID/attempt. Investigate any new warning or failure without retrying business commands, waivers or weakening gates.
5. Only after independent review, complete final-HEAD Full CI and separate Owner merge approval, merge and verify exact main Full CI/raw evidence. Then integrate qualified main into #243 and requalify all original W3D gates. Do not close Issue #244 until main qualification is recorded.

No historical results, physical/production gates or Owner acceptance are advanced by this candidate. Local .NET SDK and complete hosted execution are not available in the authoring session; no restore, test, or OCI PASS is claimed yet.

## Independent review of 80bcd5a53ef4c71406e35cbb3a36d43bd1b12f5e

- F245-01 (P1): original B.2 audit passed 23/28 projects; APP-00A all four execution workers failed restore with NU1903 Bcl.Cryptography 10.0.2 in DEV API and its consumers. B.3, B.5 and B.7 succeeded. [Core log](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/48610661725/job/149382514336), [B.2 audit log](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/48610661500/job/149382968579). Explicitly reference Bcl.Cryptography in DEV API with the existing central 10.0.16 pin; all five affected graphs must resolve 10.0.16. No broad transitive pinning.
- F245-02 (P2): the audit did not require Bcl.Cryptography in DEV consumers and did not bind the vulnerable-only report to the requested project. Require the explicit resolved patch, bind both reports, reject report problems, add focused regression tests.
- F245-03 (P1, source-confirmed prospective blocker): three pinned historical predecessor sources still have old central pins and no Bcl reference. Rebuilding their exact old dependency graphs under current audit would risk NU1903. Scope the MSBuild servicing overlay only to their historical DEV API project in hosted scratch CI. Keep all three prior SHAs, source identity/loaded assembly equality, migration profiles, two-tenant SQL, replay and recovery assertions. Record `HISTORICAL_SOURCE_SERVICED_DEPENDENCIES` with overlay SHA-256, resolved inventories and original-source cleanliness; do not call this byte-identical historical dependency or binary reproduction. Original historical receipts retain their original provenance. This is a limited change in build inputs, requiring explicit review/Owner acceptance before merge; no waiver, suppression or skipped test.

Requalification: verify the complete 28-project inventory, B.2 images, original APP-00A predecessor scenarios and each new source-bound servicing receipt on final HEAD. No old CI result is carried forward as final HEAD PASS.
