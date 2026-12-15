using System.Text.Json;
using Dapper;
using FmcgDms.Api.Persistence;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    [Fact]
    public void W3C_count_contract_is_exact_whole_VND_and_explicit()
    {
        Assert.True(App01dCashierUnloadService.ValidW3CCount(40000, 0, "VND", true));
        Assert.True(App01dCashierUnloadService.ValidW3CCount(40000, 39999, "VND", true));
        Assert.True(App01dCashierUnloadService.ValidW3CCount(40000, 41000, "VND", true));
        Assert.False(App01dCashierUnloadService.ValidW3CCount(40000, 40000, "VND", true));
        Assert.False(App01dCashierUnloadService.ValidW3CCount(40000, 39999, "USD", true));
        Assert.False(App01dCashierUnloadService.ValidW3CCount(40000, 39999, "VND", false));
        Assert.False(App01dCashierUnloadService.ValidW3CCount(40000, -1, "VND", true));
        Assert.False(App01dCashierUnloadService.ValidW3CCount(40000, 0.5m, "VND", true));
        // Existing D3 offers retain their exact decimal(19,4) amount; only the physical count is whole VND.
        Assert.True(App01dCashierUnloadService.ValidW3CCount(40000.5m, 0, "VND", true));
        Assert.False(App01dCashierUnloadService.ValidW3CCount(40000.00001m, 0, "VND", true));
    }

    // Reuse the already proven W3A ordinary owned trip, with 80,000 cash in
    // custody, and emit a separate receipt rather than alter the W3A oracle.
    private async Task VerifyW3CDiscrepancy(SqlScratchFixture scratch, TenantConnections connections,
        SqlConnection db, string tenant, Guid trip, string peer,string? trialCaseMode=null,string? trialClock=null,bool signedCaseHttp=false)
    {
        var observations = new List<object>();
        bool complete = false;
        string Next() => Guid.NewGuid().ToString("N");
        var service = new App01dCashierUnloadService(connections);
        var sales = Principal(tenant, SalesActor, "sales");
        var cashier = Principal(tenant, CashierActor, "cashier");
        const string assignee = "w3c-assignee";
        var args = new { Tenant = tenant, Trip = trip, Assignee = assignee };
        async Task<string> FinancialState() => string.Concat(await db.QueryAsync<string>(
            new CommandDefinition("""
                SELECT
                  (SELECT COUNT(*) FROM dbo.LedgerEffect WHERE TenantId=@Tenant) AS ledgerRows,
                  (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND LedgerKind='CUSTODY') AS custody,
                  (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND LedgerKind='FUND') AS fund,
                  (SELECT COUNT(*) FROM dbo.CashHandoverAcceptance WHERE TenantId=@Tenant AND TripId=@Trip) AS acceptance,
                  (SELECT COUNT(*) FROM dbo.CashReceipt WHERE TenantId=@Tenant AND TripId=@Trip) AS receipts,
                  (SELECT COUNT(*) FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant) AS arRows,
                  (SELECT COALESCE(SUM(OutstandingAmount),0) FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant) AS outstanding,
                  (SELECT COALESCE(SUM(OnHandBaseQuantity),0) FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant) AS stockQty,
                  (SELECT COALESCE(SUM(OnHandCostAmount),0) FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant) AS stockCost
                FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
                """, args, cancellationToken: ct)));
        try
        {
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy)
                VALUES(@Tenant,@Assignee,'trip_assignee',1,'W3C-fixture');
                INSERT dbo.App05TripOperator(TenantId,TripId,ActorId,IsActive)
                VALUES(@Tenant,@Trip,@Assignee,1);
                """, args, cancellationToken: ct));
            string peerBefore = await B01DSaleDigest(peer);
            var firstOffer = Applied(await service.OfferD3Async(sales,
                new(SalesActor, Next(), Next(), trip, 40000m), ct));
            Applied(await service.AcceptApp03CashAsync(cashier,
                new(CashierActor, Next(), Next(), trip, firstOffer, 40000m), ct));
            decimal offeredAmount = trialCaseMode is not null || tenant == "tenant-a" ? 40000m : 39999.5m;
            Guid offer = Applied(await service.OfferD3Async(sales,
                new(SalesActor, Next(), Next(), trip, offeredAmount), ct));

            var original = new B01E3CashDiscrepancyInput(CashierActor, Next(), Next(), trip,
                offer, offeredAmount, tenant == "tenant-a" ? 0m : 41000m,
                "VND", true, "W3C-count-proof", assignee, ClockExpired);
            var reportBefore = await service.D3Report(cashier, trip, ct);
            Assert.Equal(40000m, reportBefore.Custody);
            Assert.Equal(40000m, reportBefore.Fund);
            Assert.True(reportBefore.CanAccept);
            Assert.True(reportBefore.CashDiscrepancyEnabled);
            Assert.Contains(assignee, reportBefore.CashDiscrepancyAssignees);
            string before = await FinancialState();
            Rejected(await service.RecordW3CDiscrepancy(cashier,
                original with { CommandId = Next(), Counted = false }, ct), "W3C_DISCREPANCY_INPUT_INVALID");
            Rejected(await service.RecordW3CDiscrepancy(cashier,
                original with { CommandId = Next(), Assignee = "not-assigned" }, ct), "W3C_ASSIGNEE_NOT_IN_SCOPE");
            Rejected(await service.RecordW3CDiscrepancy(cashier,
                original with { CommandId = Next(), DueAt = ClockStart }, ct), "W3C_DUE_AT_INVALID");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RecordW3CDiscrepancy(sales,
                original with { ProducerId = SalesActor, CommandId = Next() }, ct));

            await db.ExecuteAsync(new CommandDefinition("""
                CREATE TRIGGER dbo.TR_W3C_TestRollback ON dbo.B01E3CashDiscrepancy AFTER INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    THROW 52094,'W3C injected atomic rollback.',1;
                END;
                """, cancellationToken: ct));
            try
            {
                var fault = await Assert.ThrowsAsync<SqlException>(() => service.RecordW3CDiscrepancy(cashier, original, ct));
                Assert.Equal(52094, fault.Number);
                Assert.Null(await service.D3Outcome(cashier, trip, original.ProducerId, original.CommandId, ct));
                Assert.Equal(0, await db.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM dbo.B01E3CashDiscrepancy WHERE TenantId=@Tenant AND TripId=@Trip",
                    args, cancellationToken: ct)));
                Assert.Equal(before, await FinancialState());
                observations.Add(new { stage = "rollback", sqlError = fault.Number, financialBefore = before,
                    financialAfter = await FinancialState() });
            }
            finally
            {
                await db.ExecuteAsync(new CommandDefinition("DROP TRIGGER dbo.TR_W3C_TestRollback",
                    cancellationToken: ct));
            }

            var contender = original with { CommandId = Next(), SourceNumber = Next() };
            var outcomes = await Task.WhenAll(service.RecordW3CDiscrepancy(cashier, original, ct),
                service.RecordW3CDiscrepancy(cashier, contender, ct));
            var winning = outcomes[0].Status == "APPLIED" ? original : contender;
            var applied = Assert.Single(outcomes, x => x.Status == "APPLIED");
            Rejected(Assert.Single(outcomes, x => x.Status == "REJECTED"), "CASH_HANDOVER_DISCREPANCY_OPEN");
            Guid caseId = Applied(applied);
            Assert.Equal("CASH_HANDOVER_DISCREPANCY_RECORDED", applied.OutcomeCode);
            var resumed = new App01dCashierUnloadService(connections);
            var lookup = await resumed.D3Outcome(cashier, trip, winning.ProducerId, winning.CommandId, ct);
            Assert.NotNull(lookup);
            Assert.Equal(caseId, lookup.SourceId);
            Assert.True((await resumed.RecordW3CDiscrepancy(cashier, winning, ct)).Replayed);
            Assert.Equal("CONFLICT", (await resumed.RecordW3CDiscrepancy(cashier,
                winning with { CountedAmount = winning.CountedAmount + 1m }, ct)).Status);
            Rejected(await resumed.AcceptApp03CashAsync(cashier,
                new(CashierActor, Next(), Next(), trip, offer, offeredAmount), ct), "CASH_HANDOVER_DISCREPANCY_OPEN");
            var report = await resumed.D3Report(cashier, trip, ct);
            Assert.False(report.CanAccept);
            Assert.Equal(offer, report.PendingOfferId);
            var recorded = Assert.IsType<B01E3CashDiscrepancyView>(report.CashDiscrepancy);
            Assert.Equal(caseId, recorded.CaseId);
            Assert.Equal(winning.CountedAmount, recorded.CountedAmount);
            Assert.Equal(offeredAmount, recorded.OfferedAmount);
            Assert.Equal(winning.CountedAmount - offeredAmount, recorded.Difference);
            Assert.Equal(assignee, recorded.Assignee);
            Assert.Equal(CashierActor, recorded.CountedBy);
            Assert.Equal("W3C-count-proof", recorded.EvidenceRef);
            string rawCase = string.Concat(await db.QueryAsync<string>(new CommandDefinition("""
                SELECT c.*,s.BusinessCommandId,s.ActorId,
                  (SELECT COUNT(*) FROM dbo.BusinessSourceLine l WHERE l.TenantId=c.TenantId AND l.BusinessSourceId=c.CaseId) AS postingLines
                FROM dbo.B01E3CashDiscrepancy c
                JOIN dbo.BusinessSource s ON s.TenantId=c.TenantId AND s.Id=c.CaseId
                WHERE c.TenantId=@Tenant AND c.TripId=@Trip
                FOR JSON PATH, INCLUDE_NULL_VALUES
                """, args, cancellationToken: ct)));
            using var rows = JsonDocument.Parse(rawCase);
            var row = Assert.Single(rows.RootElement.EnumerateArray());
            Assert.Equal(caseId, row.GetProperty("CaseId").GetGuid());
            Assert.Equal(offer, row.GetProperty("OfferId").GetGuid());
            Assert.Equal(offeredAmount, row.GetProperty("OfferedAmount").GetDecimal());
            Assert.Equal(winning.CountedAmount, row.GetProperty("CountedAmount").GetDecimal());
            Assert.Equal(0, row.GetProperty("postingLines").GetInt32());
            var immutable = await Assert.ThrowsAsync<SqlException>(() => db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.B01E3CashDiscrepancy SET CountedAmount=CountedAmount+1
                WHERE TenantId=@Tenant AND TripId=@Trip
                """, args, cancellationToken: ct)));
            Assert.Equal(52091, immutable.Number);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resumed.D3Outcome(
                Principal(tenant == "tenant-a" ? "tenant-b" : "tenant-a", CashierActor, "cashier"),
                trip, winning.ProducerId, winning.CommandId, ct));
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.App02ActorRoleGrant SET IsActive=0
                WHERE TenantId=@Tenant AND ActorId=@Cashier AND RoleCode='cashier'
                """, new { Tenant = tenant, Cashier = CashierActor }, cancellationToken: ct));
            try
            {
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resumed.D3Outcome(
                    cashier, trip, winning.ProducerId, winning.CommandId, ct));
            }
            finally
            {
                await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.App02ActorRoleGrant SET IsActive=1
                    WHERE TenantId=@Tenant AND ActorId=@Cashier AND RoleCode='cashier'
                    """, new { Tenant = tenant, Cashier = CashierActor }, cancellationToken: ct));
            }
            string after = await FinancialState();
            string peerAfter = await B01DSaleDigest(peer);
            Assert.Equal(before, after);
            Assert.Equal(peerBefore, peerAfter);
            observations.Add(new { stage = "case", firstOffer, offer, caseId, commandId = winning.CommandId,
                count = winning.CountedAmount, rawCase, financialBefore = before, financialAfter = after,
                peerBefore, peerAfter, immutableSqlError = immutable.Number,
                race = outcomes.Select(x => new { x.Status, x.OutcomeCode, x.ReasonCode }).ToArray() });
            // Separate append-only work evidence; retain the original CASE receipt and
            // its unchanged financial snapshot. No approval here is a cash acceptance.
            const string makerActor = "w3c-supervisor";
            const string checkerActor = "w3c-checker";
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy)
                VALUES(@Tenant,@Maker,'cashier_supervisor',1,'W3C-work-fixture'),
                    (@Tenant,@Checker,'case_checker',1,'W3C-work-fixture');
                INSERT dbo.App05TripOperator(TenantId,TripId,ActorId,IsActive)
                VALUES(@Tenant,@Trip,@Maker,1),(@Tenant,@Trip,@Checker,1);
                """,new { Tenant=tenant,Trip=trip,Maker=makerActor,Checker=checkerActor },cancellationToken:ct));
            var worker = Principal(tenant,assignee,"trip_assignee");
            var maker = Principal(tenant,makerActor,"cashier_supervisor");
            var checker = Principal(tenant,checkerActor,"case_checker");
            var assigned = Assert.Single(await B01E3W3CCaseWork.List(connections,worker,ct));
            Assert.Equal(caseId,assigned.Original.CaseId);
            Assert.True(assigned.CanReport);
            Assert.False(assigned.CanApprove);
            var work = new W3CCaseWorkInput(Guid.NewGuid(),trip,caseId,B01E3W3CCaseWork.Report,null,
                "Independent investigation evidence", "W3C-investigation");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>B01E3W3CCaseWork.Record(connections,cashier,work,ct));
            var reported = await B01E3W3CCaseWork.Record(connections,worker,work,ct);
            Assert.Equal("APPLIED",reported.Status);
            Assert.NotNull(reported.ActionId);
            Assert.True((await B01E3W3CCaseWork.Record(connections,worker,work,ct)).Replayed);
            Assert.Equal("CONFLICT",(await B01E3W3CCaseWork.Record(connections,worker,
                work with { Reason="Changed original" },ct)).Status);
            Assert.Equal(reported.ActionId,(await B01E3W3CCaseWork.Lookup(connections,worker,trip,caseId,work.CommandId,ct))?.ActionId);
            if (trialCaseMode is not null)
            {
                await VerifyE4CaseWorkCandidate(scratch,db,tenant,trip,peer,caseId,reported.ActionId!.Value,
                    trialCaseMode,trialClock!,FinancialState,signedCaseHttp);
                complete=true;
                return;
            }
            var proposal = new W3CCaseWorkInput(Guid.NewGuid(),trip,caseId,B01E3W3CCaseWork.Propose,reported.ActionId,
                "Request a fresh exact recount, no posting", "W3C-recount-proposal");
            var proposed = await B01E3W3CCaseWork.Record(connections,maker,proposal,ct);
            W3CCaseWorkResult? approved = null;
            if (offeredAmount==decimal.Truncate(offeredAmount))
            {
                Assert.Equal("APPLIED",proposed.Status);
                var approval = new W3CCaseWorkInput(Guid.NewGuid(),trip,caseId,B01E3W3CCaseWork.Approve,proposed.ActionId,
                    "Independent approval of recount only", "W3C-recount-approval");
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>B01E3W3CCaseWork.Record(connections,maker,approval,ct));
                await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.App02ActorRoleGrant SET IsActive=0
                    WHERE TenantId=@Tenant AND ActorId=@Maker AND RoleCode='cashier_supervisor'
                    """,new { Tenant=tenant,Maker=makerActor },cancellationToken:ct));
                try
                {
                    Assert.Equal("REJECTED",(await B01E3W3CCaseWork.Record(connections,checker,approval,ct)).Status);
                }
                finally
                {
                    await db.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.App02ActorRoleGrant SET IsActive=1
                        WHERE TenantId=@Tenant AND ActorId=@Maker AND RoleCode='cashier_supervisor'
                        """,new { Tenant=tenant,Maker=makerActor },cancellationToken:ct));
                }
                approved = await B01E3W3CCaseWork.Record(connections,checker,approval,ct);
                Assert.Equal("APPLIED",approved.Status);
                Assert.True((await B01E3W3CCaseWork.Record(connections,checker,approval,ct)).Replayed);
                Assert.Equal("RECOUNT_APPROVED_NOT_RECEIVED",Assert.Single(
                    await B01E3W3CCaseWork.List(connections,checker,ct)).State);
            }
            else Assert.Equal("REJECTED",proposed.Status);
            var reopened = await service.D3Report(cashier,trip,ct);
            Assert.False(reopened.CanAccept);
            Assert.Equal(caseId,reopened.CashDiscrepancy?.CaseId);
            Rejected(await service.AcceptApp03CashAsync(cashier,
                new(CashierActor,Next(),Next(),trip,offer,offeredAmount),ct),"CASH_HANDOVER_DISCREPANCY_OPEN");
            Assert.Equal(after,await FinancialState());
            Assert.Equal(peerAfter,await B01DSaleDigest(peer));
            var actionImmutable=await Assert.ThrowsAsync<SqlException>(()=>db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.B01E3CashDiscrepancyAction SET Reason=N'changed' WHERE TenantId=@Tenant AND CaseId=@Case
                """,new { Tenant=tenant,Case=caseId },cancellationToken:ct)));
            Assert.Equal(52095,actionImmutable.Number);
            var finalWork=Assert.Single(await B01E3W3CCaseWork.List(connections,worker,ct));
            Assert.Equal(offeredAmount==decimal.Truncate(offeredAmount)?3:1,finalWork.History.Length);
            observations.Add(new { stage="assigned-investigation-disposition", reported, proposed, approved,
                finalWork, financialBefore=after, financialAfter=await FinancialState(),
                peerBefore=peerAfter, peerAfter=await B01DSaleDigest(peer), immutableSqlError=actionImmutable.Number });
            if (approved?.ActionId is Guid approvalId)
            {
                W3CRecountInput Count(Guid approval,decimal actual,string evidence) =>
                    new(CashierActor,Next(),Next(),trip,offer,caseId,approval,offeredAmount,actual,"VND",true,evidence);
                var mismatch = Count(approvalId,39999m,"W3C-recount-still-mismatch");
                Assert.Equal(approvalId,(await service.D3Report(cashier,trip,ct)).CashDiscrepancy?.RecountApprovalId);
                var still = await service.RecountW3C(cashier,mismatch,ct);
                Assert.Equal("CASH_HANDOVER_RECOUNT_MISMATCH_RECORDED",still.OutcomeCode);
                Assert.True((await service.RecountW3C(cashier,mismatch,ct)).Replayed);
                Assert.Equal("CONFLICT",(await service.RecountW3C(cashier,
                    mismatch with { CountedAmount=39998m },ct)).Status);
                Assert.Equal("RECOUNT_MISMATCH",Assert.Single(await B01E3W3CCaseWork.List(connections,worker,ct)).State);
                Assert.Null((await service.D3Report(cashier,trip,ct)).CashDiscrepancy?.RecountApprovalId);
                Rejected(await service.RecountW3C(cashier,Count(approvalId,offeredAmount,"W3C-used-approval"),ct),
                    "W3C_RECOUNT_APPROVAL_OR_EVIDENCE_INVALID");
                Assert.Equal(after,await FinancialState());
                var report2=await B01E3W3CCaseWork.Record(connections,worker,work with
                    { CommandId=Guid.NewGuid(),Reason="New investigation after mismatch",EvidenceRef="W3C-new-report" },ct);
                var proposal2=await B01E3W3CCaseWork.Record(connections,maker,proposal with
                    { CommandId=Guid.NewGuid(),ParentId=report2.ActionId,EvidenceRef="W3C-new-proposal" },ct);
                var approval2=await B01E3W3CCaseWork.Record(connections,checker,new(Guid.NewGuid(),trip,caseId,
                    B01E3W3CCaseWork.Approve,proposal2.ActionId,"Approve fresh count only","W3C-new-approval"),ct);
                Assert.Equal("APPLIED",approval2.Status);
                Guid newApproval=approval2.ActionId!.Value;
                await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.App02ActorRoleGrant SET IsActive=0
                    WHERE TenantId=@Tenant AND ActorId=@Checker AND RoleCode='case_checker'
                    """,new { Tenant=tenant,Checker=checkerActor },cancellationToken:ct));
                try
                {
                    Rejected(await service.RecountW3C(cashier,Count(newApproval,offeredAmount,"W3C-revoked-checker"),ct),
                        "W3C_RECOUNT_APPROVAL_OR_EVIDENCE_INVALID");
                }
                finally
                {
                    await db.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.App02ActorRoleGrant SET IsActive=1
                        WHERE TenantId=@Tenant AND ActorId=@Checker AND RoleCode='case_checker'
                        """,new { Tenant=tenant,Checker=checkerActor },cancellationToken:ct));
                }
                var exact=Count(newApproval,offeredAmount,"W3C-actual-exact-count");
                Rejected(await service.RecountW3C(cashier,exact with { CommandId=Next(),Counted=false },ct),
                    "W3C_RECOUNT_INPUT_INVALID");
                Assert.Equal(after,await FinancialState());
                var accepted=await service.RecountW3C(cashier,exact,ct);
                Guid acceptance=Applied(accepted);
                Assert.Equal("CASH_HANDOVER_ACCEPTED",accepted.OutcomeCode);
                Assert.True((await service.RecountW3C(cashier,exact,ct)).Replayed);
                Assert.Equal(acceptance,(await service.D3Outcome(cashier,trip,exact.ProducerId,exact.CommandId,ct))?.SourceId);
                var finalReport=await service.D3Report(cashier,trip,ct);
                Assert.Null(finalReport.PendingOfferId);
                Assert.Equal(0m,finalReport.Custody);
                Assert.Equal(80000m,finalReport.Fund);
                string final=await FinancialState();
                using var beforeDoc=JsonDocument.Parse(after);
                using var finalDoc=JsonDocument.Parse(final);
                var beforeState=beforeDoc.RootElement; var finalState=finalDoc.RootElement;
                foreach(string key in new[]{"receipts","arRows","outstanding","stockQty","stockCost"})
                    Assert.Equal(beforeState.GetProperty(key).GetDecimal(),finalState.GetProperty(key).GetDecimal());
                Assert.Equal(beforeState.GetProperty("ledgerRows").GetInt32()+2,finalState.GetProperty("ledgerRows").GetInt32());
                Assert.Equal(beforeState.GetProperty("acceptance").GetInt32()+1,finalState.GetProperty("acceptance").GetInt32());
                string proof=string.Concat(await db.QueryAsync<string>(new CommandDefinition("""
                    SELECT r.*,a.AcceptedAmount,a.EvidenceRef AS AcceptanceEvidence,
                      (SELECT COUNT(*) FROM dbo.BusinessSourceLine l WHERE l.TenantId=r.TenantId AND l.BusinessSourceId=r.SourceId) AS PostingLines
                    FROM dbo.B01E3CashDiscrepancyRecount r LEFT JOIN dbo.CashHandoverAcceptance a
                      ON a.TenantId=r.TenantId AND a.Id=r.SourceId
                    WHERE r.TenantId=@Tenant AND r.CaseId=@Case ORDER BY r.RecordedAt,r.SourceKind
                    FOR JSON PATH,INCLUDE_NULL_VALUES
                    """,new { Tenant=tenant,Case=caseId },cancellationToken:ct)));
                using var proofs=JsonDocument.Parse(proof);
                var rows2=proofs.RootElement.EnumerateArray().ToArray();
                Assert.Equal(2,rows2.Length);
                var nonposting=Assert.Single(rows2,x=>x.GetProperty("SourceKind").GetString()=="CASH_HANDOVER_RECOUNT_MISMATCH");
                Assert.Equal(0,nonposting.GetProperty("PostingLines").GetInt32());
                var posting=Assert.Single(rows2,x=>x.GetProperty("SourceKind").GetString()=="CASH_HANDOVER_ACCEPT");
                Assert.Equal(acceptance,posting.GetProperty("SourceId").GetGuid());
                Assert.Equal(offeredAmount,posting.GetProperty("AcceptedAmount").GetDecimal());
                Assert.Equal(1,posting.GetProperty("PostingLines").GetInt32());
                Assert.Equal(peerAfter,await B01DSaleDigest(peer));
                Assert.Equal("ACCEPTED",Assert.Single(await B01E3W3CCaseWork.List(connections,worker,ct)).State);
                observations.Add(new { stage="approved-physical-recount", still, accepted, proof,
                    financialBefore=after,financialAfter=final,peerBefore=peerAfter,peerAfter=await B01DSaleDigest(peer) });
            }
            complete = true;
        }
        finally
        {
            if (trialCaseMode is null)
                await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory, "b01e3-w3c-" + tenant,
                new { schema = "B01E3_W3C_DISCREPANCY_SQL_V1",
                    sourceHeadSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA")
                        ?? Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"), attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    fixtureNonce = scratch.Nonce, tenant, complete, observations }, CancellationToken.None);
        }
    }
}
