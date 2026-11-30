using System.Security.Claims;
using Dapper;

namespace FmcgDms.Api.Persistence;

public sealed record App03ReadySku(Guid Id, string Code, string Name, string BaseUom);
public sealed record App03ReadyWarehouse(Guid Id, string Code, string Version);
public sealed record App03ReadinessCatalog(IReadOnlyList<App03ReadySku> Skus, IReadOnlyList<App03ReadyWarehouse> Warehouses);
public sealed record App03PrepareReceipt(Guid CommandId, Guid WarehouseId, string? WarehouseVersion, Guid SkuId,
    string? BaseUom, string? Step, bool ConfirmedEmpty) : IC1Command;

internal sealed partial class App02c1Service
{
    private const string PrepareReceiptKind = "GR_RECEIVE_READY";
    private const string ReadinessSkus = """
        SELECT k.Id,k.Code,k.Name,k.BaseUom FROM dbo.Sku k
        WHERE k.TenantId=@Tenant AND k.IsActive=0
            AND EXISTS (SELECT 1 FROM dbo.C1Command c WHERE c.TenantId=k.TenantId
                AND c.Kind='SKU_CREATE' AND c.Code='APPLIED' AND c.HttpStatus=200 AND c.ResultId=k.Id)
        """;
    private const string ReadinessWarehouses = """
        SELECT w.Id,w.Code,CONVERT(varchar(16),CONVERT(binary(8),w.RowVersion),2) AS Version
        FROM dbo.StockLocation w WHERE w.TenantId=@Tenant AND w.IsActive=0 AND w.Kind='WAREHOUSE'
            AND EXISTS (SELECT 1 FROM dbo.C1Command c WHERE c.TenantId=w.TenantId
                AND c.Kind='WAREHOUSE_SAVE' AND c.Code='APPLIED' AND c.HttpStatus=200 AND c.ResultId=w.Id)
        """;

    public Task<App03ReadinessCatalog> ReceiptReadinessCatalog(ClaimsPrincipal user, CancellationToken ct) =>
        InReceiptSession(user, async s => new App03ReadinessCatalog(
            (await s.Db.QueryAsync<App03ReadySku>(s.Sql(ReadinessSkus + " ORDER BY k.Code", new { s.Tenant }))).AsList(),
            (await s.Db.QueryAsync<App03ReadyWarehouse>(s.Sql(ReadinessWarehouses + " ORDER BY w.Code", new { s.Tenant }))).AsList()), ct);

    public Task<C1Outcome> PrepareReceipt(ClaimsPrincipal user, App03PrepareReceipt input, CancellationToken ct)
    {
        if (!connections.UsesApp03BusinessDay) throw new UnauthorizedAccessException("APP-03 business day required.");
        return Run(user, input, PrepareReceiptKind, async s =>
        {
            if (!input.ConfirmedEmpty || input.WarehouseId == Guid.Empty || input.SkuId == Guid.Empty ||
                input.WarehouseVersion is null || !C1Validation.RowVersion().IsMatch(input.WarehouseVersion) ||
                !TryReceiptDecimal(input.Step, 3, ReceiptMaxQuantity, out decimal step))
                return Reject(400, "READINESS_FIELDS_INVALID");

            // All readiness and receipt changes for a tenant share this lock,
            // then the existing allocation and lot locks. C1 serializes master edits.
            await App02a3Sql.Lock(s.Db, s.Tx, "APP03:GR:WRITE:" + s.Tenant, s.Ct);
            await App01a2CommandService.LockStockAllocation(s.Db, s.Tx, s.Tenant, input.WarehouseId, input.SkuId, s.Ct);
            await App02a3Sql.Lock(s.Db, s.Tx, $"DEVF03:RESERVE:{input.SkuId:N}:{input.WarehouseId:N}", s.Ct);
            var args = new { s.Tenant, Location = input.WarehouseId, Sku = input.SkuId };
            var warehouse = await s.Db.QuerySingleOrDefaultAsync<App03ReadyWarehouse>(
                s.Sql(ReadinessWarehouses + " AND w.Id=@Location", args));
            var sku = await s.Db.QuerySingleOrDefaultAsync<App03ReadySku>(
                s.Sql(ReadinessSkus + " AND k.Id=@Sku", args));
            if (warehouse is null || sku is null) return Reject(404, "READINESS_MASTER_NOT_FOUND");
            if (!string.Equals(warehouse.Version, input.WarehouseVersion, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(sku.BaseUom, input.BaseUom, StringComparison.Ordinal))
                return Reject(409, "STALE_VERSION");
            if (await s.Db.ExecuteScalarAsync<int>(s.Sql("""
                SELECT COUNT(*) FROM dbo.App03ReceiptReadiness
                WHERE TenantId=@Tenant AND LocationId=@Location AND SkuId=@Sku
                """, args)) != 0)
                return Reject(409, "RECEIPT_PAIR_ALREADY_READY");

            // A receive-only SKU has one explicitly chosen base-step profile,
            // but never installs a sale unit conversion or opens an allocation pool.
            if (await s.Db.ExecuteScalarAsync<int>(s.Sql("""
                SELECT COUNT(*) FROM dbo.App03ReceiptReadiness
                WHERE TenantId=@Tenant AND SkuId=@Sku AND BaseStep<>@Step
                """, new { s.Tenant, Sku = input.SkuId, Step = step })) != 0)
                return Reject(409, "READINESS_STEP_CONFLICT");

            bool empty = await s.Db.ExecuteScalarAsync<bool>(s.Sql("""
                SELECT CONVERT(bit,CASE WHEN
                    NOT EXISTS(SELECT 1 FROM dbo.PhysicalStockOpening WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku)
                    AND NOT EXISTS(SELECT 1 FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku)
                    AND NOT EXISTS(SELECT 1 FROM dbo.StockPool WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku)
                    AND NOT EXISTS(SELECT 1 FROM dbo.StockRight WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku)
                    AND NOT EXISTS(SELECT 1 FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku)
                    AND NOT EXISTS(SELECT 1 FROM dbo.F03LotOpening o JOIN dbo.F03Lot l ON l.TenantId=o.TenantId AND l.Id=o.LotId
                        WHERE o.TenantId=@Tenant AND o.LocationId=@Location AND l.SkuId=@Sku)
                    AND NOT EXISTS(SELECT 1 FROM dbo.App03GoodsReceiptLine WHERE TenantId=@Tenant AND LocationId=@Location AND SkuId=@Sku)
                    AND NOT EXISTS(SELECT 1 FROM dbo.F03Unit WHERE TenantId=@Tenant AND SkuId=@Sku)
                    THEN 1 ELSE 0 END);
                """, args));
            if (!empty) return Reject(409, "READINESS_NOT_EMPTY");

            Guid id = Guid.NewGuid();
            return Applied(id, () => s.Db.ExecuteAsync(s.Sql($"""
                DECLARE @At datetime2(7)={App02c6Clock.SqlUtcNow};
                INSERT dbo.PhysicalStockOpening(TenantId,StockLocationId,SkuId,SnapshotCode,BaseQuantity,CostAmount,CapturedAtUtc)
                    VALUES(@Tenant,@Location,@Sku,@Snapshot,0,0,@At);
                INSERT dbo.PhysicalStockBalance(TenantId,StockLocationId,SkuId,OnHandBaseQuantity,OnHandCostAmount)
                    VALUES(@Tenant,@Location,@Sku,0,0);
                INSERT dbo.App03ReceiptReadiness(TenantId,LocationId,SkuId,Id,ActorId,CommandId,WarehouseVersion,BaseUom,BaseStep,PreparedAtUtc)
                    VALUES(@Tenant,@Location,@Sku,@Id,@Actor,@CommandId,@Version,@BaseUom,@Step,@At);
                """, new { s.Tenant, Location = input.WarehouseId, Sku = input.SkuId, Id = id, s.Actor,
                    input.CommandId, warehouse.Version, sku.BaseUom, Step = step, Snapshot = "GR-READY:" + id.ToString("N") })));
        }, ct, role: "warehouse");
    }
}
