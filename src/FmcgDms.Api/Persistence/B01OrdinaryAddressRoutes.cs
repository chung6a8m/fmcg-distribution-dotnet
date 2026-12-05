using System.Security.Claims;
using Dapper;

namespace FmcgDms.Api.Persistence;

// Ordinary W1 is admitted only inside the existing nonce-qualified APP-03
// successor session. The isolated B01E3 cash/sale routes are NOT registered.
internal sealed record B01OrdinaryAddressOption(Guid CustomerId, string CustomerLabel,
    Guid SelectionId, Guid? OutletId, string AddressLabel, string Origin, int? RegisteredRevision);
internal sealed record B01OrdinaryBoundAddress(Guid CommandId, Guid ShipToSnapshotId,
    Guid CustomerId, string CustomerLabel, Guid SelectionId, string AddressLabel);
internal sealed record B01OrdinaryAddressCatalog(string TenantId, string ActorId, string SessionId,
    Guid TripId, B01OrdinaryAddressOption[] Available, B01OrdinaryBoundAddress[] Bound);

internal static class B01OrdinaryAddressRoutes
{
    internal const string Prefix = "/api/synthetic/app03/b-address";

    internal static void Map(WebApplication app)
    {
        var routes = app.MapGroup(Prefix).RequireAuthorization("SyntheticSales");
        routes.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        routes.MapGet("/trips", (ClaimsPrincipal user, App01c2BPostingService service, CancellationToken ct) =>
            service.ListD2Trips(user, ct));
        routes.MapGet("/trips/{tripId:guid}", (Guid tripId, ClaimsPrincipal user,
            App02c1Service service, CancellationToken ct) =>
            service.B01OrdinaryAddressCatalog(user, tripId, ct));
        routes.MapPost("/bind", async (B01E3AddressInput input, ClaimsPrincipal user,
            App02c1Service service, CancellationToken ct) =>
        {
            var result = await service.BindB01E3Address(user, input, ct);
            return Results.Json(result, statusCode: result.HttpStatus);
        });
        routes.MapGet("/trips/{tripId:guid}/commands/{commandId:guid}", async (
            Guid tripId, Guid commandId, ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            await service.B01OrdinaryAddressOutcome(user, tripId, commandId, ct) is { } outcome
                ? Results.Ok(outcome) : Results.NotFound());
    }
}

internal sealed partial class App02c1Service
{
    private sealed record B01OrdinaryOptionRow(Guid CustomerId, string CustomerLabel,
        Guid SelectionId, Guid? OutletId, Guid? RegisteredId, int? RegisteredRevision,
        string Payload, byte[] PayloadHash, byte ValidatorVersion);
    private sealed record B01OrdinaryBoundRow(Guid CommandId, Guid ShipToSnapshotId,
        Guid CustomerId, string CustomerLabel, Guid SelectionId);

    private void RequireOrdinaryBAddressProfile()
    {
        if (!connections.UsesOwnerB01Warehouse)
            throw new UnauthorizedAccessException("Ordinary B address qualification is disabled.");
    }

    // Only live actor-created C1 selections. Registered revisions and payloads
    // are independently checked before the UI is allowed to offer a selection.
    internal Task<B01OrdinaryAddressCatalog> B01OrdinaryAddressCatalog(
        ClaimsPrincipal principal, Guid tripId, CancellationToken ct)
    {
        RequireOrdinaryBAddressProfile();
        return InSession(principal, async s =>
        {
            await RequireWriter(s, tripId);
            if (!await CurrentTrip(s, tripId))
                throw new UnauthorizedAccessException("Current assigned trip required.");

            string nonce = await s.Db.QuerySingleAsync<string>(s.Sql(
                "SELECT Nonce FROM dbo.App00ScratchMarker", null));
            var candidates = (await s.Db.QueryAsync<B01OrdinaryOptionRow>(s.Sql("""
                SELECT a.CustomerId,CAST(c.Code+N' · '+c.Name AS nvarchar(300)) AS CustomerLabel,
                    a.Id AS SelectionId,a.OutletId,a.RegisteredId,a.RegisteredRevision,
                    a.Payload,a.PayloadHash,a.ValidatorVersion
                FROM dbo.C1ShipToSelection a WITH(HOLDLOCK)
                JOIN dbo.Customer c WITH(HOLDLOCK) ON c.TenantId=a.TenantId
                    AND c.Id=a.CustomerId AND c.IsActive=1
                JOIN dbo.C1Command cmd WITH(HOLDLOCK) ON cmd.TenantId=a.TenantId
                    AND cmd.ActorId=a.ActorId AND cmd.CommandId=a.CommandId
                    AND cmd.ResultId=a.Id AND cmd.Kind='SHIP_TO_SELECT'
                    AND cmd.Code='APPLIED' AND cmd.HttpStatus=200 AND cmd.HashVersion=1
                WHERE a.TenantId=@Tenant AND a.ActorId COLLATE Latin1_General_100_BIN2=@Actor
                    AND NOT EXISTS(SELECT 1 FROM dbo.D2ShipToBinding b WITH(HOLDLOCK)
                        WHERE b.TenantId=a.TenantId AND b.SelectionId=a.Id)
                ORDER BY c.Code,a.Id
                """, new { s.Tenant, s.Actor }))).ToArray();
            var available = new List<B01OrdinaryAddressOption>();
            foreach (var row in candidates)
            {
                var address = CanonicalAddress(row.Payload, row.PayloadHash, row.ValidatorVersion);
                if (address is null || !await s.OutletMatches(row.CustomerId, row.OutletId)) continue;
                if (row.RegisteredId is Guid registered)
                {
                    var current = await s.CurrentAddress(row.CustomerId, registered);
                    if (current is null || current.Revision != row.RegisteredRevision
                        || current.OutletId != row.OutletId) continue;
                }
                available.Add(new(row.CustomerId, row.CustomerLabel, row.SelectionId, row.OutletId,
                    address.Recipient + " · " + SnapshotAddress(address),
                    row.RegisteredId is null ? "DIRECT" : "REGISTERED", row.RegisteredRevision));
            }
            var historical = (await s.Db.QueryAsync<B01OrdinaryBoundRow>(s.Sql("""
                SELECT cmd.CommandId,b.ShipToSnapshotId,b.CustomerId,
                    CAST(c.Code+N' · '+c.Name AS nvarchar(300)) AS CustomerLabel,b.SelectionId
                FROM dbo.D2ShipToBinding b WITH(HOLDLOCK)
                JOIN dbo.Customer c ON c.TenantId=b.TenantId AND c.Id=b.CustomerId
                JOIN dbo.C1ShipToSelection a ON a.TenantId=b.TenantId
                    AND a.CustomerId=b.CustomerId AND a.Id=b.SelectionId
                JOIN dbo.C1Command cmd ON cmd.TenantId=b.TenantId
                    AND cmd.ActorId=a.ActorId AND cmd.ResultId=b.ShipToSnapshotId
                    AND cmd.Kind='B01E3_ADDRESS_BIND' AND cmd.Code='APPLIED'
                    AND cmd.HttpStatus=200 AND cmd.HashVersion=1
                WHERE b.TenantId=@Tenant AND cmd.ActorId COLLATE Latin1_General_100_BIN2=@Actor
                ORDER BY cmd.CommandId
                """, new { s.Tenant, s.Actor }))).ToArray();
            var bound = new List<B01OrdinaryBoundAddress>();
            foreach (var row in historical)
            {
                // D2's schema predates W1. The immutable original C1Command
                // hash binds the snapshot to this exact trip and actor.
                var proof = await BoundAddress(s, tripId, row.ShipToSnapshotId);
                if (proof is null || proof.CommandId != row.CommandId || proof.ActorId != s.Actor) continue;
                bound.Add(new(row.CommandId, row.ShipToSnapshotId, row.CustomerId,
                    row.CustomerLabel, row.SelectionId, proof.DisplayName + " · " + proof.Address));
            }
            return new B01OrdinaryAddressCatalog(s.Tenant, s.Actor, nonce, tripId,
                available.ToArray(), bound.ToArray());
        }, ct);
    }

    internal Task<C1Outcome?> B01OrdinaryAddressOutcome(
        ClaimsPrincipal principal, Guid tripId, Guid commandId, CancellationToken ct)
    {
        RequireOrdinaryBAddressProfile();
        return InSession<C1Outcome?>(principal, async s =>
        {
            await RequireWriter(s, tripId);
            var old = await s.Outcome(commandId);
            if (old is not { Kind: BindKind, HttpStatus: 200, Id: Guid snapshot }) return null;
            var proof = await BoundAddress(s, tripId, snapshot);
            return proof is not null && proof.ActorId == s.Actor && proof.CommandId == commandId
                ? old.ToOutcome() : null;
        }, ct);
    }
}
