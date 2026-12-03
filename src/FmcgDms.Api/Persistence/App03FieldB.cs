using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    private sealed record BCommercialProof(Guid ProposalId, Guid ProposalCommandId, Guid ApprovalCommandId,
        int ExpectedVersion, string Payload, byte[] ProposalRequestHash, byte[] ApprovalRequestHash, DateTime PlanFrom);
    private sealed record BCommercialLinkedQuote(Guid Id, Guid SkuId, decimal UnitPrice);

    internal static Task<FieldBPrice?> ReadFieldBPrice(SqlConnection db, SqlTransaction tx,
        string tenant, string actor, Guid customerId, Guid skuId, CancellationToken ct) =>
        ReadFieldBPriceCore(db, tx, tenant, actor, customerId, skuId, ct, false);

    // B01D isolated verifier uses this separate B price; legacy Field B remains on its own reader.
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
            || !ValidC2Policy(quote, actor, now) || price != decimal.Truncate(price))
            return null;
        var linkedIds = await ApprovedPlanQuotes(db, tx, tenant, plan.Id, ct);
        if (!linkedIds.Contains(quote.Id)) return null;
        if (bCommercial)
        {
            if (price <= 0 || quote.TermsDays != 0 || quote.CreditCap != 0
                || !string.Equals(quote.EvidenceRef, plan.EvidenceRef, StringComparison.Ordinal))
                return null;
            var proof = await db.QuerySingleOrDefaultAsync<BCommercialProof>(Sql("""
                SELECT p.Id AS ProposalId,p.CommandId AS ProposalCommandId,c.CommandId AS ApprovalCommandId,
                    p.ExpectedVersion,p.Payload,m.RequestHash AS ProposalRequestHash,c.RequestHash AS ApprovalRequestHash,
                    f.EffectiveFromUtc AS PlanFrom
                FROM dbo.App03CommercialApproval a
                JOIN dbo.App03CommercialProposal p ON p.TenantId=a.TenantId AND p.Id=a.ProposalId AND p.Maker=a.Maker
                JOIN dbo.F04PricePlan f ON f.TenantId=a.TenantId AND f.Id=a.PlanId
                    AND f.CustomerId=p.CustomerId AND f.Version-1=p.ExpectedVersion
                    AND f.Maker COLLATE Latin1_General_100_BIN2=a.Maker
                    AND f.Checker COLLATE Latin1_General_100_BIN2=a.Checker AND f.ApprovedAtUtc=a.ApprovedAtUtc
                JOIN dbo.C1Command m ON m.TenantId=p.TenantId AND m.ActorId=p.Maker AND m.CommandId=p.CommandId
                    AND m.Kind='B_COMMERCIAL_PROPOSE' AND m.HttpStatus=200 AND m.Code='APPLIED' AND m.ResultId=p.Id AND m.HashVersion=1
                JOIN dbo.C1Command c ON c.TenantId=a.TenantId AND c.ActorId=a.Checker AND c.CommandId=a.CommandId
                    AND c.Kind='B_COMMERCIAL_APPROVE' AND c.HttpStatus=200 AND c.Code='APPLIED' AND c.ResultId=a.PlanId AND c.HashVersion=1
                WHERE a.TenantId=@Tenant AND a.PlanId=@Plan AND p.CustomerId=@Customer
                    AND a.Maker=@Maker AND a.Checker=@Checker
                    AND f.EvidenceRef COLLATE Latin1_General_100_BIN2=
                        'DEV-B-SALES-READY-01C:'+LOWER(REPLACE(CONVERT(varchar(36),p.Id),'-',''))
                """, new { Tenant = tenant, Plan = plan.Id, Customer = customerId, plan.Maker, plan.Checker }, tx, ct));
            if (proof is null) return null;
            var proposalHash = SHA256.HashData(Encoding.UTF8.GetBytes("B_COMMERCIAL_PROPOSE\n" + proof.Payload));
            if (!CryptographicOperations.FixedTimeEquals(proposalHash, proof.ProposalRequestHash)) return null;
            var approval = new App03CommercialApproveInput(proof.ApprovalCommandId, proof.ProposalId,
                Convert.ToHexString(proposalHash), true);
            var approvalHash = SHA256.HashData(Encoding.UTF8.GetBytes("B_COMMERCIAL_APPROVE\n"
                + JsonSerializer.Serialize(approval, C1Validation.Json)));
            if (!CryptographicOperations.FixedTimeEquals(approvalHash, proof.ApprovalRequestHash)) return null;
            App03CommercialProposalInput? input;
            try { input = JsonSerializer.Deserialize<App03CommercialProposalInput>(proof.Payload, C1Validation.Json); }
            catch (JsonException) { return null; }
            if (input is null || input.CommandId != proof.ProposalCommandId || input.CustomerId != customerId
                || input.ExpectedVersion != proof.ExpectedVersion
                || App03CommercialRules.ParseB(input) is not { } values
                || values.From != proof.PlanFrom || values.Until != plan.EffectiveUntilUtc)
                return null;

            // Immutable rows are not enough: an additional INSERT into the quote
            // set must not authorize an unapproved price or SKU. Match the full
            // linked set and its exact metadata to the maker/checker payload.
            var linked = (await db.QueryAsync<BCommercialLinkedQuote>(Sql("""
                SELECT q.Id,q.SkuId,q.UnitPrice
                FROM dbo.F04PlanQuote l
                JOIN dbo.F04PricePlan f ON f.TenantId=l.TenantId AND f.Id=l.PlanId
                JOIN dbo.C2CommercialPolicy q ON q.TenantId=l.TenantId AND q.Id=l.PolicyId
                WHERE l.TenantId=@Tenant AND l.PlanId=@Plan AND q.CustomerId=f.CustomerId
                    AND q.Decision='APPROVED' AND q.EvidenceRef COLLATE Latin1_General_100_BIN2=f.EvidenceRef COLLATE Latin1_General_100_BIN2
                    AND q.EffectiveFromUtc=f.EffectiveFromUtc AND q.EffectiveUntilUtc=f.EffectiveUntilUtc
                    AND q.Maker COLLATE Latin1_General_100_BIN2=f.Maker COLLATE Latin1_General_100_BIN2
                    AND q.Checker COLLATE Latin1_General_100_BIN2=f.Checker COLLATE Latin1_General_100_BIN2
                    AND q.ApprovedAtUtc=f.ApprovedAtUtc
                    AND q.UnitPrice>0 AND q.DiscountPerUnit=0 AND q.TaxRate=0 AND q.TermsDays=0 AND q.CreditCap=0
                    AND q.SellerTimeZone='Asia/Ho_Chi_Minh'
                """, new { Tenant = tenant, Plan = plan.Id }, tx, ct))).ToArray();
            if (linked.Length != linkedIds.Count || linked.Length != values.Quotes.Length
                || linked.Select(q => q.SkuId).Distinct().Count() != linked.Length
                || !linked.Any(q => q.Id == quote.Id && q.SkuId == skuId && q.UnitPrice == price)
                || linked.Any(q => !values.Quotes.Any(v => v.SkuId == q.SkuId && v.UnitPrice == q.UnitPrice)))
                return null;
        }
        return new(plan.Id, quote.Id, price);
    }
}
