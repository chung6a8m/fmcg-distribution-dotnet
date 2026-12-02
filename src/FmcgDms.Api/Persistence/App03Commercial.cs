using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;

namespace FmcgDms.Api.Persistence;

public sealed record App03CommercialQuoteInput(Guid SkuId, string? UnitPrice, string? TaxRate);
public sealed record App03CommercialProposalInput(Guid CommandId, Guid CustomerId, int? ExpectedVersion,
    DateTimeOffset? EffectiveFromUtc, DateTimeOffset? EffectiveUntilUtc, string? TaxMode, string? OrderDiscount,
    int? TermsDays, string? CreditCap, App03CommercialQuoteInput[]? Quotes, bool Confirmed) : IC1Command;
public sealed record App03CommercialApproveInput(Guid CommandId, Guid ProposalId, string? ProposalHash, bool Confirmed) : IC1Command;
public sealed record App03CommercialCustomer(Guid Id, string Code, string Name, int Version);
public sealed record App03CommercialSku(Guid Id, string Code, string Name, string BaseUom);
public sealed record App03CommercialProposalView(Guid Id, string Maker, string Hash, DateTime ProposedAtUtc,
    App03CommercialProposalInput Input, Guid? PlanId, string? Checker, DateTime? ApprovedAtUtc);
public sealed record App03CommercialCatalog(DateTime AsOf, IReadOnlyList<App03CommercialCustomer> Customers,
    IReadOnlyList<App03CommercialSku> Skus, IReadOnlyList<App03CommercialProposalView> Proposals);

public static class App03CommercialRules
{
    public const string CheckerRole = "commercial_checker";
    public const string CheckerActor = "app03-commercial-checker";
    public sealed record Quote(Guid SkuId, decimal UnitPrice, decimal TaxRate);
    public sealed record Values(DateTime From, DateTime Until, string TaxMode, long Discount,
        int TermsDays, decimal CreditCap, Quote[] Quotes);

    public static bool Independent(string maker, string checker) =>
        !string.Equals(maker.Trim(), checker.Trim(), StringComparison.OrdinalIgnoreCase);

    // The wire carries decimal strings to preserve the SQL precision in JS.
    private static bool Number(string? raw, int scale, decimal maximum, out decimal value)
    {
        value = 0;
        if (raw is null || raw.Length > 24 ||
            !Regex.IsMatch(raw, scale == 0 ? @"\A[0-9]+\z" : $@"\A[0-9]+(?:\.[0-9]{{1,{scale}}})?\z"))
            return false;
        return decimal.TryParse(raw, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value)
            && value >= 0 && value <= maximum;
    }

    public static Values? ParseB(App03CommercialProposalInput input)
    {
        var values = Parse(input);
        return values is { TaxMode: "EXCLUSIVE", Discount: 0, TermsDays: 0, CreditCap: 0 }
            && values.Quotes.All(q => q.UnitPrice > 0 && q.UnitPrice == decimal.Truncate(q.UnitPrice) && q.TaxRate == 0)
            ? values : null;
    }

    public static Values? Parse(App03CommercialProposalInput input)
    {
        const decimal max = 999999999999999.9999m;
        if (!input.Confirmed || input.CustomerId == Guid.Empty || input.ExpectedVersion is not (>= 0 and < int.MaxValue)
            || input.EffectiveFromUtc is not DateTimeOffset from || from.Offset != TimeSpan.Zero
            || input.EffectiveUntilUtc is not DateTimeOffset until || until.Offset != TimeSpan.Zero
            || from >= until || input.TaxMode is not ("EXCLUSIVE" or "INCLUSIVE")
            || input.TermsDays is not (>= 0 and <= 365)
            || !Number(input.OrderDiscount, 0, 999999999999999m, out var discount)
            || !Number(input.CreditCap, 4, max, out var cap)
            || input.Quotes is not { Length: > 0 and <= 24 } quotes)
            return null;
        List<Quote> result = [];
        foreach (var q in quotes)
        {
            if (q is null || q.SkuId == Guid.Empty || result.Any(x => x.SkuId == q.SkuId)
                || !Number(q.UnitPrice, 4, max, out var price) || !Number(q.TaxRate, 6, 1, out var rate))
                return null;
            result.Add(new(q.SkuId, price, rate));
        }
        return new(from.UtcDateTime, until.UtcDateTime, input.TaxMode, (long)discount,
            input.TermsDays.Value, cap, result.ToArray());
    }
}

internal sealed partial class App02c1Service
{
    private const string CommercialProposalKind = "A_COMMERCIAL_PROPOSE";
    private const string CommercialApprovalKind = "A_COMMERCIAL_APPROVE";
    private const string BCommercialProposalKind = "B_COMMERCIAL_PROPOSE";
    private const string BCommercialApprovalKind = "B_COMMERCIAL_APPROVE";
    private static string ProposalKind(bool b) => b ? BCommercialProposalKind : CommercialProposalKind;
    private static string ApprovalKind(bool b) => b ? BCommercialApprovalKind : CommercialApprovalKind;
    private const string CommercialZone = "Asia/Ho_Chi_Minh";
    private sealed record CommercialProposalRow(Guid Id, string Maker, string Payload, DateTime ProposedAtUtc,
        Guid CustomerId, int ExpectedVersion, Guid? PlanId, string? Checker, DateTime? ApprovedAtUtc);
    private sealed record CommercialVersion(int Version, DateTime? LatestStart);
    private const string CommercialProposalSql = """
        SELECT p.Id,p.Maker,p.Payload,p.ProposedAtUtc,p.CustomerId,p.ExpectedVersion,a.PlanId,a.Checker,a.ApprovedAtUtc
        FROM dbo.App03CommercialProposal p
        JOIN dbo.C1Command c ON c.TenantId=p.TenantId AND c.ActorId=p.Maker AND c.CommandId=p.CommandId
            AND c.Kind=@ProposalKind AND c.HttpStatus=200 AND c.Code='APPLIED' AND c.ResultId=p.Id
        LEFT JOIN dbo.App03CommercialApproval a ON a.TenantId=p.TenantId AND a.ProposalId=p.Id
        WHERE p.TenantId=@Tenant
        """;
    // Keep the shared customer-wide version namespace; permit only owned A/B commercial history.
    private const string CommercialCustomerFilter = """
        c.IsActive=1
        AND NOT EXISTS (SELECT 1 FROM dbo.F04PricePlan p
            WHERE p.TenantId=c.TenantId AND p.CustomerId=c.Id
              AND NOT EXISTS (SELECT 1 FROM dbo.App03CommercialApproval a JOIN dbo.C1Command cmd
                ON cmd.TenantId=a.TenantId AND cmd.ActorId=a.Checker AND cmd.CommandId=a.CommandId
                AND ((cmd.Kind='A_COMMERCIAL_APPROVE' AND p.EvidenceRef NOT LIKE 'DEV-B-SALES-READY-01C:%')
                    OR (cmd.Kind='B_COMMERCIAL_APPROVE' AND p.EvidenceRef LIKE 'DEV-B-SALES-READY-01C:%'))
                AND cmd.HttpStatus=200 AND cmd.Code='APPLIED'
                AND cmd.ResultId=a.PlanId WHERE a.TenantId=p.TenantId AND a.PlanId=p.Id))
        AND NOT EXISTS (SELECT 1 FROM dbo.C2CommercialPolicy q WHERE q.TenantId=c.TenantId AND q.CustomerId=c.Id
            AND NOT EXISTS (SELECT 1 FROM dbo.F04PlanQuote pq JOIN dbo.App03CommercialApproval a
                ON a.TenantId=pq.TenantId AND a.PlanId=pq.PlanId
                JOIN dbo.F04PricePlan p ON p.TenantId=pq.TenantId AND p.Id=pq.PlanId AND p.CustomerId=c.Id
                JOIN dbo.C1Command cmd ON cmd.TenantId=a.TenantId AND cmd.ActorId=a.Checker AND cmd.CommandId=a.CommandId
                    AND ((cmd.Kind='A_COMMERCIAL_APPROVE' AND p.EvidenceRef NOT LIKE 'DEV-B-SALES-READY-01C:%')
                    OR (cmd.Kind='B_COMMERCIAL_APPROVE' AND p.EvidenceRef LIKE 'DEV-B-SALES-READY-01C:%'))
                AND cmd.HttpStatus=200 AND cmd.Code='APPLIED'
                    AND cmd.ResultId=a.PlanId
                WHERE pq.TenantId=q.TenantId AND pq.PolicyId=q.Id
                  AND ((q.EvidenceRef LIKE 'DEV-B-SALES-READY-01C:%' AND p.EvidenceRef=q.EvidenceRef)
                    OR (q.EvidenceRef NOT LIKE 'DEV-B-SALES-READY-01C:%' AND p.EvidenceRef NOT LIKE 'DEV-B-SALES-READY-01C:%'))))
        """;
    private string CommercialSkuFilter(bool b) => $"""
        k.IsActive=1 AND EXISTS (SELECT 1 FROM ({App03SalesReadinessSql.CommittedStockPairs}) ready
            WHERE ready.TenantId=k.TenantId AND ready.SkuId=k.Id)
        {(connections.UsesApp03Settlement ? "AND " + App03FieldB.NonGiftSku : "")}
        {(b ? BCommercialSkuFilter : "")}
        """;

    private const string BCommercialSkuFilter = """
        AND k.BaseUom COLLATE Latin1_General_100_BIN2='EA'
        AND EXISTS(SELECT 1 FROM dbo.F03Unit u WHERE u.TenantId=k.TenantId AND u.SkuId=k.Id
            AND u.UomCode='EA' AND u.Factor=1 AND u.Step=1)
        AND (SELECT COUNT(*) FROM dbo.F03Unit u WHERE u.TenantId=k.TenantId AND u.SkuId=k.Id)=1
        AND EXISTS(SELECT 1 FROM dbo.F03Lot l WHERE l.TenantId=k.TenantId AND l.SkuId=k.Id)
        """;

    private void RequireCommercialProfile(bool b = false)
    {
        if (!connections.UsesApp03BusinessDay)
            throw new UnauthorizedAccessException("APP-03 business day required.");
        if (b && (!connections.UsesApp05Successor || !connections.UsesApp03Field || !connections.UsesApp03Settlement || !connections.UsesDevF03))
            throw new UnauthorizedAccessException("Integrated B commercial profile required.");
    }

    private string CommercialRole(ClaimsPrincipal user, bool b)
    {
        RequireCommercialProfile(b);
        return user.HasClaim("synthetic_role", App03CommercialRules.CheckerRole)
            ? App03CommercialRules.CheckerRole : "sales";
    }

    public Task<string> CommercialCheckerSession(ClaimsPrincipal user, CancellationToken ct)
    {
        RequireCommercialProfile();
        return InSession(user, s => s.Db.QuerySingleAsync<string>(s.Sql("SELECT Nonce FROM dbo.App00ScratchMarker", null)),
            ct, role: App03CommercialRules.CheckerRole);
    }

    private static string ProposalHash(string payload, bool b) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(b ? "B_COMMERCIAL_PROPOSE\n" + payload : payload)));
    private static App03CommercialProposalInput Decode(string payload) =>
        JsonSerializer.Deserialize<App03CommercialProposalInput>(payload, C1Validation.Json)
        ?? throw new InvalidOperationException("Commercial proposal payload missing.");

    private static async Task<DateTime> CommercialClock(Session s) => DateTime.SpecifyKind(
        await s.Db.QuerySingleAsync<DateTime>(s.Sql($"SELECT {App02c6Clock.SqlUtcNow}", null)), DateTimeKind.Utc);

    public Task<App03CommercialCatalog> CommercialCatalog(ClaimsPrincipal user, CancellationToken ct, bool b = false) =>
        InSession(user, async s =>
        {
            var at = await CommercialClock(s);
            var customers = (await s.Db.QueryAsync<App03CommercialCustomer>(s.Sql($"""
                SELECT c.Id,c.Code,c.Name,COALESCE((SELECT MAX(p.Version) FROM dbo.F04PricePlan p
                    WHERE p.TenantId=c.TenantId AND p.CustomerId=c.Id),0) AS Version
                FROM dbo.Customer c WHERE c.TenantId=@Tenant AND {CommercialCustomerFilter} ORDER BY c.Code,c.Id
                """, new { s.Tenant }))).AsList();
            var skus = (await s.Db.QueryAsync<App03CommercialSku>(s.Sql($"""
                SELECT k.Id,k.Code,k.Name,k.BaseUom FROM dbo.Sku k
                WHERE k.TenantId=@Tenant AND {CommercialSkuFilter(b)} ORDER BY k.Code,k.Id
                """, new { s.Tenant }))).AsList();
            var proposals = (await s.Db.QueryAsync<CommercialProposalRow>(s.Sql(
                CommercialProposalSql + " ORDER BY p.ProposedAtUtc DESC,p.Id", new { s.Tenant, ProposalKind = ProposalKind(b) })))
                .Select(row => new App03CommercialProposalView(row.Id, row.Maker, ProposalHash(row.Payload, b),
                    DateTime.SpecifyKind(row.ProposedAtUtc, DateTimeKind.Utc), Decode(row.Payload), row.PlanId, row.Checker,
                    row.ApprovedAtUtc is DateTime approved ? DateTime.SpecifyKind(approved, DateTimeKind.Utc) : null)).ToArray();
            return new App03CommercialCatalog(at, customers, skus, proposals);
        }, ct, role: CommercialRole(user, b));

    public Task<C1Outcome?> CommercialOutcome(ClaimsPrincipal user, Guid id, CancellationToken ct, bool b = false) =>
        InSession(user, async s => await s.Outcome(id) is { } old &&
            (old.Kind == ProposalKind(b) || old.Kind == ApprovalKind(b)) ? old.ToOutcome() : null,
            ct, role: CommercialRole(user, b));

    private async Task<Change?> CommercialScope(Session s, App03CommercialProposalInput input,
        App03CommercialRules.Values values, DateTime now, bool b)
    {
        if (values.From < now || values.Until <= now)
            return Reject(409, "COMMERCIAL_WINDOW_STALE");
        if (await s.Db.ExecuteScalarAsync<int>(s.Sql($"""
            SELECT COUNT(*) FROM dbo.Customer c WHERE c.TenantId=@Tenant AND c.Id=@CustomerId AND {CommercialCustomerFilter}
            """, new { s.Tenant, input.CustomerId })) != 1)
            return Reject(404, "COMMERCIAL_CUSTOMER_UNAVAILABLE");
        var plan = await s.Db.QuerySingleAsync<CommercialVersion>(s.Sql("""
            SELECT COALESCE(MAX(Version),0) AS Version,
                MAX(CASE WHEN ((@B=1 AND EvidenceRef LIKE 'DEV-B-SALES-READY-01C:%')
                    OR (@B=0 AND EvidenceRef NOT LIKE 'DEV-B-SALES-READY-01C:%')) THEN EffectiveFromUtc END) AS LatestStart
            FROM dbo.F04PricePlan WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@Tenant AND CustomerId=@CustomerId
            """, new { s.Tenant, input.CustomerId, B = b }));
        if (plan.Version != input.ExpectedVersion || (plan.LatestStart is DateTime latest && values.From < latest))
            return Reject(409, "COMMERCIAL_VERSION_STALE");
        Guid[] ids = values.Quotes.Select(q => q.SkuId).ToArray();
        if (await s.Db.ExecuteScalarAsync<int>(s.Sql($"""
            SELECT COUNT(*) FROM dbo.Sku k WHERE k.TenantId=@Tenant AND k.Id IN @Ids AND {CommercialSkuFilter(b)}
            """, new { s.Tenant, Ids = ids })) != ids.Length)
            return Reject(404, "COMMERCIAL_SKU_UNAVAILABLE");
        // A new plan is the complete linked quote set, not an implicit removal.
        // Existing SKUs in the same commercial lane must be explicitly carried forward.
        if (await s.Db.ExecuteScalarAsync<int>(s.Sql("""
            SELECT COUNT(*) FROM dbo.C2CommercialPolicy WITH(HOLDLOCK)
            WHERE TenantId=@Tenant AND CustomerId=@CustomerId
                AND ((SkuId NOT IN @Ids AND ((@B=1 AND EvidenceRef LIKE 'DEV-B-SALES-READY-01C:%')
                    OR (@B=0 AND EvidenceRef NOT LIKE 'DEV-B-SALES-READY-01C:%')))
                    OR (SkuId IN @Ids AND Version=2147483647))
            """, new { s.Tenant, input.CustomerId, Ids = ids, B = b })) != 0)
            return Reject(409, "COMMERCIAL_QUOTE_SET_INCOMPLETE");
        return null;
    }

    public Task<C1Outcome> ProposeCommercial(ClaimsPrincipal user, App03CommercialProposalInput input, CancellationToken ct, bool b = false)
    {
        RequireCommercialProfile(b);
        return Run(user, input, ProposalKind(b), async s =>
        {
            var values = b ? App03CommercialRules.ParseB(input) : App03CommercialRules.Parse(input);
            if (values is null) return Reject(400, "COMMERCIAL_FIELDS_INVALID");
            var now = await CommercialClock(s);
            if (await CommercialScope(s, input, values, now, b) is { } denied) return denied;
            Guid id = Guid.NewGuid();
            var args = new DynamicParameters(new { s.Tenant, s.Actor, input.CommandId, Id = id, input.CustomerId,
                input.ExpectedVersion, Payload = JsonSerializer.Serialize(input, C1Validation.Json) });
            args.Add("Now", now, DbType.DateTime2, scale: 7);
            return Applied(id, () => s.Db.ExecuteAsync(s.Sql("""
                INSERT dbo.App03CommercialProposal(TenantId,Id,CustomerId,Maker,CommandId,ExpectedVersion,Payload,ProposedAtUtc)
                VALUES(@Tenant,@Id,@CustomerId,@Actor,@CommandId,@ExpectedVersion,@Payload,@Now)
                """, args)));
        }, ct);
    }

    public Task<C1Outcome> ApproveCommercial(ClaimsPrincipal user, App03CommercialApproveInput input, CancellationToken ct, bool b = false)
    {
        RequireCommercialProfile(b);
        return Run(user, input, ApprovalKind(b), async s =>
        {
            if (!input.Confirmed || input.ProposalId == Guid.Empty || input.ProposalHash is not { Length: 64 })
                return Reject(400, "COMMERCIAL_FIELDS_INVALID");
            var row = await s.Db.QuerySingleOrDefaultAsync<CommercialProposalRow>(s.Sql(
                CommercialProposalSql + " AND p.Id=@Id", new { s.Tenant, Id = input.ProposalId, ProposalKind = ProposalKind(b) }));
            if (row is null) return Reject(404, "COMMERCIAL_PROPOSAL_UNAVAILABLE");
            if (row.PlanId.HasValue) return Reject(409, "COMMERCIAL_ALREADY_APPROVED");
            if (!App03CommercialRules.Independent(row.Maker, s.Actor))
                return Reject(409, "COMMERCIAL_SELF_APPROVAL");
            if (!string.Equals(ProposalHash(row.Payload, b), input.ProposalHash, StringComparison.Ordinal))
                return Reject(409, "COMMERCIAL_PROPOSAL_CHANGED");
            var proposal = Decode(row.Payload);
            var values = b ? App03CommercialRules.ParseB(proposal) : App03CommercialRules.Parse(proposal);
            if (values is null || row.CustomerId != proposal.CustomerId || row.ExpectedVersion != proposal.ExpectedVersion)
                return Reject(409, "COMMERCIAL_PROPOSAL_CHANGED");
            var now = await CommercialClock(s);
            if (await CommercialScope(s, proposal, values, now, b) is { } denied) return denied;

            Guid plan = Guid.NewGuid();
            string evidence = (b ? "DEV-B-SALES-READY-01C:" : "DEV-SALES-READY-01B:") + row.Id.ToString("N");
            var args = new DynamicParameters(new { s.Tenant, proposal.CustomerId, Plan = plan,
                Version = row.ExpectedVersion + 1, values.TaxMode, values.Discount, row.Maker, Checker = s.Actor,
                Evidence = evidence, Zone = CommercialZone, values.TermsDays, values.CreditCap,
                ProposalId = row.Id, input.CommandId });
            args.Add("From", values.From, DbType.DateTime2, scale: 7);
            args.Add("Until", values.Until, DbType.DateTime2, scale: 7);
            args.Add("Now", now, DbType.DateTime2, scale: 7);

            // C1 receipt, approval, approved C2 quotes and F04 plan/links commit
            // together. No new business posting or stock right is created.
            return Applied(plan, async () =>
            {
                await s.Db.ExecuteAsync(s.Sql("""
                    INSERT dbo.F04PricePlan(TenantId,Id,CustomerId,Version,TaxMode,OrderDiscount,
                        EffectiveFromUtc,EffectiveUntilUtc,Maker,Checker,ApprovedAtUtc,EvidenceRef)
                    VALUES(@Tenant,@Plan,@CustomerId,@Version,@TaxMode,@Discount,
                        @From,@Until,@Maker,@Checker,@Now,@Evidence)
                    """, args));
                foreach (var quote in values.Quotes.OrderBy(q => q.SkuId))
                {
                    var quoteArgs = new DynamicParameters(args);
                    quoteArgs.Add("Policy", Guid.NewGuid());
                    quoteArgs.Add("SkuId", quote.SkuId);
                    quoteArgs.Add("UnitPrice", quote.UnitPrice, DbType.Decimal, precision: 19, scale: 4);
                    quoteArgs.Add("TaxRate", quote.TaxRate, DbType.Decimal, precision: 9, scale: 6);
                    await s.Db.ExecuteAsync(s.Sql("""
                        DECLARE @quoteVersion int=(SELECT COALESCE(MAX(Version),0)+1 FROM dbo.C2CommercialPolicy
                            WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@Tenant AND CustomerId=@CustomerId AND SkuId=@SkuId);
                        INSERT dbo.C2CommercialPolicy(TenantId,Id,CustomerId,SkuId,Version,Decision,EffectiveFromUtc,EffectiveUntilUtc,
                            Maker,Checker,ApprovedAtUtc,EvidenceRef,UnitPrice,DiscountPerUnit,TaxRate,TermsDays,CreditCap,SellerTimeZone)
                        VALUES(@Tenant,@Policy,@CustomerId,@SkuId,@quoteVersion,'APPROVED',@From,@Until,
                            @Maker,@Checker,@Now,@Evidence,@UnitPrice,0,@TaxRate,@TermsDays,@CreditCap,@Zone);
                        INSERT dbo.F04PlanQuote(TenantId,PlanId,PolicyId) VALUES(@Tenant,@Plan,@Policy);
                        """, quoteArgs));
                }
                await s.Db.ExecuteAsync(s.Sql("""
                    INSERT dbo.App03CommercialApproval(TenantId,ProposalId,Maker,Checker,CommandId,PlanId,ApprovedAtUtc)
                    VALUES(@Tenant,@ProposalId,@Maker,@Checker,@CommandId,@Plan,@Now)
                    """, args));
            }, row.ExpectedVersion + 1);
        }, ct, role: App03CommercialRules.CheckerRole);
    }
}

internal static class App03CommercialRoutes
{
    internal static void Map(RouteGroupBuilder app03)
    {
        MapLane(app03, "/commercial-a", false);
        MapLane(app03, "/commercial-b", true);
    }

    private static void MapLane(RouteGroupBuilder app03, string path, bool b)
    {
        var routes = app03.MapGroup(path).RequireAuthorization();
        routes.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        routes.MapGet("", async (ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            Results.Ok(await service.CommercialCatalog(user, ct, b)));
        routes.MapGet("/commands/{id:guid}", async (Guid id, ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            await service.CommercialOutcome(user, id, ct, b) is { } result ? Results.Ok(result) : Results.NotFound());
        routes.MapPost("/propose", async (App03CommercialProposalInput input, ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            ToHttp(await service.ProposeCommercial(user, input, ct, b)));
        routes.MapPost("/approve", async (App03CommercialApproveInput input, ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            ToHttp(await service.ApproveCommercial(user, input, ct, b)));
    }
    private static IResult ToHttp(C1Outcome outcome) => Results.Json(outcome, statusCode: outcome.HttpStatus);
}
