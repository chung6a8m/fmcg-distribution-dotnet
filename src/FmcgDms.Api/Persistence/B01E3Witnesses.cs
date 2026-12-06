using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record B01E3AddressInput(Guid CommandId, Guid TripId, Guid CustomerId,
    Guid SelectionId, Guid? OutletId) : IC1Command;
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record B01E3CashInput(Guid CommandId, Guid TripId, Guid CustomerId,
    Guid SelectionId, Guid ShipToSnapshotId, Guid? OutletId, string Currency,
    decimal Amount, bool Counted) : IC1Command;
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record B01E3VerifyCashInput(Guid CommandId, Guid ProposalCommandId, Guid TripId,
    Guid CustomerId, Guid SelectionId, Guid ShipToSnapshotId, Guid? OutletId,
    string Currency, decimal Amount, bool Counted) : IC1Command;

// Source candidate only. Map ONLY from the isolated B01E verifier executable,
// not the ordinary Program or persistent Owner launcher.
internal static class B01E3WitnessRoutes
{
    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/__b01e3-witness");
        group.MapPost("/address", async (B01E3AddressInput input, ClaimsPrincipal user, App02c1Service service, CancellationToken ct)
            => Http(await service.BindB01E3Address(user, input, ct))).RequireAuthorization("SyntheticSales");
        group.MapPost("/cash", async (B01E3CashInput input, ClaimsPrincipal user, App02c1Service service, CancellationToken ct)
            => Http(await service.ProposeB01E3Cash(user, input, ct))).RequireAuthorization("SyntheticSales");
        group.MapPost("/verify", async (B01E3VerifyCashInput input, ClaimsPrincipal user, App02c1Service service, CancellationToken ct)
            => Http(await service.VerifyB01E3Cash(user, input, ct))).RequireAuthorization("SyntheticFinance");
        group.MapGet("/sales/{tripId:guid}/commands/{id:guid}", async (Guid tripId, Guid id, ClaimsPrincipal user,
            App02c1Service service, CancellationToken ct) => await service.B01E3Outcome(user, tripId, id, false, ct) is { } outcome
                ? Results.Ok(outcome) : Results.NotFound()).RequireAuthorization("SyntheticSales");
        group.MapGet("/finance/{tripId:guid}/commands/{id:guid}", async (Guid tripId, Guid id, ClaimsPrincipal user,
            App02c1Service service, CancellationToken ct) => await service.B01E3Outcome(user, tripId, id, true, ct) is { } outcome
                ? Results.Ok(outcome) : Results.NotFound()).RequireAuthorization("SyntheticFinance");
    }

    private static IResult Http(C1Outcome result) => Results.Json(result, statusCode: result.HttpStatus);
}

internal sealed partial class App02c1Service
{
    private const string B01E3WitnessPrefix = "B01E3_";
    private const string BindKind = B01E3WitnessPrefix + "ADDRESS_BIND";
    private const string CashKind = B01E3WitnessPrefix + "CASH_PROPOSE";
    private const string VerifyKind = B01E3WitnessPrefix + "CASH_VERIFY";
    private const string CashPrefix = "B01E3-CASH-";
    internal static string B01E3CashRef(Guid id) => CashPrefix + id.ToString("N");
    internal static bool IsB01E3CashReference(string? value) =>
        value?.StartsWith(CashPrefix, StringComparison.OrdinalIgnoreCase) == true;

    private sealed record AddressFact(Guid SelectionId, Guid CustomerId, Guid? OutletId, Guid? RegisteredId,
        int? RegisteredRevision, string Payload, byte[] PayloadHash, byte ValidatorVersion, string ActorId);
    private sealed record AddressBinding(Guid CommandId, byte[] RequestHash, string ActorId,
        Guid CustomerId, Guid SelectionId, Guid? OutletId, string Payload, byte[] PayloadHash,
        byte ValidatorVersion, string DisplayName, string Address);
    private sealed record CashFact(Guid TripId, Guid CustomerId, Guid ShipToSnapshotId, decimal VerifiedAmount,
        string VerificationStatus, string? VerifiedBy, string ActorId, Guid CommandId, byte[] RequestHash,
        Guid SelectionId, Guid? OutletId);
    private sealed record CheckerProof(Guid CommandId, byte[] RequestHash);

    private void RequireB01E3WitnessProfile()
    {
        if (!connections.UsesB01DVerifier || !connections.UsesB01CCommercial || !connections.UsesApp05Successor
            || !connections.UsesApp02d2 || !connections.UsesApp02d3)
            throw new UnauthorizedAccessException("B01E3 witness requires isolated successor verifier.");
    }

    private static byte[] WitnessHash<T>(string kind, T input) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(kind + "\n" + JsonSerializer.Serialize(input, C1Validation.Json)));

    private static C1Address? CanonicalAddress(string payload, byte[] hash, byte version)
    {
        if (version != 1 || !CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(Encoding.UTF8.GetBytes(payload))))
            return null;
        try
        {
            var address = JsonSerializer.Deserialize<C1Address>(payload, C1Validation.Json);
            return address is not null && C1Validation.AddressPayload(address) == payload ? address : null;
        }
        catch (JsonException) { return null; }
    }

    private static string SnapshotAddress(C1Address a) => string.Join(", ", a.Line, a.Locality, a.Region, a.Country);
    private static bool Money(string currency, decimal amount, bool counted) =>
        counted && currency == "VND" && amount is > 0 and <= 999_999_999_999_999m && amount == decimal.Truncate(amount);

    private static Task<bool> Assigned(Session s, Guid trip, string actor) =>
        s.Db.ExecuteScalarAsync<bool>(s.Sql("""
            SELECT CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.C4DeliveryWriter WITH(HOLDLOCK)
                WHERE TenantId=@Tenant AND TripId=@Trip AND ActorId COLLATE Latin1_General_100_BIN2=@Actor)
                THEN 1 ELSE 0 END AS bit)
            """, new { s.Tenant, Trip = trip, Actor = actor }));

    private static async Task RequireWriter(Session s, Guid trip)
    {
        if (!await Assigned(s, trip, s.Actor))
            throw new UnauthorizedAccessException("Current B trip writer assignment required.");
    }

    private static async Task RequireCashChecker(Session s)
    {
        // InSession additionally requires a signed finance role and a live
        // tenant finance grant. This explicit accountant assignment narrows
        // the isolated verifier; cashier/commercial checker alone never qualifies.
        if (!await s.Db.ExecuteScalarAsync<bool>(s.Sql("""
            SELECT CAST(CASE WHEN EXISTS(SELECT 1 FROM d4app.ActorRole WITH(HOLDLOCK)
                WHERE ActorId COLLATE Latin1_General_100_BIN2=@Actor AND RoleCode='accountant' AND IsActive=1)
                THEN 1 ELSE 0 END AS bit)
            """, new { s.Actor })))
            throw new UnauthorizedAccessException("Current independent cash checker assignment required.");
    }

    private static async Task<bool> CurrentTrip(Session s, Guid trip)
    {
        await App02a3Sql.Lock(s.Db, s.Tx, "APP01C:TRIP:" + s.Tenant + ":" + trip.ToString("N"), s.Ct);
        return await s.Db.ExecuteScalarAsync<bool>(s.Sql($"""
            SELECT CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.Trip t WITH(HOLDLOCK)
                JOIN dbo.StockLocation v ON v.TenantId=t.TenantId AND v.Id=t.VehicleLocationId
                WHERE t.TenantId=@Tenant AND t.Id=@Trip AND t.Status IN ('PREPARED','IN_PROGRESS')
                    AND t.BusinessDate={App03FieldB.BusinessDate} AND v.Kind='VEHICLE' AND v.IsActive=1)
                THEN 1 ELSE 0 END AS bit)
            """, new { s.Tenant, Trip = trip }));
    }

    internal Task<C1Outcome> BindB01E3Address(ClaimsPrincipal principal, B01E3AddressInput input, CancellationToken ct)
    {
        // Reuse the original immutable C1/D2 transaction in the strictly owned
        // ordinary W1 qualification. Cash routes remain isolated and disabled.
        if (!connections.UsesOwnerB01Warehouse) RequireB01E3WitnessProfile();
        return Run(principal, input, BindKind, async s =>
        {
            if (!await CurrentTrip(s, input.TripId)) return Reject(409, "B01E3_TRIP_NOT_CURRENT");
            if (!await s.ActiveCustomer(input.CustomerId)) return Reject(404, "CUSTOMER_NOT_FOUND");
            var fact = await s.Db.QuerySingleOrDefaultAsync<AddressFact>(s.Sql("""
                SELECT a.Id AS SelectionId,a.CustomerId,a.OutletId,a.RegisteredId,a.RegisteredRevision,
                    a.Payload,a.PayloadHash,a.ValidatorVersion,a.ActorId
                FROM dbo.C1ShipToSelection a WITH(HOLDLOCK)
                JOIN dbo.C1Command c WITH(HOLDLOCK) ON c.TenantId=a.TenantId AND c.ActorId=a.ActorId
                    AND c.CommandId=a.CommandId AND c.ResultId=a.Id AND c.Kind='SHIP_TO_SELECT'
                    AND c.Code='APPLIED' AND c.HttpStatus=200 AND c.HashVersion=1
                WHERE a.TenantId=@Tenant AND a.CustomerId=@CustomerId AND a.Id=@SelectionId AND a.ActorId=@Actor
                """, new { s.Tenant, s.Actor, input.CustomerId, input.SelectionId }));
            if (fact is null || fact.OutletId != input.OutletId || !await s.OutletMatches(input.CustomerId, input.OutletId)
                || CanonicalAddress(fact.Payload, fact.PayloadHash, fact.ValidatorVersion) is not { } address)
                return Reject(404, "B01E3_SELECTION_INVALID");
            if (fact.RegisteredId is Guid registered)
            {
                var current = await s.CurrentAddress(input.CustomerId, registered);
                if (current is null || fact.RegisteredRevision != current.Revision || current.OutletId != fact.OutletId)
                    return Reject(409, "STALE_VERSION");
            }
            if (await s.Db.ExecuteScalarAsync<int>(s.Sql("""
                SELECT COUNT(*) FROM dbo.D2ShipToBinding WITH(UPDLOCK,HOLDLOCK)
                WHERE TenantId=@Tenant AND SelectionId=@SelectionId
                """, new { s.Tenant, input.SelectionId })) != 0)
                return Reject(409, "B01E3_SELECTION_BOUND");
            Guid id = Guid.NewGuid();
            return Applied(id, () => s.Db.ExecuteAsync(s.Sql($"""
                INSERT dbo.ShipToSnapshot(Id,TenantId,CustomerId,DisplayName,Address,CapturedAtUtc)
                VALUES(@Id,@Tenant,@CustomerId,@Recipient,@Address,{App02c6Clock.SqlUtcNow});
                INSERT dbo.D2ShipToBinding(TenantId,CustomerId,ShipToSnapshotId,SelectionId)
                VALUES(@Tenant,@CustomerId,@Id,@SelectionId);
                """, new { Id = id, s.Tenant, input.CustomerId, input.SelectionId, address.Recipient,
                    Address = SnapshotAddress(address) })));
        }, ct, authorize: s => RequireWriter(s, input.TripId));
    }

    private static async Task<AddressBinding?> BoundAddress(Session s, Guid trip, Guid snapshot)
    {
        var b = await s.Db.QuerySingleOrDefaultAsync<AddressBinding>(s.Sql("""
            SELECT c.CommandId,c.RequestHash,c.ActorId,b.CustomerId,b.SelectionId,a.OutletId,
                a.Payload,a.PayloadHash,a.ValidatorVersion,sh.DisplayName,sh.Address
            FROM dbo.D2ShipToBinding b WITH(HOLDLOCK)
            JOIN dbo.C1ShipToSelection a WITH(HOLDLOCK) ON a.TenantId=b.TenantId AND a.CustomerId=b.CustomerId AND a.Id=b.SelectionId
            JOIN dbo.ShipToSnapshot sh WITH(HOLDLOCK) ON sh.TenantId=b.TenantId AND sh.CustomerId=b.CustomerId AND sh.Id=b.ShipToSnapshotId
            JOIN dbo.C1Command c WITH(HOLDLOCK) ON c.TenantId=b.TenantId AND c.ResultId=b.ShipToSnapshotId
                AND c.ActorId=a.ActorId AND c.Kind='B01E3_ADDRESS_BIND' AND c.HttpStatus=200 AND c.Code='APPLIED' AND c.HashVersion=1
            WHERE b.TenantId=@Tenant AND b.ShipToSnapshotId=@Snapshot
            """, new { s.Tenant, Snapshot = snapshot }));
        if (b is null || CanonicalAddress(b.Payload, b.PayloadHash, b.ValidatorVersion) is not { } a
            || a.Recipient != b.DisplayName || SnapshotAddress(a) != b.Address
            || !CryptographicOperations.FixedTimeEquals(b.RequestHash, WitnessHash(BindKind,
                new B01E3AddressInput(b.CommandId, trip, b.CustomerId, b.SelectionId, b.OutletId))))
            return null;
        return b;
    }

    internal Task<C1Outcome> ProposeB01E3Cash(ClaimsPrincipal principal, B01E3CashInput input, CancellationToken ct)
    {
        // W2 permits PENDING creation only in the separately nonce-owned ordinary host.
        // VerifyB01E3Cash still requires the isolated verifier profile.
        if (!connections.UsesOwnerB01Warehouse) RequireB01E3WitnessProfile();
        if (input.Amount == decimal.Truncate(input.Amount)) input = input with { Amount = decimal.Truncate(input.Amount) };
        return Run(principal, input, CashKind, async s =>
        {
            if (!Money(input.Currency, input.Amount, input.Counted)) return Reject(400, "B01E3_CASH_INVALID");
            if (!await CurrentTrip(s, input.TripId)) return Reject(409, "B01E3_TRIP_NOT_CURRENT");
            var binding = await BoundAddress(s, input.TripId, input.ShipToSnapshotId);
            if (binding is null || binding.ActorId != s.Actor || binding.CustomerId != input.CustomerId
                || binding.SelectionId != input.SelectionId || binding.OutletId != input.OutletId
                || !await s.ActiveCustomer(input.CustomerId))
                return Reject(404, "B01E3_BINDING_INVALID");
            string reference = B01E3CashRef(input.CommandId);
            if (await s.Db.ExecuteScalarAsync<int>(s.Sql("""
                SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WITH(UPDLOCK,HOLDLOCK)
                WHERE TenantId=@Tenant AND EvidenceRef=@Reference
                """, new { s.Tenant, Reference = reference })) != 0)
                return Reject(409, "B01E3_CASH_SOURCE_EXISTS");
            return Applied(input.CommandId, () => s.Db.ExecuteAsync(s.Sql("""
                INSERT dbo.VerifiedCashEvidence(TenantId,EvidenceRef,TripId,CustomerId,ShipToSnapshotId,
                    PaymentMethod,VerificationStatus,VerifiedAmount,VerifiedBy,VerifiedAtUtc)
                VALUES(@Tenant,@Reference,@TripId,@CustomerId,@ShipToSnapshotId,'CASH','PENDING',@Amount,NULL,NULL)
                """, new { s.Tenant, Reference = reference, input.TripId, input.CustomerId, input.ShipToSnapshotId, input.Amount })));
        }, ct, authorize: s => RequireWriter(s, input.TripId));
    }

    private static async Task<CashFact?> CashSource(Session s, Guid proposalId)
    {
        var cash = await s.Db.QuerySingleOrDefaultAsync<CashFact>(s.Sql("""
            SELECT e.TripId,e.CustomerId,e.ShipToSnapshotId,e.VerifiedAmount,e.VerificationStatus,e.VerifiedBy,
                c.ActorId,c.CommandId,c.RequestHash,b.SelectionId,a.OutletId
            FROM dbo.VerifiedCashEvidence e WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.C1Command c WITH(HOLDLOCK) ON c.TenantId=e.TenantId AND c.CommandId=@ProposalId
                AND c.ResultId=@ProposalId AND c.Kind='B01E3_CASH_PROPOSE' AND c.HttpStatus=200 AND c.Code='APPLIED' AND c.HashVersion=1
            JOIN dbo.D2ShipToBinding b ON b.TenantId=e.TenantId AND b.CustomerId=e.CustomerId AND b.ShipToSnapshotId=e.ShipToSnapshotId
            JOIN dbo.C1ShipToSelection a ON a.TenantId=b.TenantId AND a.CustomerId=b.CustomerId AND a.Id=b.SelectionId
                AND a.ActorId=c.ActorId
            WHERE e.TenantId=@Tenant AND e.EvidenceRef=@Reference AND e.PaymentMethod='CASH'
            """, new { s.Tenant, ProposalId = proposalId, Reference = B01E3CashRef(proposalId) }));
        if (cash is null || !CryptographicOperations.FixedTimeEquals(cash.RequestHash, WitnessHash(CashKind,
                new B01E3CashInput(proposalId, cash.TripId, cash.CustomerId, cash.SelectionId, cash.ShipToSnapshotId,
                    cash.OutletId, "VND", decimal.Truncate(cash.VerifiedAmount), true))))
            return null;
        var binding = await BoundAddress(s, cash.TripId, cash.ShipToSnapshotId);
        return binding is not null && binding.ActorId == cash.ActorId ? cash : null;
    }

    internal Task<C1Outcome> VerifyB01E3Cash(ClaimsPrincipal principal, B01E3VerifyCashInput input, CancellationToken ct)
    {
        RequireB01E3WitnessProfile();
        if (input.Amount == decimal.Truncate(input.Amount)) input = input with { Amount = decimal.Truncate(input.Amount) };
        return Run(principal, input, VerifyKind, async s =>
        {
            if (!Money(input.Currency, input.Amount, input.Counted)) return Reject(400, "B01E3_CASH_INVALID");
            if (!await CurrentTrip(s, input.TripId)) return Reject(409, "B01E3_TRIP_NOT_CURRENT");
            var cash = await CashSource(s, input.ProposalCommandId);
            if (cash is null || cash.TripId != input.TripId || cash.CustomerId != input.CustomerId
                || cash.SelectionId != input.SelectionId || cash.ShipToSnapshotId != input.ShipToSnapshotId
                || cash.OutletId != input.OutletId || cash.VerifiedAmount != input.Amount
                || !await s.ActiveCustomer(input.CustomerId))
                return Reject(404, "B01E3_CASH_SCOPE_INVALID");
            if (string.Equals(cash.ActorId, s.Actor, StringComparison.OrdinalIgnoreCase)
                || !await Assigned(s, cash.TripId, cash.ActorId))
                return Reject(409, "B01E3_CASH_INDEPENDENCE_REQUIRED");
            if (cash.VerificationStatus != "PENDING") return Reject(409, "B01E3_CASH_ALREADY_VERIFIED");
            return Applied(input.ProposalCommandId, async () =>
            {
                int changed = await s.Db.ExecuteAsync(s.Sql($"""
                    UPDATE dbo.VerifiedCashEvidence SET VerificationStatus='VERIFIED',VerifiedBy=@Actor,
                        VerifiedAtUtc={App02c6Clock.SqlUtcNow}
                    WHERE TenantId=@Tenant AND EvidenceRef=@Reference AND VerificationStatus='PENDING'
                    """, new { s.Tenant, s.Actor, Reference = B01E3CashRef(input.ProposalCommandId) }));
                if (changed != 1) throw new InvalidOperationException("Cash verification did not update exactly one pending witness.");
            });
        }, ct, canReplay: async s =>
        {
            var cash = await CashSource(s, input.ProposalCommandId);
            return cash is not null && cash.TripId == input.TripId && cash.VerifiedBy == s.Actor
                && await Assigned(s, cash.TripId, cash.ActorId);
        }, role: "finance", authorize: RequireCashChecker);
    }

    // Historical success lookup only; rejected commands can be recovered by
    // exact original replay, since their scope has no applied witness rows.
    internal Task<C1Outcome?> B01E3Outcome(ClaimsPrincipal principal, Guid trip, Guid command, bool finance, CancellationToken ct)
    {
        RequireB01E3WitnessProfile();
        return InSession<C1Outcome?>(principal, async s =>
        {
            if (finance) await RequireCashChecker(s);
            else await RequireWriter(s, trip);
            var old = await s.Outcome(command);
            if (old is not { HttpStatus: 200, Id: Guid id }) return null;
            if (!finance && old.Kind == BindKind)
            {
                var b = await BoundAddress(s, trip, id);
                return b is not null && b.ActorId == s.Actor && b.CommandId == command ? old.ToOutcome() : null;
            }
            if (old.Kind != (finance ? VerifyKind : CashKind)) return null;
            var cash = await CashSource(s, id);
            if (cash is null || cash.TripId != trip) return null;
            if (finance)
            {
                if (cash.VerifiedBy != s.Actor || !await Assigned(s, trip, cash.ActorId))
                    throw new UnauthorizedAccessException("Current checker scope required.");
            }
            else if (cash.ActorId != s.Actor || cash.CommandId != command) return null;
            return old.ToOutcome();
        }, ct, finance ? "finance" : "sales");
    }

    // Called inside B posting, after the original payment check and before
    // any business effect. Legacy fixture references retain their own lane.
    internal static async Task<bool> HasB01E3CashProof(SqlConnection db, SqlTransaction tx, string tenant,
        string actor, Guid trip, Guid customer, Guid snapshot, Guid selection, Guid? outlet, string reference,
        decimal amount, CancellationToken ct)
    {
        if (!IsB01E3CashReference(reference) || !Guid.TryParseExact(reference[CashPrefix.Length..], "N", out Guid proposal)
            || reference != B01E3CashRef(proposal))
            return false;
        var s = new Session(db, tx, tenant, actor, ct);
        var cash = await CashSource(s, proposal);
        if (cash is null || cash.TripId != trip || cash.CustomerId != customer || cash.ShipToSnapshotId != snapshot
            || cash.SelectionId != selection || cash.OutletId != outlet || cash.ActorId != actor
            || cash.VerifiedAmount != amount || cash.VerificationStatus != "VERIFIED"
            || string.IsNullOrWhiteSpace(cash.VerifiedBy) || string.Equals(cash.VerifiedBy, actor, StringComparison.OrdinalIgnoreCase))
            return false;
        var approvals = (await db.QueryAsync<CheckerProof>(s.Sql("""
            SELECT CommandId,RequestHash FROM dbo.C1Command WITH(HOLDLOCK)
            WHERE TenantId=@Tenant AND ActorId=@Checker AND Kind='B01E3_CASH_VERIFY'
                AND ResultId=@Proposal AND HttpStatus=200 AND Code='APPLIED' AND HashVersion=1
            """, new { s.Tenant, Checker = cash.VerifiedBy, Proposal = proposal }))).ToArray();
        return approvals.Length == 1 && CryptographicOperations.FixedTimeEquals(approvals[0].RequestHash,
            WitnessHash(VerifyKind, new B01E3VerifyCashInput(approvals[0].CommandId, proposal, trip, customer, selection,
                snapshot, outlet, "VND", decimal.Truncate(amount), true)));
    }
}
