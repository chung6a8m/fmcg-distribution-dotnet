using System.Security.Claims;
using Dapper;

namespace FmcgDms.Api.Persistence;

// Ordinary W2 only records durable PENDING cash proposals. Independent checker
// delegation is not an approved business rule and is deliberately not admitted.
internal sealed record B01OrdinaryCashBinding(Guid AddressCommandId, Guid ShipToSnapshotId,
    Guid CustomerId, string CustomerLabel, Guid SelectionId, Guid? OutletId, string AddressLabel);
internal sealed record B01OrdinaryCashProposal(Guid CommandId, Guid TripId,
    Guid CustomerId, Guid SelectionId, Guid ShipToSnapshotId, Guid? OutletId,
    decimal Amount, string Currency, string VerificationStatus, string EvidenceRef);
internal sealed record B01OrdinaryCashCatalog(string TenantId, string ActorId, string SessionId,
    Guid TripId, string CheckerAuthority, B01OrdinaryCashBinding[] Bound,
    B01OrdinaryCashProposal[] Proposals);

internal static class B01OrdinaryCashRoutes
{
    internal const string Prefix = "/api/synthetic/app03/b-cash";
    internal const string CheckerAuthority = "OWNER_DECISION_REQUIRED";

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
            service.B01OrdinaryCashCatalog(user, tripId, ct));
        routes.MapPost("/proposals", async (B01E3CashInput input, ClaimsPrincipal user,
            App02c1Service service, CancellationToken ct) =>
        {
            var result = await service.ProposeB01E3Cash(user, input, ct);
            return Results.Json(result, statusCode: result.HttpStatus);
        });
        routes.MapGet("/trips/{tripId:guid}/commands/{commandId:guid}", async (
            Guid tripId, Guid commandId, ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            await service.B01OrdinaryCashOutcome(user, tripId, commandId, ct) is { } outcome
                ? Results.Ok(outcome) : Results.NotFound());

        // W3A is a new atomic sale+writer-count command, NOT a W2 PENDING
        // approval and NOT an independent pre-sale cash checker.
        routes.MapGet("/trips/{tripId:guid}/sale-workspace", (Guid tripId, Guid? customerId,
            Guid? snapshotId, Guid? selectionId, Guid? outletId, ClaimsPrincipal user,
            App01c2BPostingService service, CancellationToken ct) =>
            service.GetW3BSaleWorkspace(user, tripId, customerId, snapshotId, selectionId, outletId, ct));
        routes.MapPost("/sales", async (B01E3AtomicSaleInput input, ClaimsPrincipal user,
            App01c2BPostingService service, CancellationToken ct) =>
        {
            var outcome = await service.PostB01E3AtomicCashSale(user, input, ct);
            return outcome.Status == "CONFLICT" ? Results.Conflict(outcome) : Results.Ok(outcome);
        });
        routes.MapGet("/sales/{tripId:guid}/{producerId}/{commandId}", async (
            Guid tripId, string producerId, string commandId, ClaimsPrincipal user,
            App01c2BPostingService service, CancellationToken ct) =>
            await service.GetB01E3AtomicCashOutcome(user, tripId, producerId, commandId, ct) is { } outcome
                ? Results.Ok(outcome) : Results.NotFound());

        // No /verify, /approve or /checker: the isolated pre-sale cash verifier
        // and cashier AP-06 acceptance remain separate, restricted flows.
    }
}

internal sealed partial class App02c1Service
{
    private sealed record B01OrdinaryCashBindingRow(Guid AddressCommandId,
        Guid ShipToSnapshotId, Guid CustomerId, string CustomerLabel, Guid SelectionId,
        Guid? OutletId);

    internal Task<B01OrdinaryCashCatalog> B01OrdinaryCashCatalog(
        ClaimsPrincipal principal, Guid tripId, CancellationToken ct)
    {
        RequireOrdinaryBAddressProfile();
        return InSession<B01OrdinaryCashCatalog>(principal, async s =>
        {
            await RequireWriter(s, tripId);
            if (!await CurrentTrip(s, tripId))
                throw new UnauthorizedAccessException("Current writer-assigned trip required.");

            string nonce = await s.Db.QuerySingleAsync<string>(
                s.Sql("SELECT Nonce FROM dbo.App00ScratchMarker", null));
            var rows = (await s.Db.QueryAsync<B01OrdinaryCashBindingRow>(s.Sql("""
                SELECT cmd.CommandId AS AddressCommandId,b.ShipToSnapshotId,b.CustomerId,
                    CAST(c.Code+N' · '+c.Name AS nvarchar(300)) AS CustomerLabel,
                    b.SelectionId,a.OutletId
                FROM dbo.D2ShipToBinding b WITH(HOLDLOCK)
                JOIN dbo.C1ShipToSelection a WITH(HOLDLOCK) ON a.TenantId=b.TenantId
                    AND a.Id=b.SelectionId AND a.CustomerId=b.CustomerId
                JOIN dbo.Customer c WITH(HOLDLOCK) ON c.TenantId=b.TenantId
                    AND c.Id=b.CustomerId AND c.IsActive=1
                JOIN dbo.C1Command cmd WITH(HOLDLOCK) ON cmd.TenantId=b.TenantId
                    AND cmd.ActorId=a.ActorId AND cmd.ResultId=b.ShipToSnapshotId
                    AND cmd.Kind='B01E3_ADDRESS_BIND' AND cmd.Code='APPLIED'
                    AND cmd.HttpStatus=200 AND cmd.HashVersion=1
                WHERE b.TenantId=@Tenant AND a.ActorId COLLATE Latin1_General_100_BIN2=@Actor
                ORDER BY cmd.CommandId
                """, new { s.Tenant, s.Actor }))).ToArray();
            var bound = new List<B01OrdinaryCashBinding>();
            foreach (var row in rows)
            {
                var proof = await BoundAddress(s, tripId, row.ShipToSnapshotId);
                if (proof is null || proof.ActorId != s.Actor || proof.CommandId != row.AddressCommandId
                    || proof.CustomerId != row.CustomerId || proof.SelectionId != row.SelectionId
                    || proof.OutletId != row.OutletId)
                    continue;
                bound.Add(new(row.AddressCommandId, row.ShipToSnapshotId,
                    row.CustomerId, row.CustomerLabel, row.SelectionId, row.OutletId,
                    proof.DisplayName + " · " + proof.Address));
            }

            var ids = (await s.Db.QueryAsync<Guid>(s.Sql("""
                SELECT CommandId FROM dbo.C1Command WITH(HOLDLOCK)
                WHERE TenantId=@Tenant AND ActorId COLLATE Latin1_General_100_BIN2=@Actor
                    AND Kind='B01E3_CASH_PROPOSE' AND Code='APPLIED' AND HttpStatus=200
                    AND HashVersion=1 AND CommandId=ResultId
                ORDER BY CommandId
                """, new { s.Tenant, s.Actor }))).ToArray();
            var proposals = new List<B01OrdinaryCashProposal>();
            foreach (var id in ids)
            {
                var cash = await CashSource(s, id);
                if (cash is null || cash.ActorId != s.Actor || cash.TripId != tripId
                    || !bound.Any(b => b.ShipToSnapshotId == cash.ShipToSnapshotId
                        && b.CustomerId == cash.CustomerId && b.SelectionId == cash.SelectionId
                        && b.OutletId == cash.OutletId))
                    continue;
                proposals.Add(new(id, cash.TripId, cash.CustomerId, cash.SelectionId,
                    cash.ShipToSnapshotId, cash.OutletId, cash.VerifiedAmount,
                    "VND", cash.VerificationStatus, B01E3CashRef(id)));
            }
            return new(s.Tenant, s.Actor, nonce, tripId,
                B01OrdinaryCashRoutes.CheckerAuthority, bound.ToArray(), proposals.ToArray());
        }, ct);
    }

    internal Task<C1Outcome?> B01OrdinaryCashOutcome(
        ClaimsPrincipal principal, Guid tripId, Guid commandId, CancellationToken ct)
    {
        RequireOrdinaryBAddressProfile();
        return InSession<C1Outcome?>(principal, async s =>
        {
            await RequireWriter(s, tripId);
            var original = await s.Outcome(commandId);
            if (original is not { Kind: CashKind, HttpStatus: 200, Id: Guid proposal }
                || proposal != commandId)
                return null;
            var cash = await CashSource(s, proposal);
            if (cash is null || cash.ActorId != s.Actor || cash.TripId != tripId
                || cash.CommandId != commandId)
                return null;
            // Read-only lookup, never a verification or business-posting grant.
            return original.ToOutcome();
        }, ct);
    }
}
