using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

// Shared vehicle opening proof. B binds the immutable opening to the actual
// D1 command row and quota right; A retains its existing opening contract.
// Opening is only a physical snapshot, not a lot, right, ledger or posting.
internal static class B01BVehicleOpening
{
    internal static Task<string> State(SqlConnection db, SqlTransaction tx, string tenant,
        Guid vehicle, Guid sku, CancellationToken ct) => db.ExecuteScalarAsync<string>(new CommandDefinition("""
        SELECT CASE WHEN EXISTS(
            SELECT 1 FROM dbo.StockPool WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku
        ) OR EXISTS(
            SELECT 1 FROM dbo.F03LotOpening o JOIN dbo.F03Lot l ON l.TenantId=o.TenantId AND l.Id=o.LotId
            WHERE o.TenantId=@Tenant AND o.LocationId=@Vehicle AND l.SkuId=@Sku
        ) THEN 'INCONSISTENT'
        WHEN NOT EXISTS(SELECT 1 FROM dbo.PhysicalStockOpening WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku)
            AND NOT EXISTS(SELECT 1 FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku)
            AND NOT EXISTS(SELECT 1 FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND StockLocationId=@Vehicle
                AND SkuId=@Sku AND LedgerKind='PHYSICAL_STOCK')
            THEN 'MISSING'
        WHEN EXISTS(
            SELECT 1 FROM dbo.PhysicalStockOpening o
            JOIN dbo.PhysicalStockBalance b ON b.TenantId=o.TenantId AND b.StockLocationId=o.StockLocationId AND b.SkuId=o.SkuId
            OUTER APPLY (SELECT COALESCE(SUM(e.QuantityDelta),0) AS Q,COALESCE(SUM(e.AmountDelta),0) AS V
                FROM dbo.LedgerEffect e WHERE e.TenantId=o.TenantId AND e.StockLocationId=o.StockLocationId
                    AND e.SkuId=o.SkuId AND e.LedgerKind='PHYSICAL_STOCK') effects
            WHERE o.TenantId=@Tenant AND o.StockLocationId=@Vehicle AND o.SkuId=@Sku
                AND o.BaseQuantity=0 AND o.CostAmount=0 AND b.OnHandBaseQuantity=effects.Q AND b.OnHandCostAmount=effects.V
                AND EXISTS(
                    SELECT 1 FROM dbo.BusinessCommand c
                    JOIN dbo.C2CommandScope cs ON cs.TenantId=c.TenantId AND cs.CommandRowId=c.Id
                    JOIN dbo.Trip t ON t.TenantId=cs.TenantId AND t.Id=cs.LoadTripId
                    WHERE c.TenantId=o.TenantId AND c.Status='APPLIED' AND cs.RoleCode='warehouse'
                        AND t.VehicleLocationId=o.StockLocationId
                        AND ((c.OutcomeCode='A_VEHICLE_OPENED' AND cs.IsD1Load=0
                            AND o.SnapshotCode='APP03-A-VEHICLE-'+REPLACE(CONVERT(varchar(36),c.Id),'-',''))
                        OR (c.OutcomeCode='B_VEHICLE_OPENED' AND cs.IsD1Load=1 AND EXISTS(
                            SELECT 1 FROM dbo.StockRight r JOIN dbo.BQuota q
                                ON q.TenantId=r.TenantId AND q.StockRightId=r.Id
                            WHERE r.TenantId=o.TenantId AND r.TripId=t.Id AND r.SkuId=o.SkuId AND r.RightKind='B'
                                AND o.SnapshotCode='APP03-B-OPEN-'+REPLACE(CONVERT(varchar(36),c.Id),'-','')
                                    +'-'+REPLACE(CONVERT(varchar(36),r.Id),'-',''))))
                )
        ) THEN 'PRESENT' ELSE 'INCONSISTENT' END;
        """, new { Tenant = tenant, Vehicle = vehicle, Sku = sku }, tx, cancellationToken: ct))!;
}
