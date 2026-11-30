using System.Security.Claims;
using Dapper;
using static FmcgDms.Api.Persistence.C1Validation;

namespace FmcgDms.Api.Persistence;

public sealed record App03Warehouse(Guid Id, string Code, bool IsActive, string Version, bool CanEdit);
public sealed record App03WarehouseSave(Guid CommandId, Guid? Id, string? Version, string? Code) : IC1Command;

internal sealed partial class App02c1Service
{
    private const string WarehouseSaveKind = "WAREHOUSE_SAVE";
    private const string WarehouseColumns = """
        l.Id,l.Code,l.IsActive,CONVERT(varchar(16),CONVERT(binary(8),l.RowVersion),2) AS Version,
        CAST(CASE WHEN l.IsActive=0 AND EXISTS (
            SELECT 1 FROM dbo.C1Command c WHERE c.TenantId=l.TenantId
                AND c.Kind='WAREHOUSE_SAVE' AND c.HttpStatus=200 AND c.ResultId=l.Id
        ) AND NOT EXISTS (SELECT 1 FROM dbo.App03ReceiptReadiness r WHERE r.TenantId=l.TenantId AND r.LocationId=l.Id)
        THEN 1 ELSE 0 END AS bit) AS CanEdit
        """;

    public Task<IReadOnlyList<App03Warehouse>> Warehouses(ClaimsPrincipal principal, CancellationToken ct) =>
        InSession<IReadOnlyList<App03Warehouse>>(principal, async s =>
            (await s.Db.QueryAsync<App03Warehouse>(s.Sql($"""
                SELECT {WarehouseColumns} FROM dbo.StockLocation l
                WHERE l.TenantId=@Tenant AND l.Kind='WAREHOUSE' ORDER BY l.Code,l.Id
                """, new { s.Tenant }))).AsList(), ct, role: "warehouse");

    public Task<C1Outcome?> WarehouseOutcome(ClaimsPrincipal principal, Guid commandId, CancellationToken ct) =>
        InSession(principal, async s => await s.Outcome(commandId) is { Kind: WarehouseSaveKind } old
            ? old.ToOutcome() : null, ct, role: "warehouse");

    public Task<C1Outcome> SaveWarehouse(ClaimsPrincipal principal, App03WarehouseSave input, CancellationToken ct) =>
        Run(principal, input, WarehouseSaveKind, async s =>
        {
            string? code = Text(input.Code, 32)?.ToUpperInvariant();
            if (code is null || !CustomerCode().IsMatch(code) || !ValidEdit(input.Id, input.Version))
                return Reject(400, "WAREHOUSE_FIELDS_INVALID");

            Guid id = input.Id ?? Guid.NewGuid();
            var args = new { s.Tenant, Id = id, Code = code };
            if (input.Id.HasValue)
            {
                var current = await s.Db.QuerySingleOrDefaultAsync<App03Warehouse>(s.Sql($"""
                    SELECT {WarehouseColumns} FROM dbo.StockLocation l WITH (UPDLOCK,HOLDLOCK)
                    WHERE l.TenantId=@Tenant AND l.Id=@Id AND l.Kind='WAREHOUSE'
                    """, args));
                if (current is null) return Reject(404, "WAREHOUSE_NOT_FOUND");
                if (!current.CanEdit) return Reject(409, "WAREHOUSE_READ_ONLY");
                if (!string.Equals(current.Version, input.Version, StringComparison.OrdinalIgnoreCase))
                    return Reject(409, "STALE_VERSION");
            }

            // The existing uniqueness constraint spans all location kinds, not only warehouses.
            if (await s.Db.ExecuteScalarAsync<int>(s.Sql("""
                SELECT COUNT(*) FROM dbo.StockLocation WITH (UPDLOCK,HOLDLOCK)
                WHERE TenantId=@Tenant AND Code=@Code AND Id<>@Id
                """, args)) != 0)
                return Reject(409, "WAREHOUSE_CODE_IN_USE");

            // Only create inactive, unstocked masters. Never rename operational/legacy
            // locations or change kind, activation, stock, rights or ledger here.
            string sql = input.Id.HasValue
                ? "UPDATE dbo.StockLocation SET Code=@Code WHERE TenantId=@Tenant AND Id=@Id AND Kind='WAREHOUSE' AND IsActive=0"
                : "INSERT dbo.StockLocation(Id,TenantId,Code,Kind,IsActive) VALUES(@Id,@Tenant,@Code,'WAREHOUSE',0)";
            return Applied(id, () => s.Db.ExecuteAsync(s.Sql(sql, args)));
        }, ct, role: "warehouse");
}

internal static class App03WarehouseRoutes
{
    internal static void Map(RouteGroupBuilder app03)
    {
        var routes = app03.MapGroup("/warehouses").RequireAuthorization("SyntheticWarehouse");
        routes.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        routes.MapGet("", async (ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            Results.Ok(await service.Warehouses(user, ct)));
        routes.MapPost("/save", async (App03WarehouseSave input, ClaimsPrincipal user,
            App02c1Service service, CancellationToken ct) =>
        {
            var result = await service.SaveWarehouse(user, input, ct);
            return Results.Json(result, statusCode: result.HttpStatus);
        });
        routes.MapGet("/commands/{id:guid}", async (Guid id, ClaimsPrincipal user,
            App02c1Service service, CancellationToken ct) =>
            await service.WarehouseOutcome(user, id, ct) is { } result ? Results.Ok(result) : Results.NotFound());
    }
}
