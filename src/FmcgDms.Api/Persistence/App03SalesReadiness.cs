using System.Security.Claims;
using System.Text.Json.Serialization;
using Dapper;

namespace FmcgDms.Api.Persistence;

// Both sale and receipt eligibility use the same committed source lineage.
// A foreign key to any C1 command alone does not establish an APPLIED promotion.
internal static class App03SalesReadinessSql
{
    internal const string CommittedTransitionJoins = """
        JOIN dbo.App03ReceiptReadiness rr ON rr.TenantId=sr.TenantId AND rr.Id=sr.ReadinessId
            AND rr.LocationId=sr.LocationId AND rr.SkuId=sr.SkuId
            AND rr.WarehouseVersion=sr.WarehouseVersion AND rr.BaseStep=sr.BaseStep
            AND CONVERT(varbinary(48),rr.BaseUom)=CONVERT(varbinary(48),sr.BaseUom)
        JOIN dbo.C1Command rc ON rc.TenantId=rr.TenantId AND rc.ActorId=rr.ActorId AND rc.CommandId=rr.CommandId
            AND rc.Kind='GR_RECEIVE_READY' AND rc.Code='APPLIED' AND rc.HttpStatus=200 AND rc.ResultId=rr.Id
        JOIN dbo.C1Command pc ON pc.TenantId=sr.TenantId AND pc.ActorId=sr.ActorId AND pc.CommandId=sr.CommandId
            AND pc.Kind='GR_A_STOCK_READY' AND pc.Code='APPLIED' AND pc.HttpStatus=200 AND pc.ResultId=sr.Id
        """;

    internal static string CommittedStockPairs => $"""
        SELECT sr.TenantId,sr.SkuId,sr.LocationId
        FROM dbo.App03SalesStockReady sr
        {CommittedTransitionJoins}
        JOIN dbo.StockLocation w ON w.TenantId=sr.TenantId AND w.Id=sr.LocationId
        JOIN dbo.Sku k ON k.TenantId=sr.TenantId AND k.Id=sr.SkuId
        JOIN dbo.F03Unit u ON u.TenantId=sr.TenantId AND u.SkuId=sr.SkuId
            AND u.Factor=1 AND u.Step=sr.BaseStep
            AND CONVERT(varbinary(48),u.UomCode)=CONVERT(varbinary(48),sr.BaseUom)
        JOIN dbo.StockPool p ON p.TenantId=sr.TenantId AND p.StockLocationId=sr.LocationId AND p.SkuId=sr.SkuId
        JOIN dbo.PhysicalStockBalance b ON b.TenantId=p.TenantId AND b.StockLocationId=p.StockLocationId AND b.SkuId=p.SkuId
        WHERE w.Kind='WAREHOUSE' AND w.IsActive=1 AND k.IsActive=1 AND p.OnHandBaseQuantity=b.OnHandBaseQuantity
            AND CONVERT(varbinary(48),k.BaseUom)=CONVERT(varbinary(48),sr.BaseUom)
        """;
}

// Stock readiness is separate from commercial approval and sale admission.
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

public sealed record App03PromoteSalesStock(Guid CommandId, Guid ReadinessId, Guid WarehouseId, Guid SkuId,
    string? WarehouseVersion, string? ExpectedQuantity, string? ExpectedValue, bool Confirmed) : IC1Command;

public sealed record App03SalesReadinessItem(Guid ReadinessId, Guid WarehouseId, string WarehouseCode,
    Guid SkuId, string SkuCode, string SkuName, string BaseUom,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Step,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Quantity,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Value,
    int ReceiptLines, string Status, IReadOnlyList<string> Reasons, string WarehouseVersion, Guid? TransitionId);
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
        public string WarehouseVersion { get; set; } = "";
        public Guid? TransitionId { get; set; }
        public bool PromotedPairValid { get; set; }

        public App03SalesReadinessItem ToView()
        {
            var reasons = App03SalesReadinessRules.Reasons(new(ReceivePairValid, ProvenanceValid,
                IsolatedPair, ReceiptLines, Quantity, Value, ReceiptQuantity, ReceiptValue, LotQuantity,
                ExpiredLots, ProfileMatches, LedgerMatches));
            if (TransitionId.HasValue)
                reasons = PromotedPairValid ? [] : ["PROMOTED_PAIR_INVALID"];
            return new(ReadinessId, WarehouseId, WarehouseCode, SkuId, SkuCode, SkuName, BaseUom,
                Step, Quantity, Value, ReceiptLines, reasons.Length != 0 ? "BLOCKED" :
                    TransitionId.HasValue ? "A_STOCK_READY" : "PRECHECK_PASSED", reasons, WarehouseVersion, TransitionId);
        }
    }

    public Task<App03SalesReadinessCatalog> SalesReadinessCatalog(ClaimsPrincipal user, CancellationToken ct) =>
        InReceiptSession(user, async s =>
        {
            // Same guarded read transaction and current role as the receipt catalog.
            var date = await s.Db.QuerySingleAsync<DateTime>(s.Sql($"SELECT {App03FieldB.BusinessDate}", null));
            var at = await s.Db.QuerySingleAsync<DateTime>(s.Sql($"SELECT {App02c6Clock.SqlUtcNow}", null));
            var rows = await ReadSalesReadiness(s, date, null);
            return new App03SalesReadinessCatalog(date, at, rows.Select(row => row.ToView()).ToArray());
        }, ct);

    private Task<IEnumerable<SalesReadinessRow>> ReadSalesReadiness(Session s, DateTime date, Guid? id) =>
        s.Db.QueryAsync<SalesReadinessRow>(s.Sql($"""
                SELECT r.Id AS ReadinessId, r.LocationId AS WarehouseId, w.Code AS WarehouseCode,
                    r.SkuId, k.Code AS SkuCode, k.Name AS SkuName, r.BaseUom, r.BaseStep AS Step,
                    r.WarehouseVersion, transition.Id AS TransitionId,
                    CONVERT(bit,CASE WHEN promoted.WarehouseId IS NOT NULL AND EXISTS (
                        SELECT 1 FROM dbo.C1Command c WHERE c.TenantId=transition.TenantId AND c.ActorId=transition.ActorId
                            AND c.CommandId=transition.CommandId AND c.Kind='GR_A_STOCK_READY' AND c.Code='APPLIED'
                            AND c.HttpStatus=200 AND c.ResultId=transition.Id
                    ) THEN 1 ELSE 0 END) AS PromotedPairValid,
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
                LEFT JOIN dbo.App03SalesStockReady transition ON transition.TenantId=r.TenantId AND transition.ReadinessId=r.Id
                LEFT JOIN dbo.PhysicalStockBalance bal ON bal.TenantId=r.TenantId
                    AND bal.StockLocationId=r.LocationId AND bal.SkuId=r.SkuId
                LEFT JOIN ({ReceiptPairsSql}) eligible ON eligible.WarehouseId=r.LocationId
                    AND eligible.SkuId=r.SkuId AND eligible.ReceiveOnly=1
                LEFT JOIN ({ReceiptPairsSql}) promoted ON promoted.WarehouseId=r.LocationId
                    AND promoted.SkuId=r.SkuId AND promoted.ReceiveOnly=0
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
                WHERE r.TenantId=@Tenant AND (@Id IS NULL OR r.Id=@Id) ORDER BY w.Code,k.Code,r.Id
                """, new { s.Tenant, BusinessDate = date, Id = id }));

    public Task<C1Outcome> PromoteSalesStock(ClaimsPrincipal user, App03PromoteSalesStock input, CancellationToken ct)
    {
        if (!connections.UsesApp03BusinessDay) throw new UnauthorizedAccessException("APP-03 business day required.");
        return Run(user, input, "GR_A_STOCK_READY", async s =>
        {
            if (!input.Confirmed || input.ReadinessId == Guid.Empty || input.WarehouseId == Guid.Empty ||
                input.SkuId == Guid.Empty || input.WarehouseVersion is null ||
                !C1Validation.RowVersion().IsMatch(input.WarehouseVersion) ||
                !TryReceiptDecimal(input.ExpectedQuantity, 3, ReceiptMaxQuantity, out var quantity) ||
                input.ExpectedValue is null || !System.Text.RegularExpressions.Regex.IsMatch(input.ExpectedValue, @"\A[0-9]{1,15}(\.[0-9]{1,4})?\z") ||
                !decimal.TryParse(input.ExpectedValue, System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out var value) || value <= 0 || value > ReceiptMaxValue)
                return Reject(400, "SALES_READY_FIELDS_INVALID");

            await App02a3Sql.Lock(s.Db, s.Tx, "APP03:GR:WRITE:" + s.Tenant, s.Ct);
            await App01a2CommandService.LockStockAllocation(s.Db, s.Tx, s.Tenant, input.WarehouseId, input.SkuId, s.Ct);
            await App02a3Sql.Lock(s.Db, s.Tx, $"DEVF03:RESERVE:{input.SkuId:N}:{input.WarehouseId:N}", s.Ct);
            var date = await s.Db.QuerySingleAsync<DateTime>(s.Sql($"SELECT {App03FieldB.BusinessDate}", null));
            var row = (await ReadSalesReadiness(s, date, input.ReadinessId)).SingleOrDefault();
            if (row is null || row.WarehouseId != input.WarehouseId || row.SkuId != input.SkuId)
                return Reject(404, "SALES_READY_NOT_FOUND");
            if (row.TransitionId.HasValue) return Reject(409, "SALES_READY_ALREADY_APPLIED");
            if (!string.Equals(row.WarehouseVersion, input.WarehouseVersion, StringComparison.OrdinalIgnoreCase) ||
                row.Quantity != quantity || row.Value != value)
                return Reject(409, "SALES_READY_STALE");
            if (row.ToView().Status != "PRECHECK_PASSED") return Reject(409, "SALES_READY_BLOCKED");

            Guid id = Guid.NewGuid();
            return Applied(id, async () =>
            {
                var args = new { s.Tenant, s.Actor, input.CommandId, Id = id, row.ReadinessId,
                    Location = row.WarehouseId, Sku = row.SkuId, row.BaseUom, row.Step, row.WarehouseVersion,
                    Quantity = quantity, Value = value, Date = date };
                await s.Db.ExecuteAsync(s.Sql($"""
                    INSERT dbo.App03SalesStockReady(TenantId,Id,ReadinessId,LocationId,SkuId,ActorId,CommandId,
                        WarehouseVersion,BaseUom,BaseStep,Quantity,CostAmount,BusinessDate,PreparedAtUtc)
                    VALUES(@Tenant,@Id,@ReadinessId,@Location,@Sku,@Actor,@CommandId,@WarehouseVersion,@BaseUom,@Step,
                        @Quantity,@Value,@Date,{App02c6Clock.SqlUtcNow});
                    INSERT dbo.F03Unit(TenantId,SkuId,UomCode,Factor,Step) VALUES(@Tenant,@Sku,@BaseUom,1,@Step);
                    INSERT dbo.StockPool(TenantId,StockLocationId,SkuId,OnHandBaseQuantity,AllocatedBaseQuantity)
                        VALUES(@Tenant,@Location,@Sku,@Quantity,0);
                    UPDATE dbo.Sku SET IsActive=1 WHERE TenantId=@Tenant AND Id=@Sku AND IsActive=0;
                    IF @@ROWCOUNT<>1 THROW 51295, 'Sales readiness SKU changed.', 1;
                    UPDATE dbo.StockLocation SET IsActive=1 WHERE TenantId=@Tenant AND Id=@Location AND Kind='WAREHOUSE'
                        AND IsActive=0 AND CONVERT(varchar(16),CONVERT(binary(8),RowVersion),2)=@WarehouseVersion;
                    IF @@ROWCOUNT<>1 THROW 51295, 'Sales readiness warehouse changed.', 1;
                    """, args));
            });
        }, ct, role: "warehouse");
    }
}
