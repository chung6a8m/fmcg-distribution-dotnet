using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Original lifecycle arms issue no work credentials; separate fresh signed arms
// exercise candidate issuance only. Never operate on an existing Owner session.
internal static class B01E4CaseAdmissionLifecycleEvidence
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] Tables = ["PhysicalStockBalance", "StockPool", "StockRight",
        "BusinessCommand", "BusinessSource", "LedgerEffect", "SaleDelivery", "CashReceipt",
        "B01E3CashDiscrepancy", "B01E3CashDiscrepancyAction"];
    private static readonly string[] Routes = ["/api/synthetic/app03/b-lot-warehouse/quota",
        "/api/synthetic/app03/b-lot-warehouse/load", "/api/synthetic/app03/b-cash/sales"];
    private sealed record Marker(string Tenant, string Database, int DatabaseId, DateTime CreatedAt,
        string RunId, string TenantId, string CreatedSource, string Mode, string AdmissionVersion);
    private sealed record Denial(string Tenant, string Route, int Status);
    private sealed record Stage(string Phase, DateTime ClockUtc, Marker[] Before, Marker[] After,
        DevF01Evidence.TableState[] BeforeBusiness, DevF01Evidence.TableState[] AfterBusiness,
        Denial[] Denials, int[] OldCredentialStatuses, int ApiPid, int VitePid,
        long ApiStart, long ViteStart, long ApiExit, long ViteExit);

    internal static async Task Run(string root, string source)
    {
        App03OwnerTrialPreparation.RequireSource(source, source);
        foreach (string mode in new[] { "CashOnlyB", "MixedAB" })
            await RunMode(root, source, mode);
        foreach (string mode in new[] { "CashOnlyB", "MixedAB" })
            await RunMode(root, source, mode, signedWork:true);
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static async Task RunMode(string root, string source, string mode, bool signedWork = false)
    {
        var run = new DemoRun(Guid.NewGuid().ToString("N"));
        string output = Directory.CreateDirectory(Path.Combine(root, "TestResults",
            signedWork ? "b01e4-signed-case-issuer" : "b01e4-case-admission-lifecycle", mode, run.Id)).FullName;
        string script = Path.Combine(root, "scripts", "Run-App03Dev.ps1");
        string manifest = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FmcgDms", "App03Dev", run.Id, "session.json");
        string version = B01E4TrialCaseAdmission.Version;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        Task? hostTask = null;
        var stages = new List<Stage>();
        var rejections = new List<string>();
        string[] oldTokens = [];
        bool passed = false, removed = false;
        var firstDay = App03DayBootstrap.FirstDay;
        var trips=new Dictionary<string,Guid>();
        var tokens=new Dictionary<string,(string Maker,string Checker)>();
        var signedProofs=new List<object>();
        var provisionProofs=new List<object>();
        var staleProofs=new List<object>();
        var roleTables=new[] {"App02ActorRoleGrant","App05TripOperator"};
        var cashTables=new[] {"CashHandoverOffer","CashHandoverAcceptance","B01E3CashDiscrepancyRecount","CashierCountEvidence"};
        const string sessionRoute="/api/synthetic/app03/session";
        const string workRoute="/api/synthetic/app02d3/case-work";

        try
        {
            await Phase("start", "Start", firstDay);
            await Reject("public-resume", "dedicated evidence runner",
                () => App03DevSession.Run("Resume", root, source, run.Id));
            await Reject("ordinary-observer-resume", "dedicated evidence runner",
                () => App03DevSession.Run("Resume", root, source, run.Id, UnexpectedHost));
            await Reject("wrong-source", "exact clean creating source",
                () => App03DevSession.Run("Resume", root, new string(source[0] == '0' ? '1' : '0', 40),
                    run.Id, UnexpectedHost, trialCaseWorkCandidate: true));
            // Alter only this stopped, fresh evidence manifest, then restore its
            // original bytes. No production or existing Owner data is involved.
            byte[] original = await File.ReadAllBytesAsync(manifest, ct);
            try
            {
                var stripped = JsonNode.Parse(original)!.AsObject();
                Require(stripped.Remove("TrialCaseWorkVersion"), "Candidate manifest version missing.");
                await File.WriteAllTextAsync(manifest, stripped.ToJsonString(), ct);
                await Reject("stripped-manifest", "manifest/database marker mismatch",
                    () => App03DevSession.Run("Resume", root, source, run.Id, UnexpectedHost, trialCaseWorkCandidate: true));
            }
            finally { await File.WriteAllBytesAsync(manifest, original); }
            // One-sided mismatch must block before the API starts. Restore the
            // same owned scratch row, not a missing or foreign database.
            await run.Verify("tenant-b", app03Session: true);
            await using (var db = new SqlConnection(run.Connection("tenant-b")))
            {
                await db.OpenAsync(ct);
                try
                {
                    Require(await ChangeVersion(db, version, "INVALID") == 1, "Peer marker mutation failed.");
                    await Reject("peer-version-mismatch", "manifest/database marker mismatch",
                        () => App03DevSession.Run("Resume", root, source, run.Id, UnexpectedHost, trialCaseWorkCandidate: true));
                }
                finally
                {
                    Require(await ChangeVersion(db, "INVALID", version) == 1, "Peer marker restoration failed.");
                }
            }
            if (signedWork)
            {
                await Reject("public-case-provision","dedicated evidence runner",
                    ()=>App03DevSession.ProvisionTrialCaseRoles(source,run.Id,"tenant-a",trips["tenant-a"]));
                foreach(string tenant in DemoRun.Tenants)
                {
                    Guid trip=trips[tenant];
                    var before=await DevF01Evidence.Capture(run,roleTables);
                    await App03DevSession.ProvisionTrialCaseRoles(source,run.Id,tenant,trip,trialCaseWorkCandidate:true);
                    var after=await DevF01Evidence.Capture(run,roleTables);
                    Require(before.Where(r=>r.Tenant!=tenant).SequenceEqual(after.Where(r=>r.Tenant!=tenant)),
                        "Signed provisioning changed peer authority.");
                    await App03DevSession.ProvisionTrialCaseRoles(source,run.Id,tenant,trip,trialCaseWorkCandidate:true);
                    var replay=await DevF01Evidence.Capture(run,roleTables);
                    Require(after.SequenceEqual(replay),"Signed provisioning replay changed authority.");
                    provisionProofs.Add(new {tenant,trip,before,after,replay});
                }
            }
            await Phase("resume", "Resume", firstDay);
            Require(stages[0].AfterBusiness.SequenceEqual(stages[1].BeforeBusiness),
                "Same-day candidate Resume changed protected business rows.");
            await App03DevSessionEvidence.RunScript(script, run.Id, ct, "NextDay",
                "-BusinessDate", firstDay.AddDays(1).ToString("yyyy-MM-dd"));
            await Phase("next-day", "Resume", firstDay.AddDays(1));
            for (int i = 1; i < stages.Count; i++)
            {
                Require(stages[i].Before.SequenceEqual(stages[0].Before), "Candidate DB identity changed.");
                Require(Math.Max(stages[i-1].ApiExit, stages[i-1].ViteExit) <=
                    Math.Min(stages[i].ApiStart, stages[i].ViteStart), "Candidate processes overlapped.");
            }
            passed = true;
        }
        finally
        {
            try
            {
                if (hostTask is { IsCompleted: false }) await Stop();
                if (App03DevSession.HasManifest(run.Id))
                    await App03DevSession.Run("Remove", root, source, run.Id);
                removed = !App03DevSession.HasManifest(run.Id) &&
                    !await run.Exists("tenant-a") && !await run.Exists("tenant-b");
            }
            finally
            {
                await File.WriteAllTextAsync(Path.Combine(output, "case-admission-lifecycle.json"),
                    JsonSerializer.Serialize(new
                    {
                        schema = signedWork ? "B01E4_SIGNED_CASE_ISSUER_V1" : "B01E4_CASE_ADMISSION_LIFECYCLE_V1", mode, source,
                        sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
                        runId = run.Id, workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                        workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                        admissionVersion = version, status = passed && removed ? "LIFECYCLE_VERIFIED" : "INCOMPLETE_OR_FAILED",
                        ownerLotWriteAdmission = "DISABLED",
                        signedCaseWork = signedWork ? (passed && removed ? "CANDIDATE_ISSUER_VERIFIED" : "INCOMPLETE") : "NOT_ISSUED",
                        physicalOwnerTrial = "NOT_VERIFIED",
                        stages, rejections, removed, signedProofs, provisionProofs, staleProofs
                    }, Json));
            }
        }
        Require(passed && removed, "Candidate lifecycle or owned cleanup failed.");

        static Task UnexpectedHost(App03DevHost _) => throw new InvalidOperationException("Unexpected candidate API startup.");

        async Task<int> ChangeVersion(SqlConnection db, string from, string to) =>
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.LocalApp03TrialCaseWorkAdmission SET AdmissionVersion=@To
                WHERE Slot=1 AND RunId=@RunId AND TenantId='tenant-b' AND CreatedSource=@Source
                    AND Mode=@Mode AND AdmissionVersion=@From;
                """, new { To=to, From=from, RunId=run.Id, Source=source, Mode=mode }));

        async Task Reject(string label, string message, Func<Task> action)
        {
            try { await action(); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(message, StringComparison.Ordinal))
            {
                rejections.Add(label);
                return;
            }
            throw new InvalidOperationException("Expected rejection not observed: " + label);
        }

        async Task<App03DevHost> Open(string operation)
        {
            var ready = new TaskCompletionSource<App03DevHost>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostTask = App03DevSession.Run(operation, root, source, run.Id, host =>
            {
                ready.SetResult(host);
                return Task.CompletedTask;
            }, successor: operation == "Start", ownerTrialPreparation: operation == "Start" ? mode : null,
                trialCaseWorkCandidate: true);
            if (await Task.WhenAny(ready.Task, hostTask).WaitAsync(ct) == hostTask) await hostTask;
            return await ready.Task.WaitAsync(ct);
        }

        async Task Stop()
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await App03DevSessionEvidence.RunScript(script, run.Id, cleanup.Token, "Stop");
            if (hostTask is not null) await hostTask.WaitAsync(cleanup.Token);
            hostTask = null;
        }

        async Task<Marker[]> ReadMarkers()
        {
            var result = new List<Marker>();
            foreach (string tenant in DemoRun.Tenants)
            {
                await run.Verify(tenant, app03Session: true);
                await App03OwnerTrialPreparation.Verify(run.Connection(tenant), run.Id, tenant, source, mode, version);
                await using var db = new SqlConnection(run.Connection(tenant));
                var m = await db.QuerySingleAsync<Marker>(new CommandDefinition("""
                    SELECT @Tenant AS Tenant, DB_NAME() AS [Database], CAST(DB_ID() AS int) AS DatabaseId,
                        d.create_date AS CreatedAt, a.RunId, a.TenantId, a.CreatedSource, a.Mode, a.AdmissionVersion
                    FROM sys.databases d CROSS JOIN dbo.LocalApp03TrialCaseWorkAdmission a
                    WHERE d.database_id=DB_ID() AND a.Slot=1;
                    """, new { Tenant=tenant }, cancellationToken:ct));
                Require(m.Tenant == tenant && m.TenantId == tenant && m.Database == run.Name(tenant) &&
                    m.RunId == run.Id && m.CreatedSource == source && m.Mode == mode && m.AdmissionVersion == version,
                    "CASE work marker differs.");
                result.Add(m);
            }
            Require(result[0].DatabaseId != result[1].DatabaseId, "Candidate tenant DBs are not distinct.");
            return result.ToArray();
        }

        async Task<int> Status(App03DevHost host, string token, string route, bool post, object? payload = null)
        {
            using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get,
                $"http://127.0.0.1:{App02c1Dev.ApiPort}" + route);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (post) request.Content = JsonContent.Create(payload ?? new { });
            using var response = await host.Client.SendAsync(request, ct);
            return (int)response.StatusCode;
        }

        async Task<JsonElement> SignedGet(App03DevHost host,string token,string route)
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,host.WebUrl+route);
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            using var response=await host.Client.SendAsync(request,ct);
            Require((int)response.StatusCode==200,"Signed CASE GET denied.");
            using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return doc.RootElement.Clone();
        }

        // Full-row digests remain the rule. Only the explicitly toggled checker
        // grant's SQL-generated rowversion may change during revoke/restore.
        // JSON_MODIFY removes that one property on that one row; all other
        // fields (including ChangedAtUtc/ChangedBy) and all other rows are bound.
        async Task<(string Logical, string Version)> CheckerGrantState(string tenant,string actor)
        {
            await run.Verify(tenant,app03Session:true);
            await using var db=new SqlConnection(run.Connection(tenant));
            await db.OpenAsync(ct);
            var args=new {Tenant=tenant,Actor=actor};
            string version=await db.QuerySingleAsync<string>(new CommandDefinition("""
                SELECT CONVERT(char(16),RowVersion,2) FROM dbo.App02ActorRoleGrant
                WHERE TenantId=@Tenant AND ActorId=@Actor AND RoleCode='case_checker'
                """,args,cancellationToken:ct));
            string[] images=(await db.QueryAsync<string>(new CommandDefinition("""
                SELECT CASE WHEN source.TenantId=@Tenant AND source.ActorId=@Actor AND source.RoleCode='case_checker'
                    THEN JSON_MODIFY((SELECT source.* FOR JSON PATH,WITHOUT_ARRAY_WRAPPER,INCLUDE_NULL_VALUES),'$.RowVersion',NULL)
                    ELSE (SELECT source.* FOR JSON PATH,WITHOUT_ARRAY_WRAPPER,INCLUDE_NULL_VALUES) END
                FROM dbo.App02ActorRoleGrant source
                """,args,cancellationToken:ct))).Order(StringComparer.Ordinal).ToArray();
            return (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(images)))),version);
        }

        async Task SignedPhase(App03DevHost host,string phase)
        {
            var issue=host.TrialCaseCredential??throw new InvalidOperationException("Candidate selector missing.");
            foreach(string tenant in DemoRun.Tenants)
            {
                string peer=tenant=="tenant-a"?"tenant-b":"tenant-a";
                if(phase=="start")
                {
                    await run.Verify(tenant,app03Session:true);
                    await using var db=new SqlConnection(run.Connection(tenant));
                    Guid freshTrip=await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                        SELECT Id FROM dbo.Trip WHERE TenantId=@Tenant AND BusinessDate=@Day AND Code=@Code
                        """,new {Tenant=tenant,Day=App03DayBootstrap.Clock(firstDay).Date,
                            Code="DEV-"+firstDay.ToString("yyyyMMdd")+"-B"},cancellationToken:ct));
                    trips.Add(tenant,freshTrip);
                    Require(await issue($"case-work-maker {tenant} {freshTrip:D}") is null &&
                        await issue($"case-work-checker {tenant} {freshTrip:D}") is null,"Unprovisioned work credential issued.");
                    continue;
                }
                Guid trip=trips[tenant];
                string makerChoice=$"case-work-maker {tenant} {trip:D}",checkerChoice=$"case-work-checker {tenant} {trip:D}";
                if(phase=="next-day")
                {
                    var old=tokens[tenant];
                    int[] statuses=[await Status(host,old.Maker,sessionRoute,false),await Status(host,old.Checker,workRoute,false)];
                    bool makerDenied=await issue(makerChoice) is null,checkerDenied=await issue(checkerChoice) is null;
                    Require(statuses.All(x=>x==401)&&makerDenied&&checkerDenied,"Stale signed identity accepted.");
                    staleProofs.Add(new {tenant,trip,statuses,makerDenied,checkerDenied});
                    continue;
                }
                var cashBefore=await DevF01Evidence.Capture(run,cashTables);
                var roleBefore=await DevF01Evidence.Capture(run,roleTables);
                string maker=await issue(makerChoice)??throw new InvalidOperationException("Work Maker not issued.");
                string checker=await issue(checkerChoice)??throw new InvalidOperationException("Work Checker not issued.");
                tokens.Add(tenant,(maker,checker));
                var makerSession=await SignedGet(host,maker,sessionRoute);
                var checkerSession=await SignedGet(host,checker,sessionRoute);
                void VerifyIdentity(JsonElement body,bool isMaker)
                {
                    var scope=body.GetProperty("trialCaseWork");
                    Require(body.GetProperty("tenantId").GetString()==tenant &&
                        body.GetProperty("actorId").GetString()==(isMaker?App03TrialCaseRoles.Maker(trip):App03TrialCaseRoles.Checker(trip)) &&
                        body.GetProperty("sessionId").GetString()==run.Id &&
                        body.GetProperty("businessDate").GetString()==firstDay.ToString("yyyy-MM-dd") &&
                        body.GetProperty("cashDiscrepancyWork").GetBoolean() &&
                        new[]{"sales","warehouse","ownerBLotWarehouse","ownerBAddressBinding","ownerBCashProposal","ownerBCashChecker"}
                            .All(k=>!body.GetProperty(k).GetBoolean()) &&
                        scope.GetProperty("tripId").GetGuid()==trip && scope.GetProperty("mode").GetString()==mode &&
                        scope.GetProperty("roleCode").GetString()==(isMaker?"cashier_supervisor":"case_checker"),
                        "Signed work scope differs.");
                }
                VerifyIdentity(makerSession,true);
                VerifyIdentity(checkerSession,false);
                var makerList=await SignedGet(host,maker,workRoute);
                var checkerList=await SignedGet(host,checker,workRoute);
                Require(makerList.GetArrayLength()==0&&checkerList.GetArrayLength()==0,"Fresh candidate has unexpected CASE rows.");
                string prep=await issue($"case-maker {tenant} {trip:D}")??throw new InvalidOperationException("Preparation identity missing.");
                int prepDenied=await Status(host,prep,workRoute,false);
                int ordinaryDenied=await Status(host,tenant=="tenant-a"?host.SourceToken:host.PeerToken,workRoute,false);
                bool peerDenied=await issue($"case-work-maker {peer} {trip:D}") is null;
                bool unknownDenied=await issue($"case-work-checker {tenant} {Guid.NewGuid():D}") is null;
                string[] guards=["/api/synthetic/app03/handoff","/api/synthetic/app03/owner-overview",
                    "/api/synthetic/app02d3/offer","/api/synthetic/app02d3/accept"];
                var makerGuards=new List<int>(); var checkerGuards=new List<int>();
                foreach(string route in guards)
                {
                    bool post=route.StartsWith("/api/synthetic/app02d3/",StringComparison.Ordinal);
                    makerGuards.Add(await Status(host,maker,route,post));
                    checkerGuards.Add(await Status(host,checker,route,post));
                }
                int crossTrip=await Status(host,maker,$"{workRoute}/{trips[peer]:D}/{Guid.NewGuid():D}/commands/{Guid.NewGuid():D}",false);
                var wrong=new W3CCaseWorkInput(Guid.NewGuid(),trip,Guid.NewGuid(),B01E3W3CCaseWork.Approve,
                    Guid.NewGuid(),"Wrong role probe","signed-candidate-guard");
                int makerWrong=await Status(host,maker,workRoute+"/actions",true,wrong);
                int checkerWrong=await Status(host,checker,workRoute+"/actions",true,
                    wrong with {CommandId=Guid.NewGuid(),Kind=B01E3W3CCaseWork.Propose});
                Require(prepDenied==401&&ordinaryDenied==403&&peerDenied&&unknownDenied&&crossTrip==403&&
                    makerGuards.All(x=>x==401)&&checkerGuards.All(x=>x==401)&&makerWrong==403&&checkerWrong==403,
                    "Signed CASE authority fence differs.");

                // Independently revoke a live assignment and a live role. Restore only this owned fixture
                // so NextDay refusal is tested against active roles on an old trip, not revoked authority.
                await using var scopedDb=new SqlConnection(run.Connection(tenant));
                var roleBeforeRevocation=await DevF01Evidence.Capture(run,roleTables);
                Require(roleBefore.SequenceEqual(roleBeforeRevocation),"Signed denial changed role rows.");
                const string makerSql="""
                    UPDATE dbo.App05TripOperator SET IsActive=@Active
                    WHERE TenantId=@Tenant AND TripId=@Trip AND ActorId=@Actor AND IsActive<>@Active
                    """;
                const string checkerSql="""
                    UPDATE dbo.App02ActorRoleGrant SET IsActive=@Active
                    WHERE TenantId=@Tenant AND ActorId=@Actor AND RoleCode='case_checker' AND IsActive<>@Active
                    """;
                async Task Change(string sql,string actor,bool active)
                {
                    Require(await scopedDb.ExecuteAsync(new CommandDefinition(sql,
                        new {Tenant=tenant,Trip=trip,Actor=actor,Active=active},cancellationToken:ct))==1,
                        "Expected one scoped authority row.");
                }
                int revokedMaker,revokedChecker;
                bool makerReissueDenied,checkerReissueDenied;
                string makerActor=App03TrialCaseRoles.Maker(trip),checkerActor=App03TrialCaseRoles.Checker(trip);
                await Change(makerSql,makerActor,false);
                try { revokedMaker=await Status(host,maker,workRoute,false); makerReissueDenied=await issue(makerChoice) is null; }
                finally { await Change(makerSql,makerActor,true); }
                var checkerBefore=await CheckerGrantState(tenant,checkerActor);
                string checkerRevokedVersion;
                await Change(checkerSql,checkerActor,false);
                try
                {
                    checkerRevokedVersion=(await CheckerGrantState(tenant,checkerActor)).Version;
                    revokedChecker=await Status(host,checker,sessionRoute,false);
                    checkerReissueDenied=await issue(checkerChoice) is null;
                }
                finally { await Change(checkerSql,checkerActor,true); }
                var checkerAfter=await CheckerGrantState(tenant,checkerActor);
                Require(revokedMaker==403&&revokedChecker==403&&makerReissueDenied&&checkerReissueDenied,
                    "Revoked CASE authority accepted.");
                var roleAfter=await DevF01Evidence.Capture(run,roleTables);
                var cashAfter=await DevF01Evidence.Capture(run,cashTables);
                var roleVersionProof=new { actor=checkerActor, before=checkerBefore.Version,
                    revoked=checkerRevokedVersion, after=checkerAfter.Version,
                    logicalBefore=checkerBefore.Logical,logicalAfter=checkerAfter.Logical };
                // Preserve the raw snapshots even if the invariant below fails.
                signedProofs.Add(new {tenant,trip,makerSession,checkerSession,makerList,checkerList,prepDenied,ordinaryDenied,
                    peerDenied,unknownDenied,makerGuards,checkerGuards,crossTrip,makerWrong,checkerWrong,revokedMaker,revokedChecker,
                    makerReissueDenied,checkerReissueDenied,roleBefore,roleBeforeRevocation,roleAfter,roleVersionProof,cashBefore,cashAfter});
                bool IsChangedGrant(DevF01Evidence.TableState r)=>r.Tenant==tenant && r.Table=="App02ActorRoleGrant";
                var grantBefore=roleBefore.Single(IsChangedGrant);
                var grantAfter=roleAfter.Single(IsChangedGrant);
                Require(roleBefore.Where(r=>!IsChangedGrant(r)).SequenceEqual(roleAfter.Where(r=>!IsChangedGrant(r))) &&
                    grantBefore.Rows==grantAfter.Rows && grantBefore.Sha256!=grantAfter.Sha256 &&
                    checkerBefore.Logical==checkerAfter.Logical &&
                    string.CompareOrdinal(checkerBefore.Version,checkerRevokedVersion)<0 &&
                    string.CompareOrdinal(checkerRevokedVersion,checkerAfter.Version)<0 &&
                    cashBefore.SequenceEqual(cashAfter),"Signed guard changed protected rows beyond the scoped checker rowversion.");
            }
        }

        async Task Phase(string phase, string operation, DateOnly day)
        {
            var host = await Open(operation);
            using var api = Process.GetProcessById(host.ApiPid);
            using var vite = Process.GetProcessById(host.VitePid);
            Require(!api.SafeHandle.IsInvalid && !vite.SafeHandle.IsInvalid && !api.HasExited && !vite.HasExited,
                "Candidate process handles unavailable.");
            long apiStart = api.StartTime.ToUniversalTime().Ticks, viteStart = vite.StartTime.ToUniversalTime().Ticks;
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifest, ct));
            var m = doc.RootElement;
            var clock = m.GetProperty("ClockUtc").GetDateTime();
            Require(m.GetProperty("Ready").GetBoolean() && m.GetProperty("CreatedSource").GetString() == source &&
                m.GetProperty("OwnerTrialPreparation").GetString() == mode &&
                m.GetProperty("TrialCaseWorkVersion").GetString() == version &&
                clock == App03DayBootstrap.Clock(day), "Candidate manifest differs.");
            Require(await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(manifest)!, "clock.utc"), ct) ==
                clock.ToString("O"), "Candidate clock differs.");
            var before = await ReadMarkers();
            var businessBefore = await DevF01Evidence.Capture(run, Tables);
            var old = new List<int>();
            foreach (string token in oldTokens)
            {
                int status = await Status(host, token, "/api/synthetic/app03/session", false);
                Require(status == 401, "Prior candidate host credential accepted.");
                old.Add(status);
            }
            string peerWarehouse = host.PeerReceiverToken ?? throw new InvalidOperationException("Peer warehouse missing.");
            oldTokens = [host.SourceToken, host.PeerToken, host.ReceiverToken, peerWarehouse];
            var denials = new List<Denial>();
            foreach (var (tenant, sales, warehouse) in new[] {
                ("tenant-a", host.SourceToken, host.ReceiverToken), ("tenant-b", host.PeerToken, peerWarehouse) })
            {
                foreach (string route in Routes)
                {
                    int status = await Status(host, route.EndsWith("/sales", StringComparison.Ordinal) ? sales : warehouse, route, true);
                    Require(status == 404, "Restricted candidate business route exposed.");
                    denials.Add(new(tenant, route, status));
                }
            }
            if (signedWork) await SignedPhase(host,phase);
            var after = await ReadMarkers();
            var businessAfter = await DevF01Evidence.Capture(run, Tables);
            Require(before.SequenceEqual(after) && businessBefore.SequenceEqual(businessAfter), "Candidate protected state changed.");
            await Stop();
            Require(api.HasExited && vite.HasExited, "Candidate process did not exit.");
            stages.Add(new(phase, clock, before, after, businessBefore, businessAfter, denials.ToArray(), old.ToArray(),
                api.Id, vite.Id, apiStart, viteStart, api.ExitTime.ToUniversalTime().Ticks, vite.ExitTime.ToUniversalTime().Ticks));
        }
    }
}
