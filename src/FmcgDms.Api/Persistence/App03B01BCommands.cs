using System.Security.Claims;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

internal sealed record B01BOpenVehicleInput(Guid CommandId, Guid TripId, Guid RightId, bool Confirmed);

// Shared transaction owners; verifier and ordinary warehouse qualification
// have separate profile checks. Neither enables ordinary B sale.
public sealed partial class App01a2CommandService
{
    private void RequireB01BWarehouseProfile(bool owner = false)
    {
        RequireD1Mode();
        if (!(owner ? connections.UsesOwnerB01Warehouse : connections.UsesB01BVerifier) || !connections.UsesApp03BusinessDay ||
            !connections.UsesApp05Successor || !connections.UsesApp03Settlement ||
            !connections.UsesDevF03 || !connections.UsesApp02d3)
            throw new UnauthorizedAccessException("B01B warehouse profile is disabled.");
    }

    // k = active SKU; r = right (D1 query). Exact committed pair, not a
    // SKU-wide promotion or a legacy non-lot admission.
    private static string B01BCommittedSku => $"""
        k.BaseUom COLLATE Latin1_General_100_BIN2='EA' AND {App03FieldB.NonGiftSku}
        AND EXISTS(SELECT 1 FROM ({App03SalesReadinessSql.CommittedStockPairs}) ready
            WHERE ready.TenantId=r.TenantId AND ready.LocationId=r.StockLocationId AND ready.SkuId=r.SkuId)
        AND EXISTS(SELECT 1 FROM dbo.F03Unit u WHERE u.TenantId=k.TenantId AND u.SkuId=k.Id
            AND u.UomCode='EA' AND u.Factor=1 AND u.Step=1)
        AND (SELECT COUNT(*) FROM dbo.F03Unit u WHERE u.TenantId=k.TenantId AND u.SkuId=k.Id)=1
        """;

    // D3 has a single warehouse anchor for the entire trip. Do not create
    // a right that its no-sale exit cannot release. A/legacy B allocations
    // in verifier mode must respect the same anchor once a B lot is held.
    internal static Task<bool> B01BWarehouseCompatible(SqlConnection db, SqlTransaction tx,
        string tenant, Guid trip, Guid warehouse, CancellationToken ct, bool requireD3) =>
        db.ExecuteScalarAsync<bool>(Sql("""
            SELECT CONVERT(bit,CASE WHEN (@RequireD3=0 OR EXISTS(
                SELECT 1 FROM dbo.D3CashierTrip WHERE TenantId=@Tenant AND TripId=@Trip
            )) AND ((@RequireD3=0 AND NOT EXISTS(
                SELECT 1 FROM dbo.StockRight r
                JOIN dbo.F03LotHold h ON h.TenantId=r.TenantId AND h.StockRightId=r.Id
                WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.RightKind='B'
            )) OR (
                NOT EXISTS(SELECT 1 FROM dbo.StockRight WHERE TenantId=@Tenant AND TripId=@Trip
                    AND StockLocationId<>@Warehouse)
                AND NOT EXISTS(SELECT 1 FROM dbo.TripManifest WHERE TenantId=@Tenant AND TripId=@Trip
                    AND (WarehouseLocationId<>@Warehouse OR IsC3=0))
                AND NOT EXISTS(SELECT 1 FROM dbo.App05AHeldTransfer h
                    JOIN dbo.App05ASuccessor a ON a.TenantId=h.TenantId AND a.BindingId=h.BindingId
                    WHERE a.TenantId=@Tenant AND a.DestinationTripId=@Trip AND h.WarehouseId<>@Warehouse
                        AND NOT EXISTS(SELECT 1 FROM dbo.App05AHeldExecution e
                            WHERE e.TenantId=h.TenantId AND e.RightId=h.SuccessorRightId))
            )) THEN 1 ELSE 0 END);
            """, new { Tenant = tenant, Trip = trip, Warehouse = warehouse, RequireD3 = requireD3 }, tx, ct));

    internal Task<BusinessCommandOutcome> GrantB01BQuota(ClaimsPrincipal principal, GrantBQuotaCommand input,
        CancellationToken ct)
    {
        RequireB01BWarehouseProfile();
        if (input.TripId == Guid.Empty)
            return Task.FromResult(BusinessCommandOutcome.Rejected("INVALID_REFERENCE"));
        return GrantQuota(principal, input with { ProducerId = D1Producer(principal) }, d1: true, ct, b01b: true);
    }

    private static async Task<IReadOnlyList<F03Pick>> PlanB01BQuota(SqlConnection db, SqlTransaction tx,
        string tenant, Guid warehouse, Guid sku, Guid vehicle, decimal quantity, CancellationToken ct)
    {
        if (quantity <= 0 || quantity % 1 != 0) return [];
        await App02a3Sql.Lock(db, tx, $"DEVF03:RESERVE:{sku:N}:{warehouse:N}", ct);
        bool eligible = await db.ExecuteScalarAsync<bool>(Sql($"""
            SELECT CONVERT(bit,CASE WHEN EXISTS(
                SELECT 1 FROM ({App03SalesReadinessSql.CommittedStockPairs}) ready
                JOIN dbo.Sku k ON k.TenantId=ready.TenantId AND k.Id=ready.SkuId
                WHERE ready.TenantId=@Tenant AND ready.LocationId=@Warehouse AND ready.SkuId=@Sku
                    AND k.BaseUom COLLATE Latin1_General_100_BIN2='EA' AND {App03FieldB.NonGiftSku}
                    AND EXISTS(SELECT 1 FROM dbo.F03Unit u WHERE u.TenantId=k.TenantId AND u.SkuId=k.Id
                        AND u.UomCode='EA' AND u.Factor=1 AND u.Step=1)
                    AND (SELECT COUNT(*) FROM dbo.F03Unit u WHERE u.TenantId=k.TenantId AND u.SkuId=k.Id)=1
            ) THEN 1 ELSE 0 END);
            """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku }, tx, ct));
        if (!eligible || await B01BVehicleOpening.State(db, tx, tenant, vehicle, sku, ct) == "INCONSISTENT"
            || !await F03LotLineage.ValidWarehousePair(db, tx, tenant, warehouse, sku, true, ct)
            || !await App01dCashierUnloadService.VerifyMainHeldPool(db, tx, tenant, new(warehouse, sku), ct, true))
            return [];
        var pool = await db.QuerySingleOrDefaultAsync<StockBalance>(Sql("""
            SELECT OnHandBaseQuantity,AllocatedBaseQuantity FROM dbo.StockPool WITH (UPDLOCK,HOLDLOCK)
            WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku;
            """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku }, tx, ct));
        if (pool is null || pool.OnHandBaseQuantity % 1 != 0 || pool.AllocatedBaseQuantity % 1 != 0)
            return [];
        var raw = (await ReadWarehouseLotAvailability(db, tx, tenant, sku, warehouse,
            returns: true, successor: true, inbound: true, eligibleOnly: false, ct, bRelease: true)).ToArray();
        if (raw.Length == 0 || raw.Any(l => l.Quantity < 0 || l.Quantity % 1 != 0)
            || raw.Sum(l => l.Quantity) != pool.OnHandBaseQuantity - pool.AllocatedBaseQuantity)
            return [];
        var date = await db.ExecuteScalarAsync<DateTime>(Sql($"SELECT {LotBusinessDate}", null, tx, ct));
        return PickLots(raw.Where(l => l.Quantity > 0 && l.ExpiresOn.Date >= date.Date)
            .Select(l => l.ToPick()), quantity);
    }

    internal Task<BusinessCommandOutcome> OpenB01BVehicle(ClaimsPrincipal principal,
        B01BOpenVehicleInput input, CancellationToken ct, bool owner = false)
    {
        RequireB01BWarehouseProfile(owner);
        return ExecuteAsync(principal, C2Key(principal, input.CommandId), "D1_OPEN_B_VEHICLE",
            [("Trip", input.TripId.ToString("N")), ("Right", input.RightId.ToString("N")),
                ("Confirmed", input.Confirmed ? "true" : "false")],
            async (db, tx, tenant, _, command, token) =>
            {
                if (!input.Confirmed || input.RightId == Guid.Empty)
                    return BusinessCommandOutcome.Rejected("B01B_VEHICLE_CONFIRMATION_REQUIRED");
                var trip = await FindTrip(db, tx, tenant, input.TripId, token);
                if (!IsPreparedTrip(trip) || await HasLegacyManifest(db, tx, tenant, input.TripId, token))
                    return BusinessCommandOutcome.Rejected("TRIP_NOT_PREPARED");
                var right = (await EligibleD1Rights(db, tx, tenant, input.TripId, [input.RightId],
                    true, true, token, b01b: true)).SingleOrDefault();
                if (right is null || right.WarehouseHeld <= 0 || right.Loaded != 0 ||
                    await B01BLotExit.ReadPlan(db, tx, tenant, right.WarehouseId, right.SkuId,
                        right.Id, right.Granted, right.Loaded, true, token) is null)
                    return BusinessCommandOutcome.Rejected("D1_QUOTA_NOT_ELIGIBLE");
                if (owner && !await B01BWarehouseCompatible(db, tx, tenant, input.TripId, right.WarehouseId, token, requireD3: true))
                    return BusinessCommandOutcome.Rejected("B01B_TRIP_WAREHOUSE_OR_EXIT_SCOPE_INVALID");
                Guid vehicle = trip!.VehicleLocationId!.Value;
                if (await B01BVehicleOpening.State(db, tx, tenant, vehicle, right.SkuId, token) != "MISSING")
                    return BusinessCommandOutcome.Rejected("B01B_VEHICLE_OPENING_NOT_ELIGIBLE");
                await db.ExecuteAsync(Sql($"""
                    INSERT dbo.PhysicalStockOpening(TenantId,StockLocationId,SkuId,SnapshotCode,
                        BaseQuantity,CostAmount,CapturedAtUtc)
                    VALUES(@Tenant,@Vehicle,@Sku,@Snapshot,0,0,{App02c6Clock.SqlUtcNow});
                    INSERT dbo.PhysicalStockBalance(TenantId,StockLocationId,SkuId,OnHandBaseQuantity,OnHandCostAmount)
                    VALUES(@Tenant,@Vehicle,@Sku,0,0);
                    """, new { Tenant = tenant, Vehicle = vehicle, Sku = right.SkuId,
                        Snapshot = "APP03-B-OPEN-" + command.ToString("N") + "-" + right.Id.ToString("N") }, tx, token));
                return new BusinessCommandOutcome("APPLIED", "B_VEHICLE_OPENED", null, false, null);
            }, ct, "warehouse", input.TripId, d1Load: true);
    }

    internal Task<BusinessCommandOutcome> LoadB01B(ClaimsPrincipal principal, C3LoadInput input, CancellationToken ct, bool owner = false)
    {
        RequireB01BWarehouseProfile(owner);
        return LoadManifest(principal, input, ct, d1Load: true, b01b: true);
    }
}
