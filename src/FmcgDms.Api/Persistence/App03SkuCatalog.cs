using System.Security.Claims;
using Dapper;
using static FmcgDms.Api.Persistence.C1Validation;

namespace FmcgDms.Api.Persistence;

public sealed record App03Sku(Guid Id, string Code, string Name, string BaseUom, bool IsActive);
public sealed record App03SkuCreate(Guid CommandId, string? Code, string? Name, string? BaseUom) : IC1Command;

internal sealed partial class App02c1Service
{
    private const string SkuCreateKind = "SKU_CREATE";

    public Task<IReadOnlyList<App03Sku>> Skus(ClaimsPrincipal principal, CancellationToken ct) =>
        InSession<IReadOnlyList<App03Sku>>(principal, async s =>
            (await s.Db.QueryAsync<App03Sku>(s.Sql("""
                SELECT Id,Code,Name,BaseUom,IsActive
                FROM dbo.Sku WHERE TenantId=@Tenant ORDER BY Code,Id
                """, new { s.Tenant }))).AsList(), ct);

    public Task<C1Outcome?> SkuOutcome(ClaimsPrincipal principal, Guid commandId, CancellationToken ct) =>
        InSession(principal, async s => await s.Outcome(commandId) is { Kind: SkuCreateKind } old
            ? old.ToOutcome() : null, ct);

    public Task<C1Outcome> CreateSku(ClaimsPrincipal principal, App03SkuCreate input, CancellationToken ct) =>
        Run(principal, input, SkuCreateKind, async s =>
        {
            string? code = Text(input.Code, 32)?.ToUpperInvariant();
            string? name = Text(input.Name, 256);
            string? baseUom = Text(input.BaseUom, 24);
            if (code is null || !CustomerCode().IsMatch(code) || name is null || baseUom is null)
                return Reject(400, "SKU_FIELDS_INVALID");

            if (await s.Db.ExecuteScalarAsync<int>(s.Sql("""
                SELECT COUNT(*) FROM dbo.Sku WITH (UPDLOCK,HOLDLOCK)
                WHERE TenantId=@Tenant AND Code=@Code
                """, new { s.Tenant, Code = code })) != 0)
                return Reject(409, "SKU_CODE_IN_USE");

            Guid id = Guid.NewGuid();
            // A catalog entry is not authorization to sell. Activation, price,
            // unit conversion, opening stock and lot rules are separate work.
            return Applied(id, () => s.Db.ExecuteAsync(s.Sql("""
                INSERT dbo.Sku(Id,TenantId,Code,Name,BaseUom,IsActive)
                VALUES(@Id,@Tenant,@Code,@Name,@BaseUom,0)
                """, new { Id = id, s.Tenant, Code = code, Name = name, BaseUom = baseUom })));
        }, ct);
}

internal static class App03SkuRoutes
{
    internal static void Map(RouteGroupBuilder app03)
    {
        var routes = app03.MapGroup("/skus").RequireAuthorization("SyntheticSales");
        routes.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        routes.MapGet("", async (ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            Results.Ok(await service.Skus(user, ct)));
        routes.MapPost("/create", async (App03SkuCreate input, ClaimsPrincipal user,
            App02c1Service service, CancellationToken ct) =>
        {
            var result = await service.CreateSku(user, input, ct);
            return Results.Json(result, statusCode: result.HttpStatus);
        });
        routes.MapGet("/commands/{id:guid}", async (Guid id, ClaimsPrincipal user,
            App02c1Service service, CancellationToken ct) =>
            await service.SkuOutcome(user, id, ct) is { } result ? Results.Ok(result) : Results.NotFound());
    }
}
