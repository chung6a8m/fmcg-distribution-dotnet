using System.Security.Claims;
using System.Text.Json.Serialization;
using Dapper;

namespace FmcgDms.Api.Persistence;

// Read-only engineering precheck. This is intentionally not sale admission.
public sealed record App03SalesReadinessFacts(bool ReceivePairValid, bool ProvenanceValid,
    bool IsolatedPair, int ReceiptLines, decimal? Quantity, decimal? Value, decimal ReceiptQuantity,
    decimal ReceiptValue, decimal LotQuantity, int ExpiredLots, bool ProfileMatches, bool LedgerMatches);

public static class App03SalesReadinessRules
{
    public static string[] Reasons(App03SalesReadinessFacts f)
    {
        List<string> reasons = [];
        if (!f.ReceivePairValid) reasons.Add("RECEIVE_PAIR_INVALID");
        if (!f.ProvenanceValid) reasons.Add("READINESS_PROVENANCE_INVALID");
        if (!f.IsolatedPair) reasons.Add("PAIR_NOT_ISOLATED");
        if (f.ReceiptLines <= 0 || f.Quantity is null or <= 0 || f.Value is null or <= 0)
            reasons.Add("NO_RECEIPT_STOCK");
        if (f.Quantity != f.ReceiptQuantity || f.Value != f.ReceiptValue)
            reasons.Add("Q_V_MISMATCH");
        if (f.Quantity != f.LotQuantity) reasons.Add("LOT_MISMATCH");
        if (f.ExpiredLots != 0) reasons.Add("EXPIRED_LOT");
        if (!f.ProfileMatches) reasons.Add("PROFILE_MISMATCH");
        if (!f.LedgerMatches) reasons.Add("LEDGER_MISMATCH");
        return reasons.ToArray();
    }
}

public sealed record App03SalesReadinessItem(Guid ReadinessId, Guid WarehouseId, string WarehouseCode,
    Guid SkuId, string SkuCode, string SkuName, string BaseUom,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Step,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Quantity,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Value,
    int ReceiptLines, string Status, IReadOnlyList<string> Reasons);
public sealed record App03SalesReadinessCatalog(DateTime BusinessDate, DateTime AsOf,
    IReadOnlyList<App03SalesReadinessItem> Pairs);

internal sealed partial class App02c1Service
{
    private sealed class SalesReadinessRow
    {
        public Guid ReadinessId { get; set; }
        public Guid WarehouseId { get; set; }
        public string WarehouseCode { get; set; } = "";
        public Guid SkuId { get; set; }
        public string SkuCode { get; set; } = "";
        public string SkuName { get; set; } = "";
        public string BaseUom { get; set; } = "";
        public decimal Step { get; set; }
        public decimal? Quantity { get; set; }
        public decimal? Value { get; set; }
        public int ReceiptLines { get; set; }
        public decimal ReceiptQuantity { get; set; }
        public decimal ReceiptValue { get; set; }
        public decimal LotQuantity { get; set; }
        public int ExpiredLots { get; set; }
        public bool ReceivePairValid { get; set; }
        public bool ProvenanceValid { get; set; }
        public bool IsolatedPair { get; set; }
        public bool ProfileMatches { get; set; }
        public bool LedgerMatches { get; set; }

        public App03SalesReadinessItem ToView()
        {
            var reasons = App03SalesReadinessRules.Reasons(new(ReceivePairValid, ProvenanceValid,
                IsolatedPair, ReceiptLines, Quantity, Value, ReceiptQuantity, ReceiptValue, LotQuantity,
                ExpiredLots, ProfileMatches, LedgerMatches));
            return new(ReadinessId, WarehouseId, WarehouseCode, SkuId, SkuCode, SkuName, BaseUom,
                Step, Quantity, Value, ReceiptLines, reasons.Length == 0 ? "PRECHECK_PASSED" : "BLOCKED", reasons);
        }
    }

    public Task<App03SalesReadinessCatalog> SalesReadinessCatalog(ClaimsPrincipal user, CancellationToken ct) =>
        InReceiptSession(user, async s =>
        {
            // Same guarded read transaction and current role as the receipt catalog.
            var date = await s.Db.QuerySingleAsync<DateTime>(s.Sql($"SELECT {App03FieldB.BusinessDate}", null));
            var at = await s.Db.QuerySingleAsync<DateTime>(s.Sql($"SELECT {App02c6Clock.SqlUtcNow}", null));
            var rows = await s.Db.QueryAsync<SalesReadinessRow>(s.Sql($"""
                SELECT r.Id AS ReadinessId, r.LocationId AS WarehouseId, w.Code AS WarehouseCode,
                    r.SkuId, k.Code AS SkuCode, k.Name AS SkuName, r.BaseUom, r.BaseStep AS Step,
                    bal.OnHandBaseQuantity AS Quantity, bal.OnHandCostAmount AS Value,
                    receipts.ReceiptLines, receipts.ReceiptQuantity, receipts.ReceiptValue,
                    lots.LotQuantity, lots.ExpiredLots,
                    CONVERT(bit,CASE WHEN eligible.WarehouseId IS NOT NULL THEN 1 ELSE 0 END) AS ReceivePairValid,
                    CONVERT(bit,CASE WHEN EXISTS (
                        SELECT 1 FROM dbo.C1Command c WHERE c.TenantId=r.TenantId AND c.ActorId=r.ActorId
                            AND c.CommandId=r.CommandId AND c.Kind='GR_RECEIVE_READY'
                            AND c.Code='APPLIED' AND c.HttpStatus=200 AND c.ResultId=r.Id
                    ) THEN 1 ELSE 0 END) AS ProvenanceValid,
                    CONVERT(bit,CASE WHEN
                        NOT EXISTS (SELECT 1 FROM dbo.App03ReceiptReadiness z WHERE z.TenantId=r.TenantId
                            AND (z.SkuId=r.SkuId OR z.LocationId=r.LocationId) AND z.Id<>r.Id)
                        AND NOT EXISTS (SELECT 1 FROM dbo.PhysicalStockOpening o WHERE o.TenantId=r.TenantId
                            AND (o.SkuId=r.SkuId OR o.StockLocationId=r.LocationId)
                            AND (o.SkuId<>r.SkuId OR o.StockLocationId<>r.LocationId))
                        AND NOT EXISTS (SELECT 1 FROM dbo.PhysicalStockBalance o WHERE o.TenantId=r.TenantId
                            AND (o.SkuId=r.SkuId OR o.StockLocationId=r.LocationId)
                            AND (o.SkuId<>r.SkuId OR o.StockLocationId<>r.LocationId))
                        AND NOT EXISTS (SELECT 1 FROM dbo.StockPool p WHERE p.TenantId=r.TenantId
                            AND (p.SkuId=r.SkuId OR p.StockLocationId=r.LocationId))
                        AND NOT EXISTS (SELECT 1 FROM dbo.StockRight p WHERE p.TenantId=r.TenantId
                            AND (p.SkuId=r.SkuId OR p.StockLocationId=r.LocationId))
                        AND NOT EXISTS (SELECT 1 FROM dbo.F03LotOpening o JOIN dbo.F03Lot f
                            ON f.TenantId=o.TenantId AND f.Id=o.LotId WHERE o.TenantId=r.TenantId
                            AND (f.SkuId=r.SkuId OR o.LocationId=r.LocationId))
                        THEN 1 ELSE 0 END) AS IsolatedPair,
                    CONVERT(bit,CASE WHEN NOT EXISTS (
                        SELECT 1 FROM dbo.App03GoodsReceiptLine d WHERE d.TenantId=r.TenantId
                            AND d.LocationId=r.LocationId AND d.SkuId=r.SkuId
                            AND (CONVERT(varbinary(48),d.BaseUom)<>CONVERT(varbinary(48),r.BaseUom)
                                OR d.BaseStep<>r.BaseStep OR d.Quantity % r.BaseStep<>0)
                    ) THEN 1 ELSE 0 END) AS ProfileMatches,
                    CONVERT(bit,CASE WHEN
                        NOT EXISTS (SELECT 1 FROM dbo.App03GoodsReceiptLine d
                            WHERE d.TenantId=r.TenantId AND d.LocationId=r.LocationId AND d.SkuId=r.SkuId
                            AND NOT EXISTS (SELECT 1 FROM dbo.LedgerEffect e
                                JOIN dbo.BusinessSource src ON src.TenantId=d.TenantId AND src.Id=d.SourceId
                                JOIN dbo.BusinessCommand c ON c.TenantId=src.TenantId AND c.Id=src.BusinessCommandId
                                WHERE e.TenantId=d.TenantId AND e.BusinessSourceLineId=d.SourceLineId
                                    AND e.EffectKey='RECEIPT-IN' AND e.LedgerKind='PHYSICAL_STOCK'
                                    AND e.CustomerId IS NULL AND e.SkuId=d.SkuId AND e.StockLocationId=d.LocationId
                                    AND e.QuantityDelta=d.Quantity AND e.AmountDelta=d.Amount
                                    AND src.SourceKind='GOODS_RECEIPT' AND c.Status='APPLIED' AND src.ActorId=c.ActorId))
                        AND (SELECT COUNT(*) FROM dbo.LedgerEffect e WHERE e.TenantId=r.TenantId
                            AND (e.SkuId=r.SkuId OR e.StockLocationId=r.LocationId))=receipts.ReceiptLines
                        THEN 1 ELSE 0 END) AS LedgerMatches
                FROM dbo.App03ReceiptReadiness r
                JOIN dbo.Sku k ON k.TenantId=r.TenantId AND k.Id=r.SkuId
                JOIN dbo.StockLocation w ON w.TenantId=r.TenantId AND w.Id=r.LocationId
                LEFT JOIN dbo.PhysicalStockBalance bal ON bal.TenantId=r.TenantId
                    AND bal.StockLocationId=r.LocationId AND bal.SkuId=r.SkuId
                LEFT JOIN ({ReceiptPairsSql}) eligible ON eligible.WarehouseId=r.LocationId
                    AND eligible.SkuId=r.SkuId AND eligible.ReceiveOnly=1
                CROSS APPLY (
                    SELECT COUNT(*) AS ReceiptLines,
                        CONVERT(decimal(28,3),COALESCE(SUM(d.Quantity),0)) AS ReceiptQuantity,
                        CONVERT(decimal(28,4),COALESCE(SUM(d.Amount),0)) AS ReceiptValue
                    FROM dbo.App03GoodsReceiptLine d
                    WHERE d.TenantId=r.TenantId AND d.LocationId=r.LocationId AND d.SkuId=r.SkuId
                ) receipts
                CROSS APPLY (
                    SELECT CONVERT(decimal(28,3),COALESCE(SUM(b.Quantity),0)) AS LotQuantity,
                        COALESCE(SUM(CASE WHEN l.ExpiresOn<@BusinessDate THEN 1 ELSE 0 END),0) AS ExpiredLots
                    FROM dbo.App03LotReceiptBasis b
                    JOIN dbo.F03Lot l ON l.TenantId=b.TenantId AND l.Id=b.LotId
                    WHERE b.TenantId=r.TenantId AND b.LocationId=r.LocationId AND l.SkuId=r.SkuId
                ) lots
                WHERE r.TenantId=@Tenant ORDER BY w.Code,k.Code,r.Id
                """, new { s.Tenant, BusinessDate = date }));
            return new App03SalesReadinessCatalog(date, at, rows.Select(row => row.ToView()).ToArray());
        }, ct);
}
