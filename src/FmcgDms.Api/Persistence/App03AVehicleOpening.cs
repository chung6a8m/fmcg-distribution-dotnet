using System.Security.Claims;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

public sealed record C3OpenAVehicleInput(Guid CommandId, Guid TripId, Guid RightId, bool Confirmed);

public sealed partial class App01a2CommandService
{
    // No amount is accepted from a client. This explicit preparation opens only
    // an as-yet unopened destination for a committed A reservation or an
    // eligible pending HELD successor of a promoted SKU. It is not Load,
    // materialization, a lot opening, an allocation, a posting or a reset.
    public Task<BusinessCommandOutcome> OpenAVehicleC3(ClaimsPrincipal principal,
        C3OpenAVehicleInput input, CancellationToken ct)
    {
        if (!connections.UsesApp03BusinessDay)
            throw new UnauthorizedAccessException("APP-03 vehicle preparation is disabled.");
        return ExecuteAsync(principal, C2Key(principal, input.CommandId), "C3_OPEN_A_VEHICLE",
            [("Trip", input.TripId.ToString("N")), ("Right", input.RightId.ToString("N")),
             ("Confirmed", input.Confirmed ? "true" : "false")],
            async (db, tx, tenant, _, command, token) =>
            {
                if (!input.Confirmed || input.RightId == Guid.Empty)
                    return BusinessCommandOutcome.Rejected("A_VEHICLE_CONFIRMATION_REQUIRED");
                var trip = await FindTrip(db, tx, tenant, input.TripId, token);
                if (!IsPreparedTrip(trip) || await HasLegacyManifest(db, tx, tenant, input.TripId, token)
                    || trip!.BusinessDate.Date != await db.ExecuteScalarAsync<DateTime>(
                        Sql($"SELECT {App03FieldB.BusinessDate}", null, tx, token)))
                    return BusinessCommandOutcome.Rejected("TRIP_NOT_PREPARED");
                bool successor = connections.UsesApp05Successor;
                // Use the same fulfillment lock order and candidate predicates as
                // Load. A pending candidate is only a view: materialization remains
                // exclusively in ApplyPartialLoad after all its validations.
                if (successor)
                    await LockC3Fulfillment(db, tx, tenant, input.TripId, [input.RightId], token);
                var right = (await EligibleC3Rights(db, tx, tenant, [input.TripId], [input.RightId],
                    token, successor)).SingleOrDefault();
                if (right is null && successor)
                    right = (await PendingHeldExecution(db, tx, tenant, input.TripId,
                        [input.RightId], token)).SingleOrDefault()?.ToView();
                if (right is null || right.WarehouseHeld <= 0)
                    return BusinessCommandOutcome.Rejected("C3_RESERVATION_NOT_ELIGIBLE");
                Guid vehicle = trip.VehicleLocationId!.Value;
                if (!await CanOpenAVehicle(db, tx, tenant, input.TripId, vehicle, right, successor, token))
                    return BusinessCommandOutcome.Rejected("A_VEHICLE_OPENING_NOT_ELIGIBLE");
                // ExecuteAsync holds the same receipt/load tenant gate and trip
                // authority before checking the command. Serializable protects
                // the absent opening key. The immutable snapshot binds the
                // exact durable BusinessCommand row, not a synthetic lot/source.
                await db.ExecuteAsync(Sql($"""
                    INSERT dbo.PhysicalStockOpening(TenantId,StockLocationId,SkuId,SnapshotCode,
                        BaseQuantity,CostAmount,CapturedAtUtc)
                    VALUES(@Tenant,@Vehicle,@Sku,@Snapshot,0,0,{App02c6Clock.SqlUtcNow});
                    INSERT dbo.PhysicalStockBalance(TenantId,StockLocationId,SkuId,
                        OnHandBaseQuantity,OnHandCostAmount)
                    VALUES(@Tenant,@Vehicle,@Sku,0,0);
                    """, new { Tenant = tenant, Vehicle = vehicle, Sku = right.SkuId,
                        Snapshot = "APP03-A-VEHICLE-" + command.ToString("N") }, tx, token));
                return new BusinessCommandOutcome("APPLIED", "A_VEHICLE_OPENED", null, false, null);
            }, ct, "warehouse", input.TripId);
    }

    private static async Task<bool> CanOpenAVehicle(SqlConnection db, SqlTransaction tx, string tenant,
        Guid trip, Guid vehicle, C3RightView right, bool successor, CancellationToken ct)
    {
        if (successor && !await B01BWarehouseCompatible(db, tx, tenant, trip, right.WarehouseId, ct, requireD3: false))
            return false;
        return await db.ExecuteScalarAsync<bool>(Sql($"""
            SELECT CONVERT(bit,CASE WHEN EXISTS (
                SELECT 1 FROM ({App03SalesReadinessSql.CommittedStockPairs}) ready
                WHERE ready.TenantId=@Tenant AND ready.LocationId=@Warehouse AND ready.SkuId=@Sku
            ) AND NOT EXISTS (
                SELECT 1 FROM dbo.PhysicalStockOpening WHERE TenantId=@Tenant
                    AND StockLocationId=@Vehicle AND SkuId=@Sku
            ) AND NOT EXISTS (
                SELECT 1 FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant
                    AND StockLocationId=@Vehicle AND SkuId=@Sku
            ) AND NOT EXISTS (
                SELECT 1 FROM dbo.StockPool WHERE TenantId=@Tenant
                    AND StockLocationId=@Vehicle AND SkuId=@Sku
            ) AND NOT EXISTS (
                SELECT 1 FROM dbo.F03LotOpening o JOIN dbo.F03Lot l
                    ON l.TenantId=o.TenantId AND l.Id=o.LotId
                WHERE o.TenantId=@Tenant AND o.LocationId=@Vehicle AND l.SkuId=@Sku
            ) THEN 1 ELSE 0 END)
            """, new { Tenant = tenant, Vehicle = vehicle, Warehouse = right.WarehouseId, Sku = right.SkuId }, tx, ct));
    }

    private static async Task<C3RightView[]> WithAOpeningAvailability(SqlConnection db, SqlTransaction tx,
        string tenant, Guid trip, Guid vehicle, C3RightView[] rights, bool successor, CancellationToken ct)
    {
        // One check per distinct warehouse/SKU, not per order line.
        var eligible = new Dictionary<(Guid Warehouse, Guid Sku), bool>();
        var result = new C3RightView[rights.Length];
        for (int i = 0; i < rights.Length; i++)
        {
            var right = rights[i];
            var key = (right.WarehouseId, right.SkuId);
            if (right.WarehouseHeld <= 0)
            {
                result[i] = right;
                continue;
            }
            if (!eligible.TryGetValue(key, out bool canOpen))
            {
                canOpen = await CanOpenAVehicle(db, tx, tenant, trip, vehicle, right, successor, ct);
                eligible.Add(key, canOpen);
            }
            result[i] = canOpen ? right with { VehicleOpeningRequired = true } : right;
        }
        return result;
    }
}
