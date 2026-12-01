using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

// Read-only, integrated APP-03 lineage foundation. A/B are discriminated by
// their durable right, subtype, allocation source, command scope and ledger.
// Never construct an AReservation for B. This helper does not grant or post.
internal static class F03LotLineage
{
    internal static Task<bool> ValidWarehousePair(SqlConnection db, SqlTransaction tx,
        string tenant, Guid warehouse, Guid sku, bool successor, CancellationToken ct)
    {
        // A rights remain bound to the order's origin trip. Only the existing
        // APP-05 successor reserve or held-execution chain can authorize another trip.
        // Do not reference successor tables in pre-APP-05 schemas.
        string successorProof = successor ? """
                            OR EXISTS(SELECT 1 FROM dbo.App05ASuccessorReserve sr
                                JOIN dbo.App05ASuccessor b ON b.TenantId=sr.TenantId AND b.BindingId=sr.BindingId
                                WHERE sr.TenantId=r.TenantId AND sr.RightId=r.Id AND sr.OrderLineId=al.Id
                                    AND sr.DestinationTripId=r.TripId AND sr.WarehouseId=r.StockLocationId
                                    AND sr.SkuId=r.SkuId AND b.OriginTripId=ao.TripId
                                    AND b.DestinationTripId=r.TripId AND b.OrderLineId=al.Id AND b.SkuId=r.SkuId)
                            OR EXISTS(SELECT 1 FROM dbo.App05AHeldExecution e
                                WHERE e.TenantId=r.TenantId AND e.RightId=r.Id AND e.OrderLineId=al.Id
                                    AND e.OriginTripId=ao.TripId AND e.DestinationTripId=r.TripId
                                    AND e.WarehouseId=r.StockLocationId AND e.SkuId=r.SkuId)
            """ : "";
        return db.ExecuteScalarAsync<bool>(new CommandDefinition($"""
            WITH Rights AS (
                SELECT r.* FROM dbo.StockRight r
                WHERE r.TenantId=@Tenant AND r.StockLocationId=@Warehouse AND r.SkuId=@Sku
            ), ValidRights AS (
                SELECT r.Id,r.TenantId,r.RightKind,r.TripId,r.StockLocationId,r.SkuId,r.GrantedBaseQuantity
                FROM Rights r
                JOIN dbo.BusinessSourceLine sl ON sl.TenantId=r.TenantId AND sl.Id=r.BusinessSourceLineId
                    AND sl.SkuId=r.SkuId AND sl.BaseQuantity=r.GrantedBaseQuantity
                JOIN dbo.BusinessSource src ON src.TenantId=sl.TenantId AND src.Id=sl.BusinessSourceId
                    AND src.SourceKind='STOCK_ALLOC' AND src.TripId=r.TripId
                JOIN dbo.BusinessCommand c ON c.TenantId=src.TenantId AND c.Id=src.BusinessCommandId
                    AND c.Status='APPLIED' AND c.ActorId=src.ActorId
                JOIN dbo.C2CommandScope cs ON cs.TenantId=c.TenantId AND cs.CommandRowId=c.Id
                    AND cs.RoleCode='warehouse' AND cs.LoadTripId IS NULL AND cs.DeliveryTripId IS NULL
                JOIN dbo.LedgerEffect fx ON fx.TenantId=sl.TenantId AND fx.BusinessSourceLineId=sl.Id
                    AND fx.EffectKey='RIGHT-ALLOCATED' AND fx.SkuId=r.SkuId AND fx.StockLocationId=r.StockLocationId
                    AND fx.QuantityDelta=r.GrantedBaseQuantity AND fx.AmountDelta=0
                WHERE (
                    r.RightKind='A' AND cs.D1GrantTripId IS NULL AND fx.LedgerKind='RIGHT_A'
                    AND EXISTS(SELECT 1 FROM dbo.AReservation a
                        JOIN dbo.AOrderLine al ON al.TenantId=a.TenantId AND al.Id=a.AOrderLineId AND al.SkuId=r.SkuId
                        JOIN dbo.AOrder ao ON ao.TenantId=al.TenantId AND ao.Id=al.AOrderId
                        WHERE a.TenantId=r.TenantId AND a.StockRightId=r.Id AND ao.CustomerId=src.CustomerId
                            AND fx.CustomerId=ao.CustomerId
                            AND (ao.TripId=r.TripId {successorProof}))
                    AND NOT EXISTS(SELECT 1 FROM dbo.BQuota q WHERE q.TenantId=r.TenantId AND q.StockRightId=r.Id)
                ) OR (
                    r.RightKind='B' AND cs.D1GrantTripId=r.TripId AND fx.LedgerKind='RIGHT_B'
                    AND src.CustomerId IS NULL AND fx.CustomerId IS NULL
                    AND EXISTS(SELECT 1 FROM dbo.BQuota q WHERE q.TenantId=r.TenantId AND q.StockRightId=r.Id)
                    AND NOT EXISTS(SELECT 1 FROM dbo.AReservation a WHERE a.TenantId=r.TenantId AND a.StockRightId=r.Id)
                )
            ), Manifests AS (
                SELECT m.* FROM dbo.TripManifestLine m
                JOIN Rights r ON r.TenantId=m.TenantId AND r.Id=m.StockRightId
            ), ValidManifests AS (
                SELECT m.Id,m.TenantId,m.StockRightId,m.LoadedBaseQuantity
                FROM Manifests m
                JOIN ValidRights r ON r.TenantId=m.TenantId AND r.Id=m.StockRightId
                    AND r.RightKind=m.RightKind AND r.TripId=m.TripId AND r.SkuId=m.SkuId
                    AND r.StockLocationId=m.WarehouseLocationId
                JOIN dbo.TripManifest h ON h.TenantId=m.TenantId AND h.Id=m.TripManifestId AND h.IsC3=1
                    AND h.TripId=m.TripId AND h.WarehouseLocationId=m.WarehouseLocationId
                    AND h.VehicleLocationId=m.VehicleLocationId
                JOIN dbo.BusinessSourceLine sl ON sl.TenantId=m.TenantId AND sl.Id=m.LoadSourceLineId
                    AND sl.BusinessSourceId=m.LoadBusinessSourceId AND sl.SkuId=m.SkuId
                    AND sl.BaseQuantity=m.LoadedBaseQuantity AND sl.Amount=m.LoadedCostAmount
                JOIN dbo.BusinessSource src ON src.TenantId=sl.TenantId AND src.Id=sl.BusinessSourceId
                    AND src.SourceKind='MANIFEST_LOAD' AND src.TripId=m.TripId
                JOIN dbo.BusinessCommand c ON c.TenantId=src.TenantId AND c.Id=src.BusinessCommandId
                    AND c.Status='APPLIED' AND c.ActorId=src.ActorId
                JOIN dbo.C2CommandScope cs ON cs.TenantId=c.TenantId AND cs.CommandRowId=c.Id
                    AND cs.RoleCode='warehouse' AND cs.LoadTripId=m.TripId
                    AND cs.IsD1Load=CASE WHEN r.RightKind='B' THEN 1 ELSE 0 END
                JOIN dbo.PhysicalStockMovement mv ON mv.TenantId=m.TenantId AND mv.TripManifestLineId=m.Id
                    AND mv.LoadSourceLineId=sl.Id AND mv.BaseQuantity=m.LoadedBaseQuantity AND mv.CostAmount=m.LoadedCostAmount
                JOIN dbo.LedgerEffect fo ON fo.TenantId=sl.TenantId AND fo.BusinessSourceLineId=sl.Id
                    AND fo.EffectKey='PHYSICAL-OUT' AND fo.LedgerKind='PHYSICAL_STOCK' AND fo.SkuId=m.SkuId
                    AND fo.StockLocationId=m.WarehouseLocationId AND fo.QuantityDelta=-m.LoadedBaseQuantity AND fo.AmountDelta=-m.LoadedCostAmount
                JOIN dbo.LedgerEffect fi ON fi.TenantId=sl.TenantId AND fi.BusinessSourceLineId=sl.Id
                    AND fi.EffectKey='PHYSICAL-IN' AND fi.LedgerKind='PHYSICAL_STOCK' AND fi.SkuId=m.SkuId
                    AND fi.StockLocationId=m.VehicleLocationId AND fi.QuantityDelta=m.LoadedBaseQuantity AND fi.AmountDelta=m.LoadedCostAmount
                WHERE m.IsC3=1 AND m.LoadedBaseQuantity>0
            )
            SELECT CONVERT(bit,CASE WHEN
                NOT EXISTS(SELECT 1 FROM Rights r WHERE NOT EXISTS(SELECT 1 FROM ValidRights v WHERE v.Id=r.Id))
                AND NOT EXISTS(SELECT 1 FROM Rights r
                    WHERE r.GrantedBaseQuantity<>(SELECT COALESCE(SUM(h.Quantity),0) FROM dbo.F03LotHold h
                        JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId AND l.SkuId=r.SkuId
                        WHERE h.TenantId=r.TenantId AND h.StockRightId=r.Id))
                AND NOT EXISTS(SELECT 1 FROM dbo.F03LotHold h
                    JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                    JOIN dbo.StockRight r ON r.TenantId=h.TenantId AND r.Id=h.StockRightId
                    WHERE h.TenantId=@Tenant AND r.StockLocationId=@Warehouse
                        AND (l.SkuId=@Sku OR r.SkuId=@Sku) AND l.SkuId<>r.SkuId)
                AND NOT EXISTS(SELECT 1 FROM Manifests m WHERE NOT EXISTS(SELECT 1 FROM ValidManifests v WHERE v.Id=m.Id))
                AND NOT EXISTS(SELECT 1 FROM ValidManifests m
                    WHERE m.LoadedBaseQuantity<>(SELECT COALESCE(SUM(l.Quantity),0) FROM dbo.F03LotLoad l
                        WHERE l.TenantId=m.TenantId AND l.ManifestLineId=m.Id))
                AND NOT EXISTS(SELECT 1 FROM ValidManifests m
                    JOIN dbo.F03LotLoad l ON l.TenantId=m.TenantId AND l.ManifestLineId=m.Id
                    WHERE NOT EXISTS(SELECT 1 FROM dbo.F03LotHold h
                        WHERE h.TenantId=m.TenantId AND h.StockRightId=m.StockRightId AND h.LotId=l.LotId))
                AND NOT EXISTS(SELECT 1 FROM Rights r
                    JOIN dbo.F03LotHold h ON h.TenantId=r.TenantId AND h.StockRightId=r.Id
                    WHERE h.Quantity<(SELECT COALESCE(SUM(l.Quantity),0) FROM dbo.F03LotLoad l
                        JOIN Manifests m ON m.TenantId=l.TenantId AND m.Id=l.ManifestLineId
                        WHERE m.StockRightId=r.Id AND l.LotId=h.LotId))
                THEN 1 ELSE 0 END)
            """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku }, tx, cancellationToken: ct));
    }
}
