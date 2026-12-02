using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

internal static class App03FieldB
{
    internal static readonly string BusinessDate = $"CAST(({App02c6Clock.SqlUtcNow} AT TIME ZONE 'UTC') AT TIME ZONE 'SE Asia Standard Time' AS date)";

    // Used only in the guarded profile where F03 is installed.
    internal const string NonGiftSku = """
        NOT EXISTS (SELECT 1 FROM dbo.F07Program WHERE TenantId=k.TenantId AND GiftSkuId=k.Id)
        """;

    internal static string EligibleSku(bool settlement) => BaseEligibleSku + (settlement ? " AND " + NonGiftSku : "");

    private const string BaseEligibleSku = """
        k.BaseUom='EA'
        AND NOT EXISTS (SELECT 1 FROM dbo.F03Lot WITH (HOLDLOCK) WHERE TenantId=k.TenantId AND SkuId=k.Id)
        AND NOT EXISTS (SELECT 1 FROM dbo.F03Unit WITH (HOLDLOCK) WHERE TenantId=k.TenantId AND SkuId=k.Id)
        """;
}

public sealed partial class App01a2CommandService
{
    internal sealed record FieldBPrice(Guid PlanId, Guid QuotePolicyId, decimal UnitPrice);

    internal static Task<FieldBPrice?> ReadFieldBPrice(SqlConnection db, SqlTransaction tx,
        string tenant, string actor, Guid customerId, Guid skuId, CancellationToken ct) =>
        ReadFieldBPriceCore(db, tx, tenant, actor, customerId, skuId, ct, false);

    // Not wired into any sale route. B01D owns admission.
    internal static Task<FieldBPrice?> ReadB01CPrice(SqlConnection db, SqlTransaction tx,
        string tenant, string actor, Guid customerId, Guid skuId, CancellationToken ct) =>
        ReadFieldBPriceCore(db, tx, tenant, actor, customerId, skuId, ct, true);

    private static async Task<FieldBPrice?> ReadFieldBPriceCore(SqlConnection db, SqlTransaction tx,
        string tenant, string actor, Guid customerId, Guid skuId, CancellationToken ct, bool bCommercial)
    {
        var now = await db.ExecuteScalarAsync<DateTime>(Sql($"SELECT {App02c6Clock.SqlUtcNow}", null, tx, ct));
        var plan = await ApprovedPricePlan(db, tx, tenant, actor, customerId, now, ct, bCommercial);
        if (plan is not { TaxMode: "EXCLUSIVE", OrderDiscount: 0 }) return null;
        var quote = await db.QuerySingleOrDefaultAsync<C2CommercialPolicy>(Sql("""
            SELECT TOP(1) Id,Version,Decision,EffectiveFromUtc,EffectiveUntilUtc,Maker,Checker,
                ApprovedAtUtc,EvidenceRef,UnitPrice,DiscountPerUnit,TaxRate,TermsDays,CreditCap,SellerTimeZone
            FROM dbo.C2CommercialPolicy WITH (HOLDLOCK)
            WHERE TenantId=@Tenant AND CustomerId=@CustomerId AND SkuId=@SkuId AND EffectiveFromUtc<=@Now
                AND ((@B=1 AND EvidenceRef LIKE 'DEV-B-SALES-READY-01C:%') OR (@B=0 AND EvidenceRef NOT LIKE 'DEV-B-SALES-READY-01C:%'))
            ORDER BY Version DESC
            """, C2ClockParameters(new { Tenant = tenant, CustomerId = customerId, SkuId = skuId, B = bCommercial }, now), tx, ct));
        if (quote is not { UnitPrice: decimal price, TaxRate: 0, DiscountPerUnit: 0 }
            || !ValidC2Policy(quote, actor, now) || price != decimal.Truncate(price)
            || !(await ApprovedPlanQuotes(db, tx, tenant, plan.Id, ct)).Contains(quote.Id))
            return null;
        if (bCommercial)
        {
            if (price <= 0 || quote.TermsDays != 0 || quote.CreditCap != 0
                || !string.Equals(quote.EvidenceRef, plan.EvidenceRef, StringComparison.Ordinal))
                return null;
            if (await db.ExecuteScalarAsync<int>(Sql("""
                SELECT COUNT(*) FROM dbo.App03CommercialApproval a
                JOIN dbo.App03CommercialProposal p ON p.TenantId=a.TenantId AND p.Id=a.ProposalId AND p.Maker=a.Maker
                JOIN dbo.C1Command m ON m.TenantId=p.TenantId AND m.ActorId=p.Maker AND m.CommandId=p.CommandId
                    AND m.Kind='B_COMMERCIAL_PROPOSE' AND m.HttpStatus=200 AND m.Code='APPLIED' AND m.ResultId=p.Id
                JOIN dbo.C1Command c ON c.TenantId=a.TenantId AND c.ActorId=a.Checker AND c.CommandId=a.CommandId
                    AND c.Kind='B_COMMERCIAL_APPROVE' AND c.HttpStatus=200 AND c.Code='APPLIED' AND c.ResultId=a.PlanId
                WHERE a.TenantId=@Tenant AND a.PlanId=@Plan AND p.CustomerId=@Customer
                    AND a.Maker=@Maker AND a.Checker=@Checker
                    AND @Evidence='DEV-B-SALES-READY-01C:'+LOWER(REPLACE(CONVERT(varchar(36),p.Id),'-',''))
                """, new { Tenant = tenant, Plan = plan.Id, Customer = customerId, plan.Maker, plan.Checker,
                    Evidence = plan.EvidenceRef }, tx, ct)) != 1)
                return null;
        }
        return new(plan.Id, quote.Id, price);
    }
}
