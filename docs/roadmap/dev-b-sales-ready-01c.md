# DEV-B-SALES-READY-01C — Commercial B cash-only

**SOURCE_CANDIDATE / HOSTED_VERIFICATION_PENDING / SYNTHETIC_NONPRODUCTION.** Base main `c59c958623d665139dbd830b89102088bd71b6b1`, [B01B exact-main closeout](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/227#issuecomment-7349218281). Parent [roadmap](dev-b-sales-ready-01.md).

- Reuse the A commercial proposal/approval tables, C1 receipt and existing independent checker grant, C2CommercialPolicy, F04PricePlan/F04PlanQuote. No migration or ledger. B scope is explicit in route, distinct immutable C1 kinds B_COMMERCIAL_PROPOSE/B_COMMERCIAL_APPROVE, B-domain proposal hash and DEV-B-SALES-READY-01C evidence reference. No A proposal/hash can approve B.
- B only in guarded integrated successor profile. Existing A and legacy B pricing reads exclude B-scope plan and quote. New B read requires the B marker, approved plan and linked quote, cash-only terms and immutable B proposal/approval C1 provenance. It is not connected to a sale route.
- Existing unique versions remain customer-wide and monotonic; A/B can coexist for customers with exclusively owned A/B commercial history. Same-lane newest started version and complete quote set govern; concurrent other-lane approval can require refreshing the shared expected version. Legacy/fixture plans and snapshots remain immutable. No fallback to A for B.
- Explicit positive whole VND price, EXCLUSIVE, zero tax, discount, terms and credit cap. EA factor/step 1, exactly one unit, non-gift, committed stock-readiness lineage and lot existence. A/B proposal, authorization, receipt and pending identity independently scoped.
- Shared compact commercial workspace, separate B path and pending key, explicit unchecked confirmation, no offline write. No B01D sale admission and bWriteEnabled remains false.

## Verification
Candidate, not acceptance. Exact-head Full CI, independent review and raw SQL/browser evidence required: invalid/expired/stale, same-ID lookup/replay/conflict, role/peer isolation, independent approval, concurrent version, actual rollback, same DB Resume, A/legacy isolation, no stock/finance/Confirm snapshot mutation, actual browser propose/approve and lost response. Do not relax prior gates or transfer B01B evidence. Physical PREPROD/Owner laptop acceptance separate. No local Windows/LocalDB or .NET execution.
