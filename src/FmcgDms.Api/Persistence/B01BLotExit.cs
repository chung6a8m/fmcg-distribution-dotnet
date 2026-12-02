using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

internal sealed record B01BLotQuantity(Guid LotId, decimal Held, decimal Loaded);
internal sealed record B01BLotExitItem(Guid LotId, decimal NeverLoaded, decimal Returned);

// No-sale B exit only. Existing immutable hold, manifest, unload and quota
// records own the effects. No new route, stock ledger or A reservation.
internal static class B01BLotExit
{
    internal static B01BLotExitItem[]? Plan(IEnumerable<B01BLotQuantity> facts,
        decimal granted, decimal loaded)
    {
        var rows = facts.ToArray();
        if (granted <= 0 || granted % 1 != 0 || loaded < 0 || loaded > granted ||
            loaded % 1 != 0 || rows.Length == 0 ||
            rows.Select(row => row.LotId).Distinct().Count() != rows.Length ||
            rows.Any(row => row.LotId == Guid.Empty || row.Held <= 0 || row.Held % 1 != 0 ||
                row.Loaded < 0 || row.Loaded % 1 != 0 || row.Loaded > row.Held) ||
            rows.Sum(row => row.Held) != granted || rows.Sum(row => row.Loaded) != loaded)
            return null;
        // Expiry is deliberately not a return filter. Returned stock must keep
        // its original lot identity, even when it is no longer sale-eligible.
        return rows.OrderBy(row => row.LotId)
            .Select(row => new B01BLotExitItem(row.LotId, row.Held - row.Loaded, row.Loaded))
            .ToArray();
    }

    internal static Task<bool> IsTracked(SqlConnection db, SqlTransaction tx,
        string tenant, Guid right, CancellationToken ct) =>
        db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT CONVERT(bit,CASE WHEN EXISTS(
                SELECT 1 FROM dbo.StockRight r WHERE r.TenantId=@Tenant AND r.Id=@Right AND r.RightKind='B'
                    AND (EXISTS(SELECT 1 FROM dbo.F03LotHold h WHERE h.TenantId=r.TenantId AND h.StockRightId=r.Id)
                         OR EXISTS(SELECT 1 FROM dbo.F03Unit u WHERE u.TenantId=r.TenantId AND u.SkuId=r.SkuId)
                         OR EXISTS(SELECT 1 FROM dbo.F03Lot l WHERE l.TenantId=r.TenantId AND l.SkuId=r.SkuId))
                ) THEN 1 ELSE 0 END);
            """, new { Tenant = tenant, Right = right }, tx, cancellationToken: ct));

    internal static async Task<B01BLotExitItem[]?> ReadPlan(SqlConnection db, SqlTransaction tx,
        string tenant, Guid warehouse, Guid sku, Guid right, decimal granted, decimal loaded,
        bool successor, CancellationToken ct)
    {
        var scope = new { Tenant = tenant, Warehouse = warehouse, Sku = sku, Right = right, Granted = granted };
        bool valid = await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT CONVERT(bit,CASE WHEN EXISTS(
                SELECT 1 FROM dbo.StockRight r
                JOIN dbo.BQuota b ON b.TenantId=r.TenantId AND b.StockRightId=r.Id
                WHERE r.TenantId=@Tenant AND r.Id=@Right AND r.StockLocationId=@Warehouse
                    AND r.SkuId=@Sku AND r.RightKind='B' AND r.Status='HELD'
                    AND r.GrantedBaseQuantity=@Granted AND r.ConsumedBaseQuantity=0 AND r.ReleasedBaseQuantity=0
                    AND NOT EXISTS(SELECT 1 FROM dbo.SaleDelivery d WHERE d.TenantId=r.TenantId AND d.StockRightId=r.Id)
                    AND NOT EXISTS(SELECT 1 FROM dbo.D3BQuotaRelease q WHERE q.TenantId=r.TenantId AND q.StockRightId=r.Id)
            ) THEN 1 ELSE 0 END);
            """, scope, tx, cancellationToken: ct));
        if (!valid || !await F03LotLineage.ValidWarehousePair(db, tx, tenant, warehouse, sku, successor, ct))
            return null;

        // A held right may have been granted using capacity restored by an
        // earlier B no-sale exit. Aggregate pool/ledger proof alone cannot
        // establish that the earlier manifest returned its exact lots.
        // Revalidate committed historical releases before Open, Load or D3
        // plans a new effect. The historical reader calls ReadQuantities,
        // not ReadPlan, so this does not recurse or inspect an uncommitted exit.
        if (await ReadCommittedReleaseLots(db, tx, tenant, warehouse, sku, successor, ct) is null)
            return null;

        return await ReadQuantities(db, tx, tenant, right, granted, loaded, ct);
    }

    private static async Task<B01BLotExitItem[]?> ReadQuantities(SqlConnection db, SqlTransaction tx,
        string tenant, Guid right, decimal granted, decimal loaded, CancellationToken ct)
    {
        var scope = new { Tenant = tenant, Right = right };
        var rows = await db.QueryAsync<B01BLotQuantity>(new CommandDefinition("""
            WITH Held AS (
                SELECT h.LotId,h.Quantity FROM dbo.F03LotHold h
                WHERE h.TenantId=@Tenant AND h.StockRightId=@Right
            ), Loaded AS (
                SELECT l.LotId,SUM(l.Quantity) AS Quantity
                FROM dbo.F03LotLoad l
                JOIN dbo.TripManifestLine m ON m.TenantId=l.TenantId AND m.Id=l.ManifestLineId
                WHERE m.TenantId=@Tenant AND m.StockRightId=@Right
                GROUP BY l.LotId
            )
            SELECT COALESCE(h.LotId,l.LotId) AS LotId,
                COALESCE(h.Quantity,0) AS Held,COALESCE(l.Quantity,0) AS Loaded
            FROM Held h FULL OUTER JOIN Loaded l ON l.LotId=h.LotId;
            """, scope, tx, cancellationToken: ct));
        return Plan(rows, granted, loaded);
    }

    private sealed record CommittedRelease(Guid RightId, Guid? SourceId, decimal Granted,
        decimal Consumed, decimal Released, string Status, decimal Loaded);

    // Restore free capacity from existing immutable records only. A no-sale
    // release has returned every loaded lot and freed every never-loaded hold.
    // VerifyMainHeldPool independently binds D3 source, command, physical legs
    // and aggregate release, then verify each original manifest/lot.
    internal static async Task<Dictionary<Guid, decimal>?> ReadCommittedReleaseLots(SqlConnection db,
        SqlTransaction tx, string tenant, Guid warehouse, Guid sku, bool successor, CancellationToken ct)
    {
        var rows = (await db.QueryAsync<CommittedRelease>(new CommandDefinition("""
            SELECT r.Id AS RightId,q.TripUnloadId AS SourceId,r.GrantedBaseQuantity AS Granted,
                r.ConsumedBaseQuantity AS Consumed,r.ReleasedBaseQuantity AS Released,r.Status,
                COALESCE((SELECT SUM(m.LoadedBaseQuantity) FROM dbo.TripManifestLine m
                    WHERE m.TenantId=r.TenantId AND m.StockRightId=r.Id),0) AS Loaded
            FROM dbo.StockRight r
            LEFT JOIN dbo.D3BQuotaRelease q ON q.TenantId=r.TenantId AND q.StockRightId=r.Id
            WHERE r.TenantId=@Tenant AND r.StockLocationId=@Warehouse AND r.SkuId=@Sku AND r.RightKind='B'
                AND (r.ReleasedBaseQuantity>0 OR q.StockRightId IS NOT NULL OR r.Status='RELEASED')
                AND (EXISTS(SELECT 1 FROM dbo.F03LotHold h WHERE h.TenantId=r.TenantId AND h.StockRightId=r.Id)
                    OR EXISTS(SELECT 1 FROM dbo.F03Unit u WHERE u.TenantId=r.TenantId AND u.SkuId=r.SkuId)
                    OR EXISTS(SELECT 1 FROM dbo.F03Lot l WHERE l.TenantId=r.TenantId AND l.SkuId=r.SkuId));
            """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku }, tx, cancellationToken: ct))).ToArray();
        Dictionary<Guid, decimal> result = [];
        if (rows.Length == 0) return result;
        if (!await F03LotLineage.ValidWarehousePair(db, tx, tenant, warehouse, sku, successor, ct)
            || !await App01dCashierUnloadService.VerifyMainHeldPool(db, tx, tenant, new(warehouse, sku), ct, successor))
            return null;
        foreach (var row in rows)
        {
            if (row.SourceId is not Guid source || row.Consumed != 0 || row.Released != row.Granted || row.Status != "RELEASED")
                return null;
            var plan = await ReadQuantities(db, tx, tenant, row.RightId, row.Granted, row.Loaded, ct);
            if (plan is null || !await VerifyWrittenReturn(db, tx, tenant, source, row.RightId, plan, ct))
                return null;
            foreach (var lot in plan)
                result[lot.LotId] = result.GetValueOrDefault(lot.LotId) + lot.NeverLoaded + lot.Returned;
        }
        return result;
    }

    internal static async Task<bool> VerifyWrittenReturn(SqlConnection db, SqlTransaction tx,
        string tenant, Guid unloadSource, Guid right, IReadOnlyList<B01BLotExitItem> plan,
        CancellationToken ct)
    {
        // The enclosing D3 command is still RECEIVED; verify exact rows in
        // its transaction rather than claiming that it is already committed.
        var scope = new { Tenant = tenant, Source = unloadSource, Right = right };
        var releases = (await db.QueryAsync<(decimal Released, decimal NeverLoaded)>(new CommandDefinition("""
            SELECT ReleasedBaseQuantity AS Released,NeverLoadedBaseQuantity AS NeverLoaded
            FROM dbo.D3BQuotaRelease
            WHERE TenantId=@Tenant AND TripUnloadId=@Source AND StockRightId=@Right;
            """, scope, tx, cancellationToken: ct))).ToArray();
        if (releases.Length != 1 || releases[0].Released != plan.Sum(lot => lot.NeverLoaded + lot.Returned) ||
            releases[0].NeverLoaded != plan.Sum(lot => lot.NeverLoaded))
            return false;

        var actual = (await db.QueryAsync<(Guid LotId, decimal Quantity)>(new CommandDefinition("""
            SELECT u.LotId,SUM(u.Quantity) AS Quantity
            FROM dbo.App03LotUnload u
            JOIN dbo.D3TripUnloadLine l ON l.TenantId=u.TenantId AND l.TripManifestLineId=u.ManifestLineId
            WHERE l.TenantId=@Tenant AND l.TripUnloadId=@Source AND l.StockRightId=@Right AND l.RightKind='B'
            GROUP BY u.LotId;
            """, scope, tx, cancellationToken: ct))).OrderBy(lot => lot.LotId).ToArray();
        var expected = plan.Where(lot => lot.Returned > 0).OrderBy(lot => lot.LotId)
            .Select(lot => (lot.LotId, Quantity: lot.Returned)).ToArray();
        if (!expected.SequenceEqual(actual)) return false;

        // Aggregate equality cannot prove that a returned lot came from
        // the same manifest line. In the no-sale lane every loaded lot
        // must be returned in full on its own immutable load identity.
        return await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT CONVERT(bit,CASE WHEN NOT EXISTS(
                SELECT 1 FROM dbo.TripManifestLine m
                JOIN dbo.F03LotLoad l ON l.TenantId=m.TenantId AND l.ManifestLineId=m.Id
                LEFT JOIN dbo.App03LotUnload u ON u.TenantId=l.TenantId
                    AND u.ManifestLineId=l.ManifestLineId AND u.LotId=l.LotId
                LEFT JOIN dbo.D3TripUnloadLine d ON d.TenantId=m.TenantId AND d.TripManifestLineId=m.Id
                    AND d.TripUnloadId=@Source AND d.StockRightId=@Right AND d.RightKind='B'
                WHERE m.TenantId=@Tenant AND m.StockRightId=@Right
                    AND (d.TripManifestLineId IS NULL OR u.LotId IS NULL OR u.Quantity<>l.Quantity)
            ) THEN 1 ELSE 0 END);
            """, scope, tx, cancellationToken: ct));
    }
}
