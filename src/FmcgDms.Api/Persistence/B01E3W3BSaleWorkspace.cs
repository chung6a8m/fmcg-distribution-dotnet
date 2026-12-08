using System.Security.Claims;
using Dapper;

namespace FmcgDms.Api.Persistence;

internal sealed record W3BSaleWorkspace(string TenantId, string ActorId, string SessionId,
    Guid TripId, Guid? SnapshotId, D2LineOption[] Lines, FieldBSaleSource[] RecentSales);

public sealed partial class App01c2BPostingService
{
    // Read-only ordinary W3A lane. Neither the legacy D2 catalog nor the
    // isolated verifier is enabled by this endpoint.
    internal Task<W3BSaleWorkspace> GetW3BSaleWorkspace(ClaimsPrincipal user, Guid tripId,
        Guid? customerId, Guid? snapshotId, Guid? selectionId, Guid? outletId, CancellationToken ct)
    {
        if (!connections.UsesOwnerB01Warehouse || !connections.UsesB01CCommercial
            || !connections.UsesApp05Successor || !connections.UsesApp02d2
            || !connections.UsesApp02d3)
            throw new UnauthorizedAccessException("W3B requires the owned ordinary synthetic successor session.");

        return ReadD2(user, tripId, async (db, tx, tenant, actor) =>
        {
            string nonce = await db.QuerySingleAsync<string>(Sql(
                "SELECT Nonce FROM dbo.App00ScratchMarker", null, tx, ct));
            List<D2LineOption> lines = [];
            if (customerId.HasValue || snapshotId.HasValue || selectionId.HasValue || outletId.HasValue)
            {
                if (customerId is not Guid customer || snapshotId is not Guid snapshot
                    || selectionId is not Guid selection || customer == Guid.Empty
                    || snapshot == Guid.Empty || selection == Guid.Empty
                    || !await App02c1Service.HasB01E3W3AAddressProof(db, tx, tenant, actor,
                        tripId, customer, snapshot, selection, outletId, ct))
                    throw new UnauthorizedAccessException("Original writer trip address binding required.");

                var candidates = await ReadB01DWorkspaceLines(db, tx, tenant, tripId, ct);
                var prices = new Dictionary<Guid, App01a2CommandService.FieldBPrice?>();
                foreach (var line in candidates)
                {
                    if (!prices.TryGetValue(line.SkuId, out var price))
                    {
                        price = await App01a2CommandService.ReadB01CPrice(db, tx,
                            tenant, actor, customer, line.SkuId, ct);
                        prices.Add(line.SkuId, price);
                    }
                    if (price is not null)
                        lines.Add(line with { UnitPrice = price.UnitPrice });
                }
            }

            var history = (await db.QueryAsync<FieldBSaleSource>(Sql("""
                SELECT TOP (50) s.Id AS SourceId,c.CommandId,d.BaseQuantity AS Quantity,d.PayableAmount AS Payable
                FROM dbo.BusinessCommand c
                JOIN dbo.D2SaleCommandScope scope ON scope.TenantId=c.TenantId AND scope.CommandRowId=c.Id
                JOIN dbo.BusinessSource s ON s.TenantId=c.TenantId AND s.BusinessCommandId=c.Id
                JOIN dbo.SaleDelivery d ON d.TenantId=s.TenantId AND d.BusinessSourceId=s.Id
                    AND d.TripId=scope.TripId
                WHERE c.TenantId=@Tenant AND scope.TripId=@Trip
                    AND c.ActorId COLLATE Latin1_General_100_BIN2=@Actor
                    AND c.ProducerId COLLATE Latin1_General_100_BIN2=@Actor
                    AND c.Status='APPLIED' AND c.OutcomeCode=@Posted
                    AND c.PayloadHashVersion=@Version
                ORDER BY c.CompletedAtUtc DESC,c.Id DESC
                """, new { Tenant = tenant, Trip = tripId, Actor = actor,
                    Posted = W3APostedCode, Version = CommandPayloadHash.Version }, tx, ct))).ToArray();
            return new W3BSaleWorkspace(tenant, actor, nonce, tripId, snapshotId, lines.ToArray(), history);
        }, ct, b01d: true);
    }
}
