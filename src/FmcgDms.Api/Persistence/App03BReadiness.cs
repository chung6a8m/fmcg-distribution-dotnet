using System.Security.Claims;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

public sealed record App03BReadinessLot(Guid LotId, string Code, DateTime ExpiresOn,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal FreeQuantity,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal EligibleQuantity);

public sealed record App03BReadinessItem(Guid ReadinessId, Guid? TransitionId, Guid SkuId,
    string SkuCode, string SkuName, string BaseUom,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Step,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Quantity,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Value,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? PoolQuantity,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? Allocated,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? PoolFree,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal? EligibleFree,
    string VehicleOpening, string Status, IReadOnlyList<string> Reasons, IReadOnlyList<App03BReadinessLot> Lots);

public sealed record App03BReadinessCatalog(DateTime BusinessDate, DateTime AsOf, Guid WarehouseId,
    Guid? TripId, Guid? VehicleId, string TripState, bool BWriteEnabled, IReadOnlyList<App03BReadinessItem> Pairs);

// A precheck is a snapshot, never a grant of stock or authorization to sell.
public sealed record App03BReadinessFacts(bool Committed, string BaseUom, decimal Step, int UnitCount,
    bool NonGift, decimal? Quantity, decimal? Value, decimal? PoolQuantity, decimal? Allocated,
    bool RightSourcesValid, decimal? AllLotFree, decimal? EligibleFree, bool NegativeLot,
    string TripState, string VehicleOpening);

public static class App03BReadinessRules
{
    public static decimal EligibleLotQuantity(decimal free, DateTime expiresOn, DateTime businessDate) =>
        free > 0 && expiresOn.Date >= businessDate.Date ? free : 0;

    public static string[] Reasons(App03BReadinessFacts f)
    {
        List<string> reasons = [];
        if (!f.Committed) reasons.Add("COMMITTED_PAIR_REQUIRED");
        if (!string.Equals(f.BaseUom, "EA", StringComparison.Ordinal) || f.Step != 1 || f.UnitCount != 1)
            reasons.Add("BASE_EA_STEP_ONE_REQUIRED");
        if (!f.NonGift) reasons.Add("GIFT_UNSUPPORTED");
        if (f.Quantity is null || f.Value is null) reasons.Add("PHYSICAL_FACTS_MISSING");
        else if (f.Quantity < 0 || f.Value < 0 || (f.Quantity == 0 && f.Value != 0)
            || (f.Quantity > 0 && f.Value <= 0) || f.Quantity % 1 != 0)
            reasons.Add("PHYSICAL_FACTS_INVALID");
        if (f.PoolQuantity is null || f.Allocated is null) reasons.Add("POOL_FACTS_MISSING");
        else if (f.PoolQuantity != f.Quantity || f.Allocated < 0 || f.Allocated > f.PoolQuantity
            || f.Allocated % 1 != 0)
            reasons.Add("POOL_FACTS_INVALID");
        if (!f.RightSourcesValid) reasons.Add("LOT_RIGHT_SOURCE_INVALID");
        if (f.AllLotFree is null || f.EligibleFree is null) reasons.Add("LOT_FACTS_MISSING");
        else
        {
            if (f.NegativeLot || f.AllLotFree != f.PoolQuantity - f.Allocated
                || f.EligibleFree < 0 || f.EligibleFree > f.AllLotFree)
                reasons.Add("LOT_POOL_MISMATCH");
            if (f.EligibleFree <= 0) reasons.Add("NO_ELIGIBLE_LOT");
        }
        if (f.TripState != "CURRENT_PREPARED") reasons.Add(f.TripState);
        if (f.TripState == "CURRENT_PREPARED" && f.VehicleOpening != "PRESENT")
            reasons.Add(f.VehicleOpening == "MISSING" ? "VEHICLE_OPENING_REQUIRED" : "VEHICLE_OPENING_INCONSISTENT");
        return reasons.ToArray();
    }
}

public sealed partial class App01a2CommandService
{
    private sealed class BReadinessPairRow
    {
        public Guid ReadinessId { get; set; }
        public Guid? TransitionId { get; set; }
        public Guid SkuId { get; set; }
        public string SkuCode { get; set; } = "";
        public string SkuName { get; set; } = "";
        public string BaseUom { get; set; } = "";
        public decimal Step { get; set; }
        public int UnitCount { get; set; }
        public bool Committed { get; set; }
        public bool NonGift { get; set; }
        public decimal? Quantity { get; set; }
        public decimal? Value { get; set; }
        public decimal? PoolQuantity { get; set; }
        public decimal? Allocated { get; set; }
        public string VehicleOpening { get; set; } = "";
    }

    private sealed class BReadinessTripRow
    {
        public string Status { get; set; } = "";
        public DateTime BusinessDate { get; set; }
        public Guid? VehicleId { get; set; }
        public bool VehicleActive { get; set; }
        public bool LegacyManifest { get; set; }
    }

    public Task<App03BReadinessCatalog?> BReadinessC3(ClaimsPrincipal principal, Guid warehouse,
        Guid? trip, CancellationToken ct)
    {
        // All referenced profiles/tables are present only in this guarded integrated lane.
        // Earlier synthetic profiles and actual production are not admitted.
        if (!connections.UsesApp03BusinessDay || !connections.UsesApp03Field
            || !connections.UsesApp03Settlement || !connections.UsesDevF03)
            throw new UnauthorizedAccessException("Integrated APP-03 B precheck is disabled.");
        return ReadC3<App03BReadinessCatalog?>(principal, trip, async (db, tx, tenant, _) =>
        {
            // ReadC3 validates server identity, current warehouse role and optional
            // C3TripWriter assignment in the same Serializable transaction.
            if (warehouse == Guid.Empty || await db.ExecuteScalarAsync<int>(Sql("""
                SELECT COUNT(*) FROM dbo.StockLocation
                WHERE TenantId=@Tenant AND Id=@Warehouse AND Kind='WAREHOUSE'
                """, new { Tenant = tenant, Warehouse = warehouse }, tx, ct)) != 1)
                return null;
            var at = await db.ExecuteScalarAsync<DateTime>(Sql($"SELECT {App02c6Clock.SqlUtcNow}", null, tx, ct));
            var date = await db.ExecuteScalarAsync<DateTime>(Sql("""
                SELECT CAST((@At AT TIME ZONE 'UTC') AT TIME ZONE 'SE Asia Standard Time' AS date)
                """, new { At = at }, tx, ct));
            BReadinessTripRow? assigned = trip.HasValue
                ? await db.QuerySingleOrDefaultAsync<BReadinessTripRow>(Sql("""
                    SELECT t.Status,t.BusinessDate,t.VehicleLocationId AS VehicleId,
                        CONVERT(bit,CASE WHEN v.Kind='VEHICLE' AND v.IsActive=1 THEN 1 ELSE 0 END) AS VehicleActive,
                        CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM dbo.TripManifest m
                            WHERE m.TenantId=t.TenantId AND m.TripId=t.Id AND m.IsC3=0) THEN 1 ELSE 0 END) AS LegacyManifest
                    FROM dbo.Trip t LEFT JOIN dbo.StockLocation v ON v.TenantId=t.TenantId AND v.Id=t.VehicleLocationId
                    WHERE t.TenantId=@Tenant AND t.Id=@Trip
                    """, new { Tenant = tenant, Trip = trip }, tx, ct))
                : null;
            string tripState = trip is null ? "TRIP_NOT_SELECTED"
                : assigned is not { Status: "PREPARED", VehicleActive: true, VehicleId: not null, LegacyManifest: false }
                    ? "TRIP_NOT_PREPARED"
                    : assigned.BusinessDate.Date != date.Date ? "TRIP_DAY_MISMATCH" : "CURRENT_PREPARED";
            Guid? vehicle = assigned?.VehicleId;
            var rows = await db.QueryAsync<BReadinessPairRow>(Sql($"""
                SELECT r.Id AS ReadinessId,sr.Id AS TransitionId,r.SkuId,k.Code AS SkuCode,k.Name AS SkuName,
                    r.BaseUom,r.BaseStep AS Step,
                    (SELECT COUNT(*) FROM dbo.F03Unit u WHERE u.TenantId=r.TenantId AND u.SkuId=r.SkuId) AS UnitCount,
                    CONVERT(bit,CASE WHEN ready.SkuId IS NOT NULL THEN 1 ELSE 0 END) AS Committed,
                    CONVERT(bit,CASE WHEN {App03FieldB.NonGiftSku} THEN 1 ELSE 0 END) AS NonGift,
                    b.OnHandBaseQuantity AS Quantity,b.OnHandCostAmount AS Value,
                    p.OnHandBaseQuantity AS PoolQuantity,p.AllocatedBaseQuantity AS Allocated,
                    CASE WHEN @Vehicle IS NULL THEN 'NOT_SELECTED'
                        WHEN o.SkuId IS NOT NULL AND vb.SkuId IS NOT NULL AND o.BaseQuantity=0 AND o.CostAmount=0
                            AND EXISTS(SELECT 1 FROM dbo.BusinessCommand oc
                                JOIN dbo.C2CommandScope os ON os.TenantId=oc.TenantId AND os.CommandRowId=oc.Id
                                JOIN dbo.Trip ot ON ot.TenantId=os.TenantId AND ot.Id=os.LoadTripId
                                WHERE oc.TenantId=o.TenantId AND oc.Status='APPLIED' AND oc.OutcomeCode='A_VEHICLE_OPENED'
                                    AND os.RoleCode='warehouse' AND os.IsD1Load=0 AND ot.VehicleLocationId=o.StockLocationId
                                    AND o.SnapshotCode='APP03-A-VEHICLE-'+REPLACE(CONVERT(varchar(36),oc.Id),'-',''))
                            THEN 'PRESENT'
                        WHEN o.SkuId IS NULL AND vb.SkuId IS NULL
                            AND NOT EXISTS(SELECT 1 FROM dbo.StockPool vp WHERE vp.TenantId=r.TenantId
                                AND vp.StockLocationId=@Vehicle AND vp.SkuId=r.SkuId)
                            AND NOT EXISTS(SELECT 1 FROM dbo.F03LotOpening vo JOIN dbo.F03Lot vl
                                ON vl.TenantId=vo.TenantId AND vl.Id=vo.LotId
                                WHERE vo.TenantId=r.TenantId AND vo.LocationId=@Vehicle AND vl.SkuId=r.SkuId)
                            THEN 'MISSING' ELSE 'INCONSISTENT' END AS VehicleOpening
                FROM dbo.App03ReceiptReadiness r
                JOIN dbo.Sku k ON k.TenantId=r.TenantId AND k.Id=r.SkuId
                LEFT JOIN dbo.App03SalesStockReady sr ON sr.TenantId=r.TenantId AND sr.ReadinessId=r.Id
                LEFT JOIN ({App03SalesReadinessSql.CommittedStockPairs}) ready
                    ON ready.TenantId=r.TenantId AND ready.LocationId=r.LocationId AND ready.SkuId=r.SkuId
                LEFT JOIN dbo.PhysicalStockBalance b ON b.TenantId=r.TenantId AND b.StockLocationId=r.LocationId AND b.SkuId=r.SkuId
                LEFT JOIN dbo.StockPool p ON p.TenantId=r.TenantId AND p.StockLocationId=r.LocationId AND p.SkuId=r.SkuId
                LEFT JOIN dbo.PhysicalStockOpening o ON o.TenantId=r.TenantId AND o.StockLocationId=@Vehicle AND o.SkuId=r.SkuId
                LEFT JOIN dbo.PhysicalStockBalance vb ON vb.TenantId=r.TenantId AND vb.StockLocationId=@Vehicle AND vb.SkuId=r.SkuId
                WHERE r.TenantId=@Tenant AND r.LocationId=@Warehouse
                ORDER BY k.Code,k.Id
                """, new { Tenant = tenant, Warehouse = warehouse, Vehicle = vehicle }, tx, ct));
            List<App03BReadinessItem> pairs = [];
            foreach (var row in rows)
            {
                // Read all signed free quantities (also expired/zero/negative) for reconciliation.
                // Existing A selection continues using the positive/unexpired variant of this query.
                var raw = row.Committed
                    ? (await ReadWarehouseLotAvailability(db, tx, tenant, row.SkuId, warehouse,
                        connections.UsesDevF05, connections.UsesApp05Successor, inbound: true, eligibleOnly: false, ct, bRelease: true)).ToArray()
                    : Array.Empty<F03LotAvailability>();
                var lotViews = raw.Select(l => new App03BReadinessLot(l.LotId, l.Code, l.ExpiresOn, l.Quantity,
                    App03BReadinessRules.EligibleLotQuantity(l.Quantity, l.ExpiresOn, date))).ToArray();
                decimal? allFree = raw.Length == 0 ? null : raw.Sum(l => l.Quantity);
                decimal? eligible = raw.Length == 0 ? null : lotViews.Sum(l => l.EligibleQuantity);
                bool rightSourcesValid = !row.Committed || await F03LotLineage.ValidWarehousePair(
                    db, tx, tenant, warehouse, row.SkuId, connections.UsesApp05Successor, ct);
                if (row.Committed && vehicle is Guid vehicleId)
                    row.VehicleOpening = await B01BVehicleOpening.State(db, tx, tenant, vehicleId, row.SkuId, ct);
                var reasons = App03BReadinessRules.Reasons(new(row.Committed, row.BaseUom, row.Step,
                    row.UnitCount, row.NonGift, row.Quantity, row.Value, row.PoolQuantity, row.Allocated,
                    rightSourcesValid, allFree, eligible, raw.Any(l => l.Quantity < 0 || l.Quantity % 1 != 0),
                    tripState, row.VehicleOpening));
                pairs.Add(new(row.ReadinessId, row.TransitionId, row.SkuId, row.SkuCode, row.SkuName, row.BaseUom,
                    row.Step, row.Quantity, row.Value, row.PoolQuantity, row.Allocated,
                    row.PoolQuantity - row.Allocated, eligible, row.VehicleOpening,
                    reasons.Length == 0 ? "PRECHECK_PASSED" : "BLOCKED", reasons, lotViews));
            }
            return new App03BReadinessCatalog(date, at, warehouse, trip, vehicle, tripState, false, pairs);
        }, ct);
    }
}
