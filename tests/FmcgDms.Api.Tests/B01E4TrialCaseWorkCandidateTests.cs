using System.Text.Json;
using System.Security.Claims;
using Dapper;
using FmcgDms.Api.Persistence;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    [Fact]
    public void E4_case_work_token_route_allowlist_is_exact_and_default_off()
    {
        string[] prep=[App03TrialCaseIdentity.MakerPurpose];
        string[] work=[App03TrialCaseIdentity.WorkMakerPurpose];
        const string session="/api/synthetic/app03/session";
        const string list="/api/synthetic/app02d3/case-work";
        string lookup=$"{list}/{Guid.NewGuid():D}/{Guid.NewGuid():D}/commands/{Guid.NewGuid():D}";
        Assert.True(App03TrialCaseIdentity.AllowsRequest(prep,"GET",session,false));
        Assert.False(App03TrialCaseIdentity.AllowsRequest(prep,"GET",list,true));
        Assert.False(App03TrialCaseIdentity.AllowsRequest(prep,"POST",list+"/actions",true));
        Assert.False(App03TrialCaseIdentity.AllowsRequest(work,"GET",session,false));
        Assert.False(App03TrialCaseIdentity.AllowsRequest(work,"POST",list+"/actions",false));
        Assert.True(App03TrialCaseIdentity.AllowsRequest(work,"GET",session,true));
        Assert.True(App03TrialCaseIdentity.AllowsRequest(work,"GET",list,true));
        Assert.True(App03TrialCaseIdentity.AllowsRequest(work,"POST",list+"/actions",true));
        Assert.True(App03TrialCaseIdentity.AllowsRequest(work,"GET",lookup,true));
        foreach (var path in new[] {list+"/",list+"/actions",lookup+"/extra",
            list+"/not-a-guid/not-a-guid/commands/not-a-guid",
            "/api/synthetic/app02d3/offer","/api/synthetic/app02d3/discrepancy",
            "/api/synthetic/app02d3/accept","/api/synthetic/app02d3/recount",
            "/api/synthetic/app03/owner-overview","/api/synthetic/app03/handoff"})
        {
            Assert.False(App03TrialCaseIdentity.AllowsRequest(work,"GET",path,true));
            if(path!=list+"/actions")
                Assert.False(App03TrialCaseIdentity.AllowsRequest(work,"POST",path,true));
        }
        Assert.False(App03TrialCaseIdentity.AllowsRequest(work,"POST",lookup,true));
        Assert.False(App03TrialCaseIdentity.AllowsRequest(work,"GET",session.ToUpperInvariant(),true));
        Assert.False(App03TrialCaseIdentity.AllowsRequest([work[0],"cashier_supervisor"],"GET",list,true));
        Assert.False(App03TrialCaseIdentity.AllowsRequest([work[0],work[0]],"GET",list,true));
    }

    // The preceding W3C service fixture creates a real discrepancy and report.
    // Only local ownership/admission/provisioning metadata below is scratch setup.
    // The candidate connection has NO warehouse qualification or verifier authority.
    // This is direct service/SQL scope coverage, not signed HTTP or product admission.
    private async Task VerifyE4CaseWorkCandidate(SqlScratchFixture scratch,SqlConnection db,
        string tenant,Guid trip,string peer,Guid caseId,Guid reportId,string mode,string clock,
        Func<Task<string>> financialState,bool signedHttp=false)
    {
        string source=Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA")
            ?? Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? new string('a',40);
        if(source.Length!=40 || !source.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new InvalidOperationException("Expected exact fixture source SHA.");
        var steps=new List<object>();
        var checkpoints=new List<object>();
        var httpRequests=new List<object>();
        var issued=new List<object>();
        bool complete=false;
        string makerActor="trial-case-maker-"+trip.ToString("N");
        string checkerActor="trial-case-checker-"+trip.ToString("N");
        string peerTenant=tenant=="tenant-a"?"tenant-b":"tenant-a";
        string initialClock=await File.ReadAllTextAsync(clock,ct);
        try
        {
            // A new marker is never installed on an existing Owner session.
            // These databases are freshly created by the nonce-owned W3A test fixture.
            foreach(var (id,cs) in new[]{("tenant-a",scratch.TenantAConnectionString),
                ("tenant-b",scratch.TenantBConnectionString)})
            {
                await using var owned=new SqlConnection(cs);
                await owned.ExecuteAsync(new CommandDefinition("""
                    IF NOT EXISTS(SELECT 1 FROM dbo.LocalDemoOwner WHERE RunId=@RunId)
                        OR NOT EXISTS(SELECT 1 FROM dbo.App00ScratchMarker WHERE Nonce=@RunId)
                        OR NOT EXISTS(SELECT 1 FROM dbo.AppTenantBinding WHERE Slot=1 AND TenantId=@Tenant)
                        THROW 51946,'Candidate fixture ownership mismatch.',1;
                    CREATE TABLE dbo.LocalApp03Session(RunId char(32) PRIMARY KEY,TenantId nvarchar(64) NOT NULL);
                    INSERT dbo.LocalApp03Session VALUES(@RunId,@Tenant);
                    CREATE TABLE dbo.LocalApp03OwnerTrialPreparation(Slot int PRIMARY KEY CHECK(Slot=1),
                        RunId char(32) NOT NULL,TenantId nvarchar(64) NOT NULL,CreatedSource char(40) NOT NULL,Mode varchar(16) NOT NULL);
                    INSERT dbo.LocalApp03OwnerTrialPreparation VALUES(1,@RunId,@Tenant,@Source,@Mode);
                    CREATE TABLE dbo.LocalApp03TrialCaseWorkAdmission(Slot int PRIMARY KEY CHECK(Slot=1),
                        RunId char(32) NOT NULL,TenantId nvarchar(64) NOT NULL,CreatedSource char(40) NOT NULL,
                        Mode varchar(16) NOT NULL,AdmissionVersion varchar(32) NOT NULL);
                    INSERT dbo.LocalApp03TrialCaseWorkAdmission VALUES(1,@RunId,@Tenant,@Source,@Mode,@Version);
                    """,new {RunId=scratch.Nonce,Tenant=id,Source=source,Mode=mode,Version=B01E4TrialCaseAdmission.Version},
                    cancellationToken:ct));
            }
            await db.ExecuteAsync(new CommandDefinition("""
                IF OBJECT_ID(N'dbo.LocalApp05TripBootstrap',N'U') IS NULL
                    CREATE TABLE dbo.LocalApp05TripBootstrap(TripId uniqueidentifier PRIMARY KEY REFERENCES dbo.Trip(Id));
                INSERT dbo.LocalApp05TripBootstrap VALUES(@Trip);
                CREATE TABLE dbo.LocalApp03TrialCaseRoleProvision(
                    TripId uniqueidentifier PRIMARY KEY REFERENCES dbo.Trip(Id),TenantId nvarchar(64) NOT NULL,
                    MakerActor nvarchar(128) NOT NULL,CheckerActor nvarchar(128) NOT NULL,CreatedSource char(40) NOT NULL);
                INSERT dbo.LocalApp03TrialCaseRoleProvision VALUES(@Trip,@Tenant,@Maker,@Checker,@Source);
                INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy)
                    VALUES(@Tenant,@Maker,'cashier_supervisor',1,'b01e4-dev-case-provision'),
                          (@Tenant,@Checker,'case_checker',1,'b01e4-dev-case-provision');
                INSERT dbo.App05TripOperator(TenantId,TripId,ActorId,IsActive)
                    VALUES(@Tenant,@Trip,@Maker,1),(@Tenant,@Trip,@Checker,1);
                """,new {Tenant=tenant,Trip=trip,Maker=makerActor,Checker=checkerActor,Source=source},
                cancellationToken:ct));
            var cfg=Configuration(scratch,clock);
            cfg["App03:B01BVerifier"]="false";
            cfg["App03:B01DVerifier"]="false";
            cfg["App02D4:Nonce"]=scratch.Nonce;
            cfg[App03TrialCaseIdentity.SourceKey]=source;
            cfg[App03TrialCaseIdentity.ModeKey]=mode;
            cfg[B01E4TrialCaseAdmission.WorkNonceKey]=scratch.Nonce;
            var host=new TestEnvironment();
            var candidate=new TenantConnections(cfg,host);
            Assert.True(candidate.UsesTrialCaseWork);
            Assert.False(candidate.UsesOwnerB01Warehouse);
            Assert.False(candidate.UsesB01BVerifier);
            Assert.False(candidate.UsesB01DVerifier);
            var binding=B01E4TrialCaseAdmission.ReadConfiguration(cfg,host)!;
            Assert.True(binding.Work);
            Assert.Throws<InvalidOperationException>(()=>B01E4TrialCaseAdmission.ReadConfiguration(cfg,
                new TestEnvironment {EnvironmentName="Production"}));
            cfg[B01OwnerWarehouseAdmission.Key]=scratch.Nonce;
            Assert.Throws<InvalidOperationException>(()=>B01E4TrialCaseAdmission.ReadConfiguration(cfg,host));
            cfg[B01OwnerWarehouseAdmission.Key]=null;
            cfg["App03:B01BVerifier"]="true";
            Assert.Throws<InvalidOperationException>(()=>B01E4TrialCaseAdmission.ReadConfiguration(cfg,host));
            cfg["App03:B01BVerifier"]="false";

            foreach(var (id,cs) in new[]{("tenant-a",scratch.TenantAConnectionString),
                ("tenant-b",scratch.TenantBConnectionString)})
            {
                await using var owned=new SqlConnection(cs);
                await owned.OpenAsync(ct);
                await candidate.VerifyTrialBinding(owned,id,ct);
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>
                    B01E4TrialCaseAdmission.VerifyBinding(owned,null,null,id,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>
                    B01E4TrialCaseAdmission.VerifyBinding(owned,null,binding with {Work=false},id,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>
                    B01E4TrialCaseAdmission.VerifyBinding(owned,null,binding with
                        {Mode=mode=="CashOnlyB"?"MixedAB":"CashOnlyB"},id,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>
                    B01E4TrialCaseAdmission.VerifyBinding(owned,null,binding with
                        {Source=new string(source[0]=='a'?'b':'a',40)},id,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>
                    B01E4TrialCaseAdmission.VerifyBinding(owned,null,binding,id=="tenant-a"?"tenant-b":"tenant-a",ct));
                steps.Add(new {stage="binding",tenant=id,valid=true,strippedDenied=true,prepOnlyDenied=true,
                    wrongModeDenied=true,wrongSourceDenied=true,wrongTenantDenied=true});
            }

            string moneyBefore=await financialState(),peerBefore=await B01DSaleDigest(peer);
            // Direct SQL evidence at every recovery boundary, independent of the service view.
            async Task Capture(string stage,int expectedCount,W3CCaseWorkResult? result=null)
            {
                var args=new {Tenant=tenant,Case=caseId};
                string actions=string.Concat(await db.QueryAsync<string>(new CommandDefinition("""
                    SELECT EventNo AS eventNo,LOWER(CONVERT(char(36),ActionId)) AS actionId,
                        LOWER(CONVERT(char(36),CommandId)) AS commandId,ActorId AS actorId,
                        Kind AS kind,LOWER(CONVERT(char(36),ParentId)) AS parentId,
                        Reason AS reason,EvidenceRef AS evidenceRef,
                        CONVERT(char(64),PayloadHash,2) AS payloadHash
                    FROM dbo.B01E3CashDiscrepancyAction
                    WHERE TenantId=@Tenant AND CaseId=@Case ORDER BY EventNo
                    FOR JSON PATH,INCLUDE_NULL_VALUES
                    """,args,cancellationToken:ct)));
                string original=string.Concat(await db.QueryAsync<string>(new CommandDefinition("""
                    SELECT c.TenantId AS tenant,LOWER(CONVERT(char(36),c.CaseId)) AS caseId,
                        LOWER(CONVERT(char(36),c.TripId)) AS tripId,
                        LOWER(CONVERT(char(36),c.OfferId)) AS offerId,c.SourceKind AS sourceKind,
                        c.OfferedAmount AS offeredAmount,c.CountedAmount AS countedAmount,
                        c.CountedBy AS countedBy,c.EvidenceRef AS evidenceRef,c.Assignee AS assignee,
                        c.DueAt AS dueAt,c.RecordedAt AS recordedAt,
                        (SELECT COUNT(*) FROM dbo.BusinessSourceLine l
                            WHERE l.TenantId=c.TenantId AND l.BusinessSourceId=c.CaseId) AS postingLines,
                        (SELECT COUNT(*) FROM dbo.CashHandoverAcceptance a
                            WHERE a.TenantId=c.TenantId AND a.OfferId=c.OfferId) AS acceptances,
                        (SELECT COUNT(*) FROM dbo.B01E3CashDiscrepancyRecount r
                            WHERE r.TenantId=c.TenantId AND r.CaseId=c.CaseId) AS recounts
                    FROM dbo.B01E3CashDiscrepancy c WHERE c.TenantId=@Tenant AND c.CaseId=@Case
                    FOR JSON PATH,INCLUDE_NULL_VALUES
                    """,args,cancellationToken:ct)));
                using var a=JsonDocument.Parse(actions);
                using var c=JsonDocument.Parse(original);
                string financial=await financialState();
                checkpoints.Add(new {stage,financial,actions=a.RootElement.Clone(),original=c.RootElement.Clone(),result});
                Assert.Equal(expectedCount,a.RootElement.GetArrayLength());
                Assert.Equal(1,c.RootElement.GetArrayLength());
                Assert.Equal(moneyBefore,financial);
            }
            // Keep the original direct-service path as a separate mandatory gate.
            await using var http=signedHttp?await B01E4SignedCaseHttpEvidence.Start(cfg,binding,scratch,
                tenant,trip,clock,issued,httpRequests,ct):null;
            Task<B01E3W3CCaseWork.WorkItem[]> ReadList(ClaimsPrincipal p,CancellationToken token) =>
                http is null?B01E3W3CCaseWork.List(candidate,p,token):http.List(p,token);
            Task<W3CCaseWorkResult> WriteAction(ClaimsPrincipal p,W3CCaseWorkInput input,CancellationToken token) =>
                http is null?B01E3W3CCaseWork.Record(candidate,p,input,token):http.Record(p,input,token);
            Task<W3CCaseWorkResult?> ReadOutcome(ClaimsPrincipal p,Guid tr,Guid id,Guid cmd,CancellationToken token) =>
                http is null?B01E3W3CCaseWork.Lookup(candidate,p,tr,id,cmd,token):http.Lookup(p,tr,id,cmd,token);
            await Capture("before",1);
            var maker=Principal(tenant,makerActor,App03TrialCaseIdentity.WorkMakerPurpose);
            var checker=Principal(tenant,checkerActor,App03TrialCaseIdentity.WorkCheckerPurpose);
            var prep=Principal(tenant,makerActor,App03TrialCaseIdentity.MakerPurpose);
            var broad=Principal(tenant,makerActor,"cashier_supervisor");
            var before=Assert.Single(await ReadList(maker,ct));
            Assert.Equal(caseId,before.Original.CaseId);
            Assert.True(before.CanPropose);
            Assert.False(before.CanApprove);
            var proposal=new W3CCaseWorkInput(Guid.NewGuid(),trip,caseId,B01E3W3CCaseWork.Propose,reportId,
                "Candidate independent recount proposal","E4-candidate-proposal");
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ReadList(prep,ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ReadList(broad,ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ReadList(
                Principal(peerTenant,makerActor,App03TrialCaseIdentity.WorkMakerPurpose),ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>WriteAction(checker,proposal,ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>WriteAction(maker,
                proposal with {TripId=Guid.NewGuid()},ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ReadOutcome(maker,
                Guid.NewGuid(),caseId,proposal.CommandId,ct));

            await Capture("denied",1);
            var proposed=await WriteAction(maker,proposal,ct);
            Assert.Equal("APPLIED",proposed.Status);
            Assert.NotNull(proposed.ActionId);
            await Capture("proposed",2,proposed);
            var proposalLookup=await ReadOutcome(maker,trip,caseId,proposal.CommandId,ct);
            Assert.Equal(proposed.ActionId,proposalLookup?.ActionId);
            await Capture("proposal-lookup",2,proposalLookup);
            var proposalReplay=await WriteAction(maker,proposal,ct);
            Assert.True(proposalReplay.Replayed);
            await Capture("proposal-replay",2,proposalReplay);
            var proposalConflict=await WriteAction(maker,proposal with {Reason="Changed original payload"},ct);
            Assert.Equal("CONFLICT",proposalConflict.Status);
            await Capture("proposal-conflict",2,proposalConflict);
            var approval=new W3CCaseWorkInput(Guid.NewGuid(),trip,caseId,B01E3W3CCaseWork.Approve,proposed.ActionId,
                "Candidate independent recount approval","E4-candidate-approval");
            Assert.True(Assert.Single(await ReadList(checker,ct)).CanApprove);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>WriteAction(maker,approval,ct));
            var approved=await WriteAction(checker,approval,ct);
            Assert.Equal("APPLIED",approved.Status);
            Assert.NotNull(approved.ActionId);
            await Capture("approved",3,approved);
            var approvalLookup=await ReadOutcome(checker,trip,caseId,approval.CommandId,ct);
            Assert.Equal(approved.ActionId,approvalLookup?.ActionId);
            await Capture("approval-lookup",3,approvalLookup);
            var approvalReplay=await WriteAction(checker,approval,ct);
            Assert.True(approvalReplay.Replayed);
            await Capture("approval-replay",3,approvalReplay);
            var approvalConflict=await WriteAction(checker,approval with {EvidenceRef="Changed original approval"},ct);
            Assert.Equal("CONFLICT",approvalConflict.Status);
            await Capture("approval-conflict",3,approvalConflict);
            var final=Assert.Single(await ReadList(checker,ct));
            Assert.Equal("RECOUNT_APPROVED_NOT_RECEIVED",final.State);
            Assert.Equal(3,final.History.Length);
            Assert.Equal(new[]{reportId,proposed.ActionId!.Value,approved.ActionId!.Value},
                final.History.Select(x=>x.ActionId).ToArray());
            Assert.Equal(makerActor,final.History[1].ActorId);
            Assert.Equal(checkerActor,final.History[2].ActorId);
            steps.Add(new {stage="work",caseId,trip,reportId,proposed,approved,history=final.History,
                final.State,preparationDenied=true,broadRoleDenied=true,peerDenied=true,wrongRoleDenied=true,
                wrongTripDenied=true,replayVerified=true,conflictVerified=true});

            // Live revocation must stop lookup/replay, not just a fresh login.
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.App05TripOperator SET IsActive=0 WHERE TenantId=@Tenant AND TripId=@Trip AND ActorId=@Maker;
                UPDATE dbo.App02ActorRoleGrant SET IsActive=0 WHERE TenantId=@Tenant AND ActorId=@Checker AND RoleCode='case_checker';
                """,new {Tenant=tenant,Trip=trip,Maker=makerActor,Checker=checkerActor},cancellationToken:ct));
            try
            {
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ReadList(maker,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ReadOutcome(maker,trip,caseId,proposal.CommandId,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>WriteAction(maker,proposal,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ReadList(checker,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ReadOutcome(checker,trip,caseId,approval.CommandId,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>WriteAction(checker,approval,ct));
                await Capture("revoked",3);
            }
            finally
            {
                await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.App05TripOperator SET IsActive=1 WHERE TenantId=@Tenant AND TripId=@Trip AND ActorId=@Maker;
                    UPDATE dbo.App02ActorRoleGrant SET IsActive=1 WHERE TenantId=@Tenant AND ActorId=@Checker AND RoleCode='case_checker';
                    """,new {Tenant=tenant,Trip=trip,Maker=makerActor,Checker=checkerActor},cancellationToken:ct));
            }
            try
            {
                await File.WriteAllTextAsync(clock,"2026-11-24T01:00:00.0000000Z",ct);
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ReadOutcome(maker,trip,caseId,proposal.CommandId,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>WriteAction(checker,approval,ct));
                await Capture("old-day",3);
            }
            finally { await File.WriteAllTextAsync(clock,initialClock,ct); }

            // Recheck the marker during work; a removed/different marker must
            // not leave a cached authority from startup.
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.LocalApp03TrialCaseWorkAdmission SET AdmissionVersion='INVALID';
                """,cancellationToken:ct));
            try
            {
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ReadOutcome(checker,trip,caseId,approval.CommandId,ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>WriteAction(maker,proposal,ct));
                await Capture("changed-marker",3);
            }
            finally
            {
                await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.LocalApp03TrialCaseWorkAdmission SET AdmissionVersion=@Version;
                    """,new {Version=B01E4TrialCaseAdmission.Version},cancellationToken:ct));
            }
            Assert.Equal(final.History.Select(x=>x.ActionId).ToArray(),
                Assert.Single(await ReadList(checker,ct)).History.Select(x=>x.ActionId).ToArray());
            await Capture("restored",3);
            string moneyAfter=await financialState(),peerAfter=await B01DSaleDigest(peer);
            Assert.Equal(moneyBefore,moneyAfter);
            Assert.Equal(peerBefore,peerAfter);
            steps.Add(new {stage="fences",makerScopeRevoked=true,checkerRoleRevoked=true,oldDayDenied=true,
                changedMarkerDenied=true,financialBefore=moneyBefore,financialAfter=moneyAfter,peerBefore,peerAfter});
            complete=true;
        }
        finally
        {
            await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory,(signedHttp?"b01e4-case-work-signed-http-":"b01e4-case-work-candidate-")+mode+"-"+tenant,
                new {schema=signedHttp?"B01E4_SIGNED_CASE_HTTP_SQL_V1":"B01E4_CASE_WORK_CANDIDATE_SQL_V2",sourceHeadSha=FailureDiagnostics.Sha(
                    Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ??
                    Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha=FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId=Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),attempt=Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    fixtureNonce=scratch.Nonce,tenant,mode,complete,steps,checkpoints,
                    productAdmission="NOT_ADMITTED",scope=signedHttp?"SIGNED_HTTP_ROUTE_SQL_CANDIDATE_ONLY":"SERVICE_SQL_CANDIDATE_ONLY",
                    issued,httpRequests},CancellationToken.None);
        }
    }
}
