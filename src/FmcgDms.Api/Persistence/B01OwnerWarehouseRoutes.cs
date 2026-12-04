using System.Security.Claims;
using System.Text.Json.Serialization;
using Dapper;

namespace FmcgDms.Api.Persistence;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record B01OwnerQuotaInput(Guid CommandId, Guid TripId, Guid WarehouseId, Guid SkuId,
    [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] decimal Quantity);
internal sealed record B01OwnerPair(Guid WarehouseId, string WarehouseCode, Guid SkuId, string SkuCode);
internal sealed record B01OwnerCatalog(string TenantId, string ActorId, string SessionId,
    IReadOnlyList<C3TripView> Trips, IReadOnlyList<B01OwnerPair> Pairs);
internal sealed record B01OwnerRight(C3RightView Right, string Opening,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal EligibleHeld);

internal static class B01OwnerWarehouseRoutes
{
    internal static void Map(WebApplication app)
    {
        var routes = app.MapGroup("/api/synthetic/app03/b-lot-warehouse")
            .RequireAuthorization("SyntheticWarehouse");
        routes.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        routes.MapGet("/catalog", (ClaimsPrincipal user, App01a2CommandService service, CancellationToken ct) =>
            service.OwnerB01Catalog(user, ct));
        routes.MapGet("/trips/{trip:guid}/rights", (Guid trip, ClaimsPrincipal user, App01a2CommandService service,
            CancellationToken ct) => service.OwnerB01Rights(user, trip, ct));
        routes.MapPost("/quota", async (B01OwnerQuotaInput input, ClaimsPrincipal user, App01a2CommandService service,
            CancellationToken ct) => App02c2Routes.Response(await service.GrantOwnerB01Quota(user, input, ct)));
        routes.MapPost("/open", async (B01BOpenVehicleInput input, ClaimsPrincipal user, App01a2CommandService service,
            CancellationToken ct) => App02c2Routes.Response(await service.OpenB01BVehicle(user, input, ct, owner: true)));
        routes.MapPost("/load", async (C3LoadInput input, ClaimsPrincipal user, App01a2CommandService service,
            CancellationToken ct) => App02c2Routes.Response(await service.LoadB01B(user, input, ct, owner: true)));
        routes.MapGet("/trips/{trip:guid}/grants/{id:guid}", async (Guid trip, Guid id, ClaimsPrincipal user,
            App01a2CommandService service, CancellationToken ct) =>
            await service.OwnerB01Outcome(user, trip, id, true, ct) is { } outcome
                ? Results.Ok(outcome) : Results.NotFound());
        routes.MapGet("/trips/{trip:guid}/commands/{id:guid}", async (Guid trip, Guid id, ClaimsPrincipal user,
            App01a2CommandService service, CancellationToken ct) =>
            await service.OwnerB01Outcome(user, trip, id, false, ct) is { } outcome
                ? Results.Ok(outcome) : Results.NotFound());
    }
}

public sealed partial class App01a2CommandService
{
    // Same D1/C2 command identities, immutable lot kind hash, and business
    // transaction owners. The HTTP input cannot choose producer or source.
    internal Task<BusinessCommandOutcome> GrantOwnerB01Quota(ClaimsPrincipal user,
        B01OwnerQuotaInput input, CancellationToken ct)
    {
        RequireB01BWarehouseProfile(owner: true);
        if (input.TripId == Guid.Empty)
            return Task.FromResult(BusinessCommandOutcome.Rejected("INVALID_REFERENCE"));
        var key = C2Key(user, input.CommandId);
        return GrantQuota(user, new GrantBQuotaCommand(D1Producer(user), key.CommandId, key.SourceNumber,
            input.TripId, input.WarehouseId, input.SkuId, input.Quantity), d1: true, ct, b01b: true);
    }

    internal Task<BusinessCommandOutcome?> OwnerB01Outcome(ClaimsPrincipal user, Guid trip, Guid id,
        bool grant, CancellationToken ct)
    {
        RequireB01BWarehouseProfile(owner: true);
        return grant ? D1GrantOutcome(user, trip, id.ToString("N"), ct) : OutcomeD1Load(user, trip, id, ct);
    }

    internal Task<B01OwnerCatalog> OwnerB01Catalog(ClaimsPrincipal user, CancellationToken ct)
    {
        RequireB01BWarehouseProfile(owner: true);
        return ReadC3(user, null, async (db, tx, tenant, actor) =>
        {
            var session = await db.QuerySingleAsync<string>(Sql("SELECT Nonce FROM dbo.App00ScratchMarker;", null, tx, ct));
            var trips = (await db.QueryAsync<C3TripView>(Sql($"""
                SELECT t.Id,t.Code FROM dbo.Trip t
                JOIN dbo.C3TripWriter w ON w.TenantId=t.TenantId AND w.TripId=t.Id AND w.ActorId=@Actor
                JOIN dbo.StockLocation v ON v.TenantId=t.TenantId AND v.Id=t.VehicleLocationId AND v.Kind='VEHICLE' AND v.IsActive=1
                WHERE t.TenantId=@Tenant AND t.Status='PREPARED' AND t.BusinessDate={App03FieldB.BusinessDate}
                    AND EXISTS(SELECT 1 FROM dbo.D3CashierTrip d WHERE d.TenantId=t.TenantId AND d.TripId=t.Id)
                    AND NOT EXISTS(SELECT 1 FROM dbo.TripManifest m WHERE m.TenantId=t.TenantId AND m.TripId=t.Id AND m.IsC3=0)
                    AND NOT EXISTS(SELECT 1 FROM dbo.D3TripUnload u WHERE u.TenantId=t.TenantId AND u.TripId=t.Id)
                ORDER BY t.Code,t.Id
                """, new { Tenant = tenant, Actor = actor }, tx, ct))).ToArray();
            var pairs = (await db.QueryAsync<B01OwnerPair>(Sql($"""
                SELECT r.LocationId AS WarehouseId,w.Code AS WarehouseCode,k.Id AS SkuId,k.Code AS SkuCode
                FROM ({App03SalesReadinessSql.CommittedStockPairs}) r
                JOIN dbo.StockLocation w ON w.TenantId=r.TenantId AND w.Id=r.LocationId
                JOIN dbo.Sku k ON k.TenantId=r.TenantId AND k.Id=r.SkuId
                WHERE r.TenantId=@Tenant AND k.BaseUom COLLATE Latin1_General_100_BIN2='EA'
                    AND {App03FieldB.NonGiftSku}
                    AND EXISTS(SELECT 1 FROM dbo.F03Unit u WHERE u.TenantId=k.TenantId AND u.SkuId=k.Id
                        AND u.UomCode='EA' AND u.Factor=1 AND u.Step=1)
                    AND (SELECT COUNT(*) FROM dbo.F03Unit u WHERE u.TenantId=k.TenantId AND u.SkuId=k.Id)=1
                ORDER BY w.Code,k.Code
                """, new { Tenant = tenant }, tx, ct))).ToArray();
            return new B01OwnerCatalog(tenant, actor, session, trips, pairs);
        }, ct);
    }

    internal Task<B01OwnerRight[]> OwnerB01Rights(ClaimsPrincipal user, Guid tripId, CancellationToken ct)
    {
        RequireB01BWarehouseProfile(owner: true);
        return ReadC3<B01OwnerRight[]>(user, tripId, async (db, tx, tenant, _) =>
        {
            var trip = await FindTrip(db, tx, tenant, tripId, ct);
            if (!IsPreparedTrip(trip) || await HasLegacyManifest(db, tx, tenant, tripId, ct)) return [];
            var result = new List<B01OwnerRight>();
            foreach (var right in await EligibleD1Rights(db, tx, tenant, tripId, null, true, true, ct, b01b: true))
            {
                if (!await B01BWarehouseCompatible(db, tx, tenant, tripId, right.WarehouseId, ct, requireD3: true)
                    || await B01BLotExit.ReadPlan(db, tx, tenant, right.WarehouseId, right.SkuId,
                        right.Id, right.Granted, right.Loaded, true, ct) is null)
                    continue;
                var state = await B01BVehicleOpening.State(db, tx, tenant, trip!.VehicleLocationId!.Value, right.SkuId, ct);
                var lots = (await ReadHeldLots(db, tx, tenant, [right.Id], ct)).ToArray();
                result.Add(new(right with { Lots = lots.Select(l => l.ToView()).ToArray() },
                    state, lots.Sum(l => l.Quantity)));
            }
            return result.ToArray();
        }, ct);
    }
}
