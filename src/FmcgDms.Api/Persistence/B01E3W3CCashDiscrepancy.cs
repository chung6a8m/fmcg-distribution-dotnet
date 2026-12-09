using System.Security.Claims;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record B01E3CashDiscrepancyInput(
    string ProducerId, string CommandId, string SourceNumber, Guid TripId,
    Guid OfferId, decimal ExpectedOfferedAmount, decimal CountedAmount,
    string Currency, bool Counted, string EvidenceRef, string Assignee, string DueAt) : IApp01aCommand;

internal sealed record B01E3CashDiscrepancyView(Guid CaseId, Guid OfferId,
    decimal OfferedAmount, decimal CountedAmount, decimal Difference,
    string CountedBy, string EvidenceRef, string Assignee, DateTimeOffset DueAt,
    DateTimeOffset RecordedAt)
{
    public Guid? RecountApprovalId { get; init; }
    public B01E3W3CCaseWork.RecountRow? LatestRecount { get; init; }
}

public sealed partial class App01dCashierUnloadService
{
    private const string W3CCaseKind = "CASH_HANDOVER_DISCREPANCY";

    internal static bool ValidW3CCount(decimal offered, decimal counted, string? currency, bool confirmed) =>
        confirmed && currency == "VND"
        && offered > 0 && offered <= 999_999_999_999_999m && offered == decimal.Round(offered, 4)
        && counted >= 0 && counted <= 999_999_999_999_999m && counted == decimal.Truncate(counted)
        && counted != offered;

    internal Task<BusinessCommandOutcome> RecordW3CDiscrepancy(ClaimsPrincipal principal,
        B01E3CashDiscrepancyInput request, CancellationToken ct)
    {
        if (!connections.UsesOwnerB01Warehouse || !connections.UsesApp05Successor
            || !connections.UsesApp03Settlement || !connections.UsesApp02d3)
            throw new UnauthorizedAccessException("W3C requires the owned ordinary synthetic successor.");
        string actor = App02a3Sql.Actor(principal);
        if (!string.Equals(request.ProducerId, actor, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("W3C requires the signed cashier producer.");

        return ExecuteAsync(principal, request, "B01E3_W3C_DISCREPANCY", "cashier", request.TripId,
            [("TripId", request.TripId.ToString("N")),
             ("OfferId", request.OfferId.ToString("N")),
             ("ExpectedOfferedAmount", CommandPayloadHash.Decimal(request.ExpectedOfferedAmount)),
             ("CountedAmount", CommandPayloadHash.Decimal(request.CountedAmount)),
             ("Currency", request.Currency ?? ""), ("Counted", request.Counted ? "true" : "false"),
             ("EvidenceRef", request.EvidenceRef ?? ""), ("Assignee", request.Assignee ?? ""),
             ("DueAt", request.DueAt ?? "")],
            RecordW3CCore, ct, d3: true);
    }

    private static async Task<BusinessCommandOutcome> RecordW3CCore(
        SqlConnection db, SqlTransaction tx, string tenant, string actor,
        Guid command, B01E3CashDiscrepancyInput req, CancellationToken ct)
    {
        // ExecuteAsync supplies live cashier role, current D3 assignment,
        // shared command and trip locks, one Serializable transaction.
        if (req.OfferId == Guid.Empty
            || !ValidW3CCount(req.ExpectedOfferedAmount, req.CountedAmount, req.Currency, req.Counted)
            || !ValidKey(req.EvidenceRef, 256) || !ValidKey(req.Assignee, 128)
            || !App05CloseReadiness.TryDueAt(req.DueAt, out var due))
            return BusinessCommandOutcome.Rejected("W3C_DISCREPANCY_INPUT_INVALID");

        var trip = await FindTrip(db, tx, tenant, req.TripId, ct);
        if (trip is null || trip.Status is not ("PREPARED" or "IN_PROGRESS")
            || trip.VehicleKind != "VEHICLE" || !trip.VehicleActive)
            return BusinessCommandOutcome.Rejected("TRIP_NOT_ELIGIBLE");

        var offer = await db.QuerySingleOrDefaultAsync<OfferScope>(Sql("""
            SELECT o.Id,o.TripId,o.OfferedAmount,o.OfferedBy,o.SourceKind,
                (SELECT COUNT(*) FROM dbo.BusinessSourceLine sl WITH(HOLDLOCK)
                    WHERE sl.TenantId=o.TenantId AND sl.Id=o.SourceLineId
                    AND sl.BusinessSourceId=o.Id AND sl.Amount=o.OfferedAmount
                    AND sl.SkuId IS NULL AND sl.BaseQuantity IS NULL) SourceLines
            FROM dbo.CashHandoverOffer o WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.BusinessSource s WITH(HOLDLOCK) ON s.TenantId=o.TenantId AND s.Id=o.Id
            JOIN dbo.D3CommandScope scope WITH(HOLDLOCK) ON scope.TenantId=s.TenantId
                AND scope.CommandRowId=s.BusinessCommandId AND scope.TripId=s.TripId AND scope.RoleCode='sales'
            WHERE o.TenantId=@Tenant AND o.TripId=@Trip AND o.Id=@Offer
            """, new { Tenant=tenant, Trip=req.TripId, Offer=req.OfferId },tx,ct));
        if (offer is null || offer.SourceLines != 1 || offer.SourceKind != "CASH_HANDOVER_OFFER")
            return BusinessCommandOutcome.Rejected("OFFER_NOT_FOUND_OR_INVALID");
        if (string.Equals(offer.OfferedBy, actor, StringComparison.OrdinalIgnoreCase))
            return BusinessCommandOutcome.Rejected("CASHIER_MUST_BE_INDEPENDENT");
        if (offer.OfferedAmount != req.ExpectedOfferedAmount)
            return BusinessCommandOutcome.Rejected("W3C_OFFER_AMOUNT_CHANGED");
        if (await db.ExecuteScalarAsync<int>(Sql("""
            SELECT COUNT(*) FROM dbo.CashHandoverAcceptance WITH(UPDLOCK,HOLDLOCK)
            WHERE TenantId=@Tenant AND OfferId=@Offer
            """, new { Tenant=tenant, Offer=req.OfferId },tx,ct)) != 0)
            return BusinessCommandOutcome.Rejected("OFFER_ALREADY_ACCEPTED");
        if (await HasW3CDiscrepancy(db,tx,tenant,req.OfferId,ct))
            return BusinessCommandOutcome.Rejected("CASH_HANDOVER_DISCREPANCY_OPEN");
        if (await SourceUsed(db,tx,tenant,W3CCaseKind,req.SourceNumber,ct))
            return BusinessCommandOutcome.Rejected("SOURCE_ALREADY_USED");

        if (!(await W3CAssignees(db,tx,tenant,req.TripId,ct)).Contains(req.Assignee,StringComparer.Ordinal))
            return BusinessCommandOutcome.Rejected("W3C_ASSIGNEE_NOT_IN_SCOPE");
        var now = await db.ExecuteScalarAsync<DateTimeOffset>(Sql(
            $"SELECT TODATETIMEOFFSET({App02c6Clock.SqlUtcNow},'+00:00')",null,tx,ct));
        if (due <= now)
            return BusinessCommandOutcome.Rejected("W3C_DUE_AT_INVALID");

        decimal custody = await Custody(db,tx,tenant,req.TripId,ct);
        if (!await ReconcileCustody(db,tx,tenant,req.TripId,custody,ct))
            return BusinessCommandOutcome.Rejected("CUSTODY_SOURCE_DRIFT");
        if (custody < offer.OfferedAmount)
            return BusinessCommandOutcome.Rejected("CUSTODY_INSUFFICIENT");

        Guid caseId = Guid.NewGuid();
        await db.ExecuteAsync(Sql("""
            INSERT dbo.BusinessSource(Id,TenantId,BusinessCommandId,SourceKind,
                SourceNumber,ActorId,TripId,OccurredAtUtc)
            VALUES(@Case,@Tenant,@Command,N'CASH_HANDOVER_DISCREPANCY',@Number,@Actor,@Trip,@Occurred);
            INSERT dbo.B01E3CashDiscrepancy(TenantId,CaseId,TripId,OfferId,OfferedAmount,CountedAmount,
                CountedBy,EvidenceRef,Assignee,DueAt,RecordedAt)
            VALUES(@Tenant,@Case,@Trip,@Offer,@Offered,@Counted,@Actor,@Evidence,@Assignee,@Due,@Now);
            """, new { Case=caseId,Tenant=tenant,Command=command,Number=req.SourceNumber,
                Actor=actor,Trip=req.TripId,Offer=req.OfferId,Offered=offer.OfferedAmount,
                Counted=req.CountedAmount,Evidence=req.EvidenceRef,req.Assignee,Due=due,
                Now=now,Occurred=now.UtcDateTime },tx,ct));
        return BusinessCommandOutcome.Applied("CASH_HANDOVER_DISCREPANCY_RECORDED",caseId);
    }

    private static Task<bool> HasW3CDiscrepancy(SqlConnection db, SqlTransaction tx, string tenant,
        Guid offer, CancellationToken ct) => db.ExecuteScalarAsync<bool>(Sql("""
            SELECT CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM dbo.B01E3CashDiscrepancy WITH(UPDLOCK,HOLDLOCK)
                WHERE TenantId=@Tenant AND OfferId=@Offer) THEN 1 ELSE 0 END)
            """,new { Tenant=tenant,Offer=offer },tx,ct));

    private static Task<B01E3CashDiscrepancyView?> ReadW3CDiscrepancy(SqlConnection db, SqlTransaction tx,
        string tenant, Guid trip, Guid offer, CancellationToken ct) =>
        db.QuerySingleOrDefaultAsync<B01E3CashDiscrepancyView>(Sql("""
            SELECT CaseId,OfferId,OfferedAmount,CountedAmount,CountedAmount-OfferedAmount AS Difference,
                CountedBy,EvidenceRef,Assignee,DueAt,RecordedAt
            FROM dbo.B01E3CashDiscrepancy WITH(HOLDLOCK)
            WHERE TenantId=@Tenant AND TripId=@Trip AND OfferId=@Offer
            """,new { Tenant=tenant,Trip=trip,Offer=offer },tx,ct));

    private static async Task<string[]> W3CAssignees(SqlConnection db, SqlTransaction tx, string tenant,
        Guid trip, CancellationToken ct) => (await db.QueryAsync<string>(Sql("""
            SELECT o.ActorId FROM dbo.App05TripOperator o WITH(HOLDLOCK)
            JOIN dbo.App02ActorRoleGrant g WITH(HOLDLOCK) ON g.TenantId=o.TenantId
                AND g.ActorId COLLATE Latin1_General_100_BIN2=o.ActorId
                AND g.RoleCode='trip_assignee' AND g.IsActive=1
            WHERE o.TenantId=@Tenant AND o.TripId=@Trip AND o.IsActive=1
            ORDER BY o.ActorId
            """,new { Tenant=tenant,Trip=trip },tx,ct))).ToArray();
}
