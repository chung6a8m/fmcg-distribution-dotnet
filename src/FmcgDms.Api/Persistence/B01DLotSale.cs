using System.Security.Claims;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

// Isolated B01D sale candidate. Do not enable B lot sale in the persistent
// owner workspace until post-sale D3 return, release and close are qualified.
// The original D2 transaction remains the only posting owner.
public sealed partial class App01c2BPostingService
{
    private bool B01DEnabled => connections.UsesB01DVerifier && connections.UsesB01CCommercial &&
        connections.UsesApp05Successor && connections.UsesApp02d2 && connections.UsesApp02d3;

    private void RequireB01DVerifier()
    {
        if (!B01DEnabled)
            throw new UnauthorizedAccessException("B01D isolated verifier is disabled.");
    }

    internal Task<BusinessCommandOutcome> PostB01DSale(ClaimsPrincipal user, D2SaleInput input,
        CancellationToken ct)
    {
        RequireB01DVerifier();
        return PostSale(user, D2Command(input), new D2PostingContext(input.SelectionId, input.OutletId,
            D3Runtime: true, Field: true, B01D: true), ct);
    }

    internal Task<(D2SalePreview?, BusinessCommandOutcome)> PreviewB01DSale(
        ClaimsPrincipal user, D2SaleInput input, CancellationToken ct)
    {
        RequireB01DVerifier();
        return ReadD2(user, input.TripId, async (db, tx, tenant, actor) =>
        {
            var preview = new D2PreviewResult();
            if (!ValidKey(input.SourceNumber, 80))
                return (preview.Value, BusinessCommandOutcome.Rejected("INVALID_COMMAND_IDENTITY"));
            var outcome = await ValidateAndPost(db, tx, tenant, actor, Guid.Empty, D2Command(input),
                new D2PostingContext(input.SelectionId, input.OutletId, preview,
                    D3Runtime: true, Field: true, B01D: true), ct);
            return (preview.Value, outcome);
        }, ct, b01d: true);
    }

    private sealed record B01DLotFact(Guid ManifestId, Guid LotId, string Code, DateTime ExpiresOn,
        decimal Loaded, decimal Issued, bool ReceiptBound);
    private sealed record B01DLotPick(Guid LotId, decimal Quantity);
    private sealed record B01DManifestFact(Guid Id, decimal Loaded, decimal Issued);

    // Called inside the original serializable transaction, after authorization
    // and command/trip locks; the receipt/load domain gate precedes both.
    // Reconcile all manifests on the right (not merely the chosen manifest).
    private static async Task<B01DLotFact[]?> ReadB01DLotFacts(SqlConnection db, SqlTransaction tx,
        string tenant, Guid tripId, Guid skuId, Guid manifestId, ManifestRight right, TripScope trip,
        CancellationToken ct)
    {
        if (right.VehicleLocationId != trip.VehicleLocationId || right.ReleasedBaseQuantity != 0 ||
            right.RightStatus != "HELD" || trip.Status is not ("PREPARED" or "IN_PROGRESS") ||
            trip.VehicleKind != "VEHICLE" || !trip.VehicleActive)
            return null;
        var scope = new { Tenant = tenant, Right = right.StockRightId, Warehouse = right.WarehouseLocationId,
            Vehicle = trip.VehicleLocationId, Trip = tripId, Sku = skuId };
        bool eligible = await db.ExecuteScalarAsync<bool>(Sql($"""
            SELECT CONVERT(bit,CASE WHEN EXISTS(
                SELECT 1 FROM ({App03SalesReadinessSql.CommittedStockPairs}) ready
                JOIN dbo.Sku k ON k.TenantId=ready.TenantId AND k.Id=ready.SkuId AND k.IsActive=1
                JOIN dbo.StockLocation w ON w.TenantId=ready.TenantId AND w.Id=ready.LocationId
                    AND w.IsActive=1 AND w.Kind='WAREHOUSE'
                WHERE ready.TenantId=@Tenant AND ready.LocationId=@Warehouse AND ready.SkuId=@Sku
                    AND k.BaseUom COLLATE Latin1_General_100_BIN2='EA' AND {App03FieldB.NonGiftSku}
                    AND EXISTS(SELECT 1 FROM dbo.F03Unit u WHERE u.TenantId=k.TenantId AND u.SkuId=k.Id
                        AND u.UomCode='EA' AND u.Factor=1 AND u.Step=1)
                    AND (SELECT COUNT(*) FROM dbo.F03Unit u WHERE u.TenantId=k.TenantId AND u.SkuId=k.Id)=1
            ) AND NOT EXISTS(SELECT 1 FROM dbo.D3BQuotaRelease WHERE TenantId=@Tenant AND StockRightId=@Right)
            AND NOT EXISTS(SELECT 1 FROM dbo.D3TripUnloadLine WHERE TenantId=@Tenant AND StockRightId=@Right)
            AND NOT EXISTS(SELECT 1 FROM dbo.SaleDelivery d WHERE d.TenantId=@Tenant AND d.TripId=@Trip
                AND d.RightKind='B' AND NOT EXISTS(SELECT 1 FROM dbo.App03BSalePricing p
                    WHERE p.TenantId=d.TenantId AND p.SaleDeliveryId=d.Id AND p.Currency='VND'))
            THEN 1 ELSE 0 END)
            """, scope, tx, ct));
        if (!eligible ||
            !await App01a2CommandService.B01BWarehouseCompatible(db, tx, tenant, tripId, right.WarehouseLocationId, ct, true) ||
            !await F03LotLineage.ValidWarehousePair(db, tx, tenant, right.WarehouseLocationId, skuId, true, ct) ||
            !await App01dCashierUnloadService.VerifyMainHeldPool(db, tx, tenant, new(right.WarehouseLocationId, skuId), ct, true) ||
            await B01BLotExit.ReadCommittedReleaseLots(db, tx, tenant, right.WarehouseLocationId, skuId, true, ct) is null ||
            await B01BVehicleOpening.State(db, tx, tenant, trip.VehicleLocationId, skuId, ct) != "PRESENT")
            return null;

        var manifests = (await db.QueryAsync<B01DManifestFact>(Sql("""
            SELECT m.Id,m.LoadedBaseQuantity AS Loaded,COALESCE((SELECT SUM(d.BaseQuantity)
                FROM dbo.SaleDelivery d WHERE d.TenantId=m.TenantId AND d.TripManifestLineId=m.Id),0) AS Issued
            FROM dbo.TripManifestLine m
            WHERE m.TenantId=@Tenant AND m.StockRightId=@Right AND m.TripId=@Trip
                AND m.RightKind='B' AND m.IsC3=1 AND m.WarehouseLocationId=@Warehouse
                AND m.VehicleLocationId=@Vehicle AND m.SkuId=@Sku;
            """, scope, tx, ct))).ToArray();
        // Reject any historical delivery without a complete issue, same
        // manifest/right/SKU or B01C immutable pricing provenance.
        bool historyValid = await db.ExecuteScalarAsync<bool>(Sql("""
            SELECT CONVERT(bit,CASE WHEN NOT EXISTS(
                SELECT 1 FROM dbo.SaleDelivery d
                JOIN dbo.TripManifestLine m ON m.TenantId=d.TenantId AND m.Id=d.TripManifestLineId
                WHERE d.TenantId=@Tenant AND m.StockRightId=@Right AND (
                    d.StockRightId<>@Right OR d.TripId<>@Trip OR d.SkuId<>@Sku OR d.RightKind<>'B'
                    OR d.BaseQuantity<>(SELECT COALESCE(SUM(i.Quantity),0) FROM dbo.F03LotIssue i
                        WHERE i.TenantId=d.TenantId AND i.DeliveryId=d.Id)
                    OR EXISTS(SELECT 1 FROM dbo.F03LotIssue i WHERE i.TenantId=d.TenantId AND i.DeliveryId=d.Id
                        AND NOT EXISTS(SELECT 1 FROM dbo.F03LotLoad l WHERE l.TenantId=i.TenantId
                            AND l.ManifestLineId=m.Id AND l.LotId=i.LotId))
                    OR NOT EXISTS(SELECT 1 FROM dbo.App03BSalePricing p
                        JOIN dbo.F04PricePlan f ON f.TenantId=p.TenantId AND f.Id=p.PlanId
                        WHERE p.TenantId=d.TenantId AND p.SaleDeliveryId=d.Id AND p.Currency='VND'
                            AND f.EvidenceRef LIKE 'DEV-B-SALES-READY-01C:%' AND d.PayableAmount=d.BaseQuantity*p.UnitPrice)
                )) THEN 1 ELSE 0 END)
            """, scope, tx, ct));
        if (!historyValid || !await B01BLotExit.ValidIssues(db, tx, tenant, right.StockRightId,
                right.ConsumedBaseQuantity, ct) || manifests.Length == 0 || !manifests.Any(m => m.Id == manifestId)
            || manifests.Sum(m => m.Issued) != right.ConsumedBaseQuantity
            || manifests.Sum(m => m.Loaded) > right.GrantedBaseQuantity)
            return null;

        var facts = (await db.QueryAsync<B01DLotFact>(Sql("""
            SELECT m.Id AS ManifestId,l.Id AS LotId,l.Code,l.ExpiresOn,p.Quantity AS Loaded,
                COALESCE((SELECT SUM(i.Quantity) FROM dbo.F03LotIssue i
                    JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.DeliveryId
                    WHERE i.TenantId=p.TenantId AND i.LotId=p.LotId AND d.TripManifestLineId=m.Id),0) AS Issued,
                CONVERT(bit,CASE WHEN l.SkuId=@Sku AND EXISTS(
                    SELECT 1 FROM dbo.App03LotReceiptBasis o WHERE o.TenantId=l.TenantId
                        AND o.LotId=l.Id AND o.LocationId=@Warehouse)
                    THEN 1 ELSE 0 END) AS ReceiptBound
            FROM dbo.TripManifestLine m
            JOIN dbo.F03LotLoad p ON p.TenantId=m.TenantId AND p.ManifestLineId=m.Id
            JOIN dbo.F03Lot l ON l.TenantId=p.TenantId AND l.Id=p.LotId
            WHERE m.TenantId=@Tenant AND m.StockRightId=@Right
            ORDER BY l.ExpiresOn,l.Code COLLATE Latin1_General_100_BIN2,l.Id,m.Id;
            """, scope, tx, ct))).ToArray();
        if (facts.Length == 0 || facts.Any(l => !l.ReceiptBound || l.Loaded <= 0 ||
                l.Loaded % 1 != 0 || l.Issued % 1 != 0 || l.Issued < 0 || l.Issued > l.Loaded ||
                !manifests.Any(m => m.Id == l.ManifestId)) ||
            manifests.Any(m => facts.Where(l => l.ManifestId == m.Id).Sum(l => l.Loaded) != m.Loaded
                || facts.Where(l => l.ManifestId == m.Id).Sum(l => l.Issued) != m.Issued))
            return null;
        return facts;
    }

    private static IEnumerable<B01DLotFact> EligibleB01DFacts(B01DLotFact[] facts, Guid manifest,
        DateTime date) => facts.Where(l => l.ExpiresOn.Date >= date.Date && l.Loaded > l.Issued)
            .TakeWhile(l => l.ManifestId == manifest);

    private static async Task<B01DLotPick[]?> PlanB01DLotIssue(SqlConnection db, SqlTransaction tx,
        string tenant, PostBSaleDeliveryReceiptCommand request, ManifestRight right, TripScope trip,
        CancellationToken ct)
    {
        var facts = await ReadB01DLotFacts(db, tx, tenant, request.TripId, request.SkuId,
            request.TripManifestLineId, right, trip, ct);
        if (facts is null) return null;
        // FEFO across the loaded right; a single-sale manifest must supply
        // every selected unit. No substitution with A-held, expired or other
        // manifest stock. Expiry is inclusive on the controlled business day.
        decimal remaining = request.BaseQuantity;
        List<B01DLotPick> picks = [];
        foreach (var fact in EligibleB01DFacts(facts, request.TripManifestLineId, trip.BusinessDate))
        {
            decimal take = Math.Min(remaining, fact.Loaded - fact.Issued);
            picks.Add(new(fact.LotId, take));
            remaining -= take;
            if (remaining == 0) return picks.ToArray();
        }
        return null;
    }

    // Only the explicit isolated verifier advertises these rows. Use the
    // same locked lineage and FEFO-prefix computation as preview/post; never
    // turn the aggregate loaded counter into an available lot quantity.
    private static async Task<D2LineOption[]> ReadB01DWorkspaceLines(SqlConnection db, SqlTransaction tx,
        string tenant, Guid tripId, CancellationToken ct)
    {
        var trip = await db.QuerySingleOrDefaultAsync<TripScope>(Sql($"""
            SELECT t.VehicleLocationId,t.BusinessDate,t.Status,v.Kind AS VehicleKind,v.IsActive AS VehicleActive
            FROM dbo.Trip t JOIN dbo.StockLocation v ON v.TenantId=t.TenantId AND v.Id=t.VehicleLocationId
            WHERE t.TenantId=@Tenant AND t.Id=@Trip AND t.BusinessDate={App03FieldB.BusinessDate};
            """, new { Tenant = tenant, Trip = tripId }, tx, ct));
        if (trip is null || trip.Status is not ("PREPARED" or "IN_PROGRESS") ||
            trip.VehicleKind != "VEHICLE" || !trip.VehicleActive) return [];
        var candidates = (await db.QueryAsync<ManifestRight>(Sql("""
            SELECT l.Id AS ManifestLineId,l.LoadSourceLineId,l.StockRightId,
                l.SkuId,l.WarehouseLocationId,l.VehicleLocationId,l.LoadedBaseQuantity,
                r.GrantedBaseQuantity,r.ConsumedBaseQuantity,r.ReleasedBaseQuantity,r.Status AS RightStatus,
                CAST(k.Code+N' · '+k.Name AS nvarchar(300)) AS SkuLabel
            FROM dbo.TripManifestLine l
            JOIN dbo.TripManifest m ON m.TenantId=l.TenantId AND m.Id=l.TripManifestId
                AND m.TripId=l.TripId AND m.Status='LOADED' AND m.IsC3=1
            JOIN dbo.StockRight r ON r.TenantId=l.TenantId AND r.Id=l.StockRightId
                AND r.TripId=l.TripId AND r.SkuId=l.SkuId AND r.RightKind='B' AND r.Status='HELD'
            JOIN dbo.BQuota q ON q.TenantId=r.TenantId AND q.StockRightId=r.Id
            JOIN dbo.Sku k ON k.TenantId=l.TenantId AND k.Id=l.SkuId AND k.IsActive=1
            WHERE l.TenantId=@Tenant AND l.TripId=@Trip AND l.RightKind='B' AND l.IsC3=1
                AND l.VehicleLocationId=@Vehicle AND l.LoadedBaseQuantity>0
                AND r.ReleasedBaseQuantity=0 AND r.GrantedBaseQuantity>r.ConsumedBaseQuantity
                AND EXISTS(SELECT 1 FROM dbo.F03LotHold h WHERE h.TenantId=r.TenantId AND h.StockRightId=r.Id)
            ORDER BY k.Code,l.Id;
            """, new { Tenant = tenant, Trip = tripId, Vehicle = trip.VehicleLocationId }, tx, ct))).ToArray();
        List<D2LineOption> lines = [];
        foreach (var right in candidates)
        {
            var facts = await ReadB01DLotFacts(db, tx, tenant, tripId, right.SkuId, right.ManifestLineId, right, trip, ct);
            if (facts is null) continue;
            var available = Math.Min(right.GrantedBaseQuantity - right.ConsumedBaseQuantity,
                EligibleB01DFacts(facts, right.ManifestLineId, trip.BusinessDate).Sum(l => l.Loaded - l.Issued));
            if (available > 0)
                lines.Add(new(right.ManifestLineId, right.SkuId, right.SkuLabel, available, null) { LotTracked = true });
        }
        return lines.ToArray();
    }

    private static async Task WriteB01DLotIssue(SqlConnection db, SqlTransaction tx, string tenant,
        Guid delivery, B01DLotPick[] picks, CancellationToken ct)
    {
        foreach (var pick in picks)
            if (await db.ExecuteAsync(Sql("""
                INSERT dbo.F03LotIssue(TenantId,DeliveryId,LotId,Quantity)
                VALUES(@Tenant,@Delivery,@LotId,@Quantity)
                """, new { Tenant = tenant, Delivery = delivery, pick.LotId, pick.Quantity }, tx, ct)) != 1)
                throw new InvalidOperationException("B01D lot issue was not unique.");
        var actual = (await db.QueryAsync<B01DLotPick>(Sql("""
            SELECT LotId,Quantity FROM dbo.F03LotIssue
            WHERE TenantId=@Tenant AND DeliveryId=@Delivery;
            """, new { Tenant = tenant, Delivery = delivery }, tx, ct))).OrderBy(p => p.LotId);
        if (!actual.SequenceEqual(picks.OrderBy(p => p.LotId)))
            throw new InvalidOperationException("B01D lot issue differs from the locked plan.");
    }
}
