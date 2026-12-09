using System.Security.Claims;
using System.Text.Json.Serialization;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record W3CRecountInput(string ProducerId,string CommandId,string SourceNumber,Guid TripId,
    Guid OfferId,Guid CaseId,Guid ApprovalId,decimal ExpectedOfferedAmount,decimal CountedAmount,
    string Currency,bool Counted,string EvidenceRef) : IApp01aCommand;

public sealed partial class App01dCashierUnloadService
{
    private const string W3CRecountMismatchKind = "CASH_HANDOVER_RECOUNT_MISMATCH";

    internal Task<BusinessCommandOutcome> RecountW3C(ClaimsPrincipal user,W3CRecountInput input,CancellationToken ct)
    {
        if (!B01E3W3CCaseWork.Enabled(connections)
            || !string.Equals(input.ProducerId,App02a3Sql.Actor(user),StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Owned ordinary W3C signed cashier required.");
        return ExecuteAsync(user,input,"B01E3_W3C_RECOUNT","cashier",input.TripId,
            [("TripId",input.TripId.ToString("N")),("OfferId",input.OfferId.ToString("N")),
             ("CaseId",input.CaseId.ToString("N")),("ApprovalId",input.ApprovalId.ToString("N")),
             ("ExpectedOfferedAmount",CommandPayloadHash.Decimal(input.ExpectedOfferedAmount)),
             ("CountedAmount",CommandPayloadHash.Decimal(input.CountedAmount)),
             ("Currency",input.Currency??""),("Counted",input.Counted?"true":"false"),
             ("EvidenceRef",input.EvidenceRef??"")],RecountW3CCore,ct,d3:true);
    }

    private static async Task<BusinessCommandOutcome> RecountW3CCore(SqlConnection db,SqlTransaction tx,
        string tenant,string actor,Guid command,W3CRecountInput input,CancellationToken ct)
    {
        if (input.CaseId==Guid.Empty || input.OfferId==Guid.Empty || input.ApprovalId==Guid.Empty
            || !input.Counted || input.Currency!="VND"
            || input.CountedAmount<0 || input.CountedAmount>999_999_999_999_999m
            || input.CountedAmount!=decimal.Truncate(input.CountedAmount)
            || input.ExpectedOfferedAmount<=0 || input.ExpectedOfferedAmount>999_999_999_999_999m
            || input.ExpectedOfferedAmount!=decimal.Truncate(input.ExpectedOfferedAmount)
            || !ValidKey(input.EvidenceRef,256))
            return BusinessCommandOutcome.Rejected("W3C_RECOUNT_INPUT_INVALID");
        var approval=await B01E3W3CCaseWork.ReadRecountApproval(db,tx,tenant,input.TripId,input.CaseId,actor,ct);
        if (approval is null || approval.ApprovalId!=input.ApprovalId || approval.OfferId!=input.OfferId
            || approval.OfferedAmount!=input.ExpectedOfferedAmount
            || string.Equals(approval.OriginalEvidence,input.EvidenceRef,StringComparison.OrdinalIgnoreCase)
            || await db.ExecuteScalarAsync<int>(Sql("""
                SELECT COUNT(*) FROM dbo.B01E3CashDiscrepancyRecount WITH(UPDLOCK,HOLDLOCK)
                WHERE TenantId=@Tenant AND EvidenceRef=@Evidence
                """,new { Tenant=tenant,Evidence=input.EvidenceRef },tx,ct))!=0)
            return BusinessCommandOutcome.Rejected("W3C_RECOUNT_APPROVAL_OR_EVIDENCE_INVALID");

        if (input.CountedAmount==input.ExpectedOfferedAmount)
            return await AcceptCore(db,tx,tenant,actor,command,
                new AcceptCashHandoverCommand(input.ProducerId,input.CommandId,input.SourceNumber,
                    input.TripId,input.OfferId,"APP03-COUNT-"+command.ToString("N")),
                true,ct,input.CountedAmount,discrepancyFence:true,recount:input);

        if (await SourceUsed(db,tx,tenant,W3CRecountMismatchKind,input.SourceNumber,ct))
            return BusinessCommandOutcome.Rejected("SOURCE_ALREADY_USED");
        Guid source=Guid.NewGuid();
        await db.ExecuteAsync(Sql($"""
            INSERT dbo.BusinessSource(Id,TenantId,BusinessCommandId,SourceKind,SourceNumber,ActorId,TripId,OccurredAtUtc)
            VALUES(@Source,@Tenant,@Command,N'CASH_HANDOVER_RECOUNT_MISMATCH',@Number,@Actor,@Trip,{App02c6Clock.SqlUtcNow})
            """,new { Source=source,Tenant=tenant,Command=command,Number=input.SourceNumber,Actor=actor,Trip=input.TripId },tx,ct));
        await InsertRecountProof(db,tx,tenant,actor,source,input,W3CRecountMismatchKind,null,ct);
        return BusinessCommandOutcome.Applied("CASH_HANDOVER_RECOUNT_MISMATCH_RECORDED",source);
    }

    private static Task<int> InsertRecountProof(SqlConnection db,SqlTransaction tx,string tenant,string actor,
        Guid source,W3CRecountInput input,string sourceKind,string? verifiedCountRef,CancellationToken ct) =>
        db.ExecuteAsync(Sql($"""
            INSERT dbo.B01E3CashDiscrepancyRecount(TenantId,CaseId,ApprovalId,SourceId,TripId,OfferId,
                SourceKind,OfferedAmount,CountedAmount,CountedBy,EvidenceRef,VerifiedCountRef,RecordedAt)
            VALUES(@Tenant,@CaseId,@ApprovalId,@Source,@TripId,@OfferId,@Kind,@ExpectedOfferedAmount,@CountedAmount,
                @Actor,@EvidenceRef,@Verified,TODATETIMEOFFSET({App02c6Clock.SqlUtcNow},'+00:00'))
            """,new { Tenant=tenant,input.CaseId,input.ApprovalId,Source=source,input.TripId,input.OfferId,
                Kind=sourceKind,input.ExpectedOfferedAmount,input.CountedAmount,Actor=actor,input.EvidenceRef,
                Verified=verifiedCountRef },tx,ct));
}
