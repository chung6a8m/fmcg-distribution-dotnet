using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

internal sealed record B01BLotQuantity(Guid LotId, decimal Held, decimal Loaded, decimal Issued = 0);
internal sealed record B01BLotExitItem(Guid LotId, decimal NeverLoaded, decimal Returned);

// B lot exit. Existing immutable hold, manifest, issue, unload and quota
// records own the effects. No new route, stock ledger or A reservation.
internal static class B01BLotExit
{
    internal static B01BLotExitItem[]? Plan(IEnumerable<B01BLotQuantity> facts,
        decimal granted, decimal loaded, decimal consumed = 0)
    {
        var rows = facts.ToArray();
        if (granted <= 0 || granted % 1 != 0 || loaded < 0 || loaded > granted ||
            loaded % 1 != 0 || consumed < 0 || consumed > loaded || consumed % 1 != 0 || rows.Length == 0 ||
            rows.Select(row => row.LotId).Distinct().Count() != rows.Length ||
            rows.Any(row => row.LotId == Guid.Empty || row.Held <= 0 || row.Held % 1 != 0 ||
                row.Loaded < 0 || row.Loaded % 1 != 0 || row.Loaded > row.Held ||
                row.Issued < 0 || row.Issued % 1 != 0 || row.Issued > row.Loaded) ||
            rows.Sum(row => row.Held) != granted || rows.Sum(row => row.Loaded) != loaded ||
            rows.Sum(row => row.Issued) != consumed)
            return null;
        // Expiry is deliberately not a return filter. Returned stock must keep
        // its original lot identity, even when it is no longer sale-eligible.
        return rows.OrderBy(row => row.LotId)
            .Select(row => new B01BLotExitItem(row.LotId, row.Held - row.Loaded, row.Loaded - row.Issued))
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
        bool successor, CancellationToken ct, decimal consumed = 0)
    {
        var scope = new { Tenant = tenant, Warehouse = warehouse, Sku = sku, Right = right, Granted = granted, Consumed = consumed };
        bool valid = await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT CONVERT(bit,CASE WHEN EXISTS(
                SELECT 1 FROM dbo.StockRight r
                JOIN dbo.BQuota b ON b.TenantId=r.TenantId AND b.StockRightId=r.Id
                WHERE r.TenantId=@Tenant AND r.Id=@Right AND r.StockLocationId=@Warehouse
                    AND r.SkuId=@Sku AND r.RightKind='B' AND r.Status=CASE WHEN @Consumed=@Granted THEN 'CONSUMED' ELSE 'HELD' END
                    AND r.GrantedBaseQuantity=@Granted AND r.ConsumedBaseQuantity=@Consumed AND r.ReleasedBaseQuantity=0
                    AND (@Consumed>0 OR NOT EXISTS(SELECT 1 FROM dbo.SaleDelivery d WHERE d.TenantId=r.TenantId AND d.StockRightId=r.Id))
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

        return await ReadQuantities(db, tx, tenant, right, granted, loaded, ct, consumed);
    }

    private static async Task<B01BLotExitItem[]?> ReadQuantities(SqlConnection db, SqlTransaction tx,
        string tenant, Guid right, decimal granted, decimal loaded, CancellationToken ct, decimal consumed = 0)
    {
        var scope = new { Tenant = tenant, Right = right };
        if (!await ValidIssues(db, tx, tenant, right, consumed, ct)) return null;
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
            ), Issued AS (
                SELECT i.LotId,SUM(i.Quantity) AS Quantity
                FROM dbo.F03LotIssue i
                JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.DeliveryId
                WHERE d.TenantId=@Tenant AND d.StockRightId=@Right
                GROUP BY i.LotId
            )
            SELECT COALESCE(h.LotId,l.LotId,i.LotId) AS LotId,
                COALESCE(h.Quantity,0) AS Held,COALESCE(l.Quantity,0) AS Loaded,
                COALESCE(i.Quantity,0) AS Issued
            FROM Held h FULL OUTER JOIN Loaded l ON l.LotId=h.LotId
            FULL OUTER JOIN Issued i ON i.LotId=COALESCE(h.LotId,l.LotId);
            """, scope, tx, cancellationToken: ct));
        return Plan(rows, granted, loaded, consumed);
    }

    private sealed record AtomicConsumption(decimal BaseQuantity, string ProducerId,
        string CommandId, string EvidenceRef);

    // Additional admission proof, not a substitute for ValidIssues. No ordinary
    // field, legacy D2 or isolated B01D posting can acquire W3A admission.
    internal static async Task<bool> IsOwnedAtomicConsumption(SqlConnection db, SqlTransaction tx,
        string tenant, Guid right, decimal consumed, CancellationToken ct)
    {
        if (consumed <= 0) return false;
        var scope = new { Tenant = tenant, Right = right };
        var rows = (await db.QueryAsync<AtomicConsumption>(new CommandDefinition("""
            SELECT d.BaseQuantity,c.ProducerId,c.CommandId,e.EvidenceRef
            FROM dbo.SaleDelivery d WITH (HOLDLOCK)
            JOIN dbo.BusinessSource s WITH (HOLDLOCK) ON s.TenantId=d.TenantId AND s.Id=d.BusinessSourceId
            JOIN dbo.BusinessCommand c WITH (HOLDLOCK) ON c.TenantId=s.TenantId AND c.Id=s.BusinessCommandId
            JOIN dbo.D2SaleCommandScope sc WITH (HOLDLOCK) ON sc.TenantId=c.TenantId AND sc.CommandRowId=c.Id
            JOIN dbo.CashReceipt cash WITH (HOLDLOCK) ON cash.TenantId=d.TenantId AND cash.SaleDeliveryId=d.Id
            JOIN dbo.VerifiedCashEvidence e WITH (HOLDLOCK) ON e.TenantId=cash.TenantId
                AND e.EvidenceRef=cash.VerificationEvidenceRef
            WHERE d.TenantId=@Tenant AND d.StockRightId=@Right AND d.RightKind='B'
                AND d.BaseQuantity>0 AND s.SourceKind='B_SALE_DELIVERY' AND s.TripId=d.TripId
                AND s.CustomerId=d.CustomerId AND sc.TripId=d.TripId
                AND c.Status='APPLIED' AND c.OutcomeCode='B01E3_W3A_POSTED'
                AND c.ActorId=s.ActorId AND c.ProducerId COLLATE Latin1_General_100_BIN2=c.ActorId
                AND e.TripId=d.TripId AND e.CustomerId=d.CustomerId AND e.ShipToSnapshotId=d.ShipToSnapshotId
                AND e.PaymentMethod='CASH' AND e.VerificationStatus='VERIFIED'
                AND e.VerifiedBy COLLATE Latin1_General_100_BIN2=c.ActorId
                AND e.VerifiedAmount=d.PayableAmount AND cash.ReceivedAmount=d.PayableAmount
            """, scope, tx, cancellationToken: ct))).ToArray();
        int deliveries = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM dbo.SaleDelivery WITH (HOLDLOCK)
            WHERE TenantId=@Tenant AND StockRightId=@Right
            """, scope, tx, cancellationToken: ct));
        return deliveries > 0 && rows.Length == deliveries && rows.Sum(r => r.BaseQuantity) == consumed &&
            rows.All(r => string.Equals(r.EvidenceRef,
                App01c2BPostingService.W3AReference(tenant, r.ProducerId, r.CommandId), StringComparison.Ordinal));
    }

    // Proof is deliberately per delivery AND per manifest/lot. A right-wide
    // aggregate cannot authorize moving an issue from one loaded line to another.
    internal static async Task<bool> ValidIssues(SqlConnection db, SqlTransaction tx, string tenant,
        Guid right, decimal consumed, CancellationToken ct)
    {
        var scope = new { Tenant = tenant, Right = right, Consumed = consumed };
        if (consumed < 0 || consumed % 1 != 0)
            return false;
        // F03/no-sale profiles precede the APP-03 field pricing migration.
        // Do not bind optional sale tables in this branch, even in a SQL
        // conditional: SQL Server can resolve object names before evaluating it.
        // Prove absence by both the delivery's right and its manifest's right.
        if (consumed == 0)
            return await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT CONVERT(bit,CASE WHEN NOT EXISTS(
                    SELECT 1 FROM dbo.SaleDelivery d
                    WHERE d.TenantId=@Tenant AND (d.StockRightId=@Right OR EXISTS(
                        SELECT 1 FROM dbo.TripManifestLine m
                        WHERE m.TenantId=d.TenantId AND m.Id=d.TripManifestLineId
                            AND m.StockRightId=@Right))
                ) THEN 1 ELSE 0 END);
                """, scope, tx, cancellationToken: ct));

        // A positive consumption claim requires the field pricing schema and
        // the full source/receipt/ledger proof below. Never treat its absence
        // as a successful no-sale proof or silently migrate the database.
        if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT CONVERT(bit,CASE WHEN OBJECT_ID(N'dbo.App03BSalePricing',N'U') IS NOT NULL
                    THEN 1 ELSE 0 END);
                """, transaction: tx, cancellationToken: ct)))
            return false;
        return await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT CONVERT(bit,CASE WHEN
                @Consumed=COALESCE((SELECT SUM(d.BaseQuantity) FROM dbo.SaleDelivery d
                    WHERE d.TenantId=@Tenant AND d.StockRightId=@Right),0)
                AND NOT EXISTS(
                    SELECT 1 FROM dbo.SaleDelivery d
                    JOIN dbo.TripManifestLine m ON m.TenantId=d.TenantId AND m.Id=d.TripManifestLineId
                    JOIN dbo.StockRight r ON r.TenantId=m.TenantId AND r.Id=m.StockRightId
                    WHERE d.TenantId=@Tenant AND (d.StockRightId=@Right OR r.Id=@Right)
                    AND (d.StockRightId<>@Right OR r.Id<>@Right OR d.RightKind<>'B' OR m.RightKind<>'B'
                        OR d.TripId<>r.TripId OR d.SkuId<>r.SkuId OR d.BaseQuantity<=0
                        OR d.BaseQuantity<>(SELECT COALESCE(SUM(i.Quantity),0) FROM dbo.F03LotIssue i
                            WHERE i.TenantId=d.TenantId AND i.DeliveryId=d.Id)
                        OR EXISTS(SELECT 1 FROM dbo.F03LotIssue i WHERE i.TenantId=d.TenantId AND i.DeliveryId=d.Id
                            AND (i.Quantity<=0 OR i.Quantity<>FLOOR(i.Quantity)
                                OR NOT EXISTS(SELECT 1 FROM dbo.F03LotLoad l WHERE l.TenantId=i.TenantId
                                    AND l.ManifestLineId=m.Id AND l.LotId=i.LotId)))
                        OR NOT EXISTS(SELECT 1 FROM dbo.BusinessSource s
                            JOIN dbo.BusinessCommand c ON c.TenantId=s.TenantId AND c.Id=s.BusinessCommandId
                            JOIN dbo.D2SaleCommandScope sc ON sc.TenantId=c.TenantId AND sc.CommandRowId=c.Id
                            JOIN dbo.BusinessSourceLine sl ON sl.TenantId=s.TenantId AND sl.BusinessSourceId=s.Id
                                AND sl.Id=d.BusinessSourceLineId
                            JOIN dbo.App03BSalePricing p ON p.TenantId=d.TenantId AND p.SaleDeliveryId=d.Id
                            JOIN dbo.F04PricePlan f ON f.TenantId=p.TenantId AND f.Id=p.PlanId
                            JOIN dbo.CashReceipt cash ON cash.TenantId=d.TenantId AND cash.SaleDeliveryId=d.Id
                            JOIN dbo.ReceivableOpenItem ar ON ar.TenantId=d.TenantId AND ar.SaleDeliveryId=d.Id
                            JOIN dbo.ReceiptAllocation a ON a.TenantId=cash.TenantId AND a.CashReceiptId=cash.Id
                                AND a.ReceivableOpenItemId=ar.Id
                            WHERE s.TenantId=d.TenantId AND s.Id=d.BusinessSourceId AND s.SourceKind='B_SALE_DELIVERY'
                                AND s.TripId=d.TripId AND s.CustomerId=d.CustomerId AND c.Status='APPLIED'
                                AND sc.TripId=d.TripId AND sl.SkuId=d.SkuId AND sl.BaseQuantity=d.BaseQuantity
                                AND sl.Amount=d.PayableAmount AND p.Currency='VND'
                                AND f.CustomerId=d.CustomerId AND f.EvidenceRef LIKE 'DEV-B-SALES-READY-01C:%'
                                AND d.PayableAmount=d.BaseQuantity*p.UnitPrice
                                AND cash.ReceivedAmount=d.PayableAmount AND cash.AppliedAmount=d.PayableAmount
                                AND ar.OriginalAmount=d.PayableAmount AND ar.AppliedAmount=d.PayableAmount
                                AND ar.OutstandingAmount=0 AND a.AppliedAmount=d.PayableAmount
                                AND cash.BusinessSourceLineId=sl.Id AND ar.BusinessSourceLineId=sl.Id
                                AND cash.CustomerId=d.CustomerId AND cash.TripId=d.TripId
                                AND ar.CustomerId=d.CustomerId AND ar.RightKind='B' AND a.CustomerId=d.CustomerId
                                AND c.ActorId=s.ActorId
                                AND (SELECT COUNT(*) FROM dbo.ReceiptAllocation x WHERE x.TenantId=cash.TenantId
                                    AND x.CashReceiptId=cash.Id)=1
                                AND (SELECT COUNT(*) FROM dbo.LedgerEffect e WHERE e.TenantId=sl.TenantId
                                    AND e.BusinessSourceLineId=sl.Id)=6
                                AND (SELECT COUNT(*) FROM dbo.LedgerEffect e WHERE e.TenantId=sl.TenantId
                                    AND e.BusinessSourceLineId=sl.Id AND (
                                        (e.EffectKey='PHYSICAL-OUT' AND e.LedgerKind='PHYSICAL_STOCK'
                                            AND e.SkuId=d.SkuId AND e.StockLocationId=m.VehicleLocationId
                                            AND e.QuantityDelta=-d.BaseQuantity AND e.AmountDelta=-d.CostAmount)
                                        OR (e.EffectKey='COGS' AND e.LedgerKind='COGS'
                                            AND e.SkuId=d.SkuId AND e.QuantityDelta=0 AND e.AmountDelta=d.CostAmount)
                                        OR (e.EffectKey='AR-GROSS' AND e.LedgerKind='AR'
                                            AND e.CustomerId=d.CustomerId AND e.QuantityDelta=0 AND e.AmountDelta=d.PayableAmount)
                                        OR (e.EffectKey='AR-CASH-ALLOC' AND e.LedgerKind='AR'
                                            AND e.CustomerId=d.CustomerId AND e.QuantityDelta=0 AND e.AmountDelta=-d.PayableAmount)
                                        OR (e.EffectKey='CASH-CUSTODY' AND e.LedgerKind='CUSTODY'
                                            AND e.CustomerId=d.CustomerId AND e.QuantityDelta=0 AND e.AmountDelta=d.PayableAmount)
                                        OR (e.EffectKey='RIGHT-B-USED' AND e.LedgerKind='RIGHT_B_CONSUMED'
                                            AND e.SkuId=d.SkuId AND e.QuantityDelta=-d.BaseQuantity AND e.AmountDelta=0)
                                    ))=6)
                    ))
                AND NOT EXISTS(
                    SELECT 1 FROM dbo.F03LotLoad l
                    JOIN dbo.TripManifestLine m ON m.TenantId=l.TenantId AND m.Id=l.ManifestLineId
                    WHERE m.TenantId=@Tenant AND m.StockRightId=@Right
                    AND l.Quantity<(SELECT COALESCE(SUM(i.Quantity),0) FROM dbo.F03LotIssue i
                        JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.DeliveryId
                        WHERE d.TenantId=m.TenantId AND d.TripManifestLineId=m.Id AND i.LotId=l.LotId)
                )
                THEN 1 ELSE 0 END);
            """, scope, tx, cancellationToken: ct));
    }

    private sealed record CommittedRelease(Guid RightId, Guid? SourceId, decimal Granted,
        decimal Consumed, decimal Released, string Status, decimal Loaded);

    // Restore only unissued lots from existing immutable records. Consumed
    // units stay deducted from the warehouse receipt basis permanently.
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
            if (row.SourceId is not Guid source || row.Consumed < 0 || row.Released <= 0 || row.Released != row.Granted - row.Consumed || row.Status != "RELEASED")
                return null;
            var plan = await ReadQuantities(db, tx, tenant, row.RightId, row.Granted, row.Loaded, ct, row.Consumed);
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

        // A sold-out manifest has no return row. Every residual lot must
        // be returned on its exact original manifest; compare both directions.
        return await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            WITH Expected AS (
                SELECT m.Id AS ManifestLineId,l.LotId,l.Quantity-COALESCE(issued.Qty,0) AS Quantity
                FROM dbo.TripManifestLine m
                JOIN dbo.F03LotLoad l ON l.TenantId=m.TenantId AND l.ManifestLineId=m.Id
                OUTER APPLY (SELECT SUM(i.Quantity) AS Qty FROM dbo.F03LotIssue i
                    JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.DeliveryId
                    WHERE d.TenantId=m.TenantId AND d.TripManifestLineId=m.Id AND i.LotId=l.LotId) issued
                WHERE m.TenantId=@Tenant AND m.StockRightId=@Right AND l.Quantity>COALESCE(issued.Qty,0)
            ), Actual AS (
                SELECT u.ManifestLineId,u.LotId,u.Quantity
                FROM dbo.App03LotUnload u
                JOIN dbo.TripManifestLine m ON m.TenantId=u.TenantId AND m.Id=u.ManifestLineId
                WHERE m.TenantId=@Tenant AND m.StockRightId=@Right
            )
            SELECT CONVERT(bit,CASE WHEN NOT EXISTS(
                SELECT 1 FROM Expected e FULL OUTER JOIN Actual a
                    ON a.ManifestLineId=e.ManifestLineId AND a.LotId=e.LotId
                WHERE e.ManifestLineId IS NULL OR a.ManifestLineId IS NULL OR a.Quantity<>e.Quantity
            ) AND NOT EXISTS(
                SELECT 1 FROM Actual a WHERE NOT EXISTS(
                    SELECT 1 FROM dbo.D3TripUnloadLine d WHERE d.TenantId=@Tenant
                        AND d.TripManifestLineId=a.ManifestLineId AND d.TripUnloadId=@Source
                        AND d.StockRightId=@Right AND d.RightKind='B')
            ) THEN 1 ELSE 0 END);
            """, scope, tx, cancellationToken: ct));
    }
}
