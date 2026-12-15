using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Preparation lifecycle, explicit role provisioning and signed identity only; no Owner lot or CASE writes.
internal static class B01E4PreparationEvidence
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] ProtectedTables =
    [
        "PhysicalStockBalance", "PhysicalStockOpening", "PhysicalStockMovement",
        "StockPool", "StockRight", "BQuota", "BusinessCommand", "BusinessSource",
        "LedgerEffect", "SaleDelivery", "ReceivableOpenItem", "CashReceipt",
        "F03Lot", "F03LotIssue", "TripManifestLine", "ShipToSnapshot", "D2ShipToBinding", "VerifiedCashEvidence"
    ];
    private static readonly string[] WarehouseRoutes =
    [
        "/api/synthetic/app03/b-lot-warehouse/quota",
        "/api/synthetic/app03/b-lot-warehouse/open",
        "/api/synthetic/app03/b-lot-warehouse/load"
    ];
    private static readonly string[] SalesRoutes =
    [
        "/api/synthetic/app03/b-cash/sales",
        "/api/synthetic/app02d2/b01d/preview",
        "/api/synthetic/app02d2/b01d/sales"
    ];
    private sealed record DatabaseIdentity(string Name, int DatabaseId, DateTime CreatedAt,
        string RunId, string TenantId, string CreatedSource, string Mode);
    private sealed record CutoffProof(DateTime Before, DateTime After, DateTime Retry,
        DevF01Evidence.TableState[] BeforeBusiness, DevF01Evidence.TableState[] AfterBusiness);
    private sealed record Denial(string Tenant, string Route, int Status);
    private sealed record CaseGrant(string ActorId, string RoleCode, bool IsActive, string ChangedBy);
    private sealed record CaseScope(string ActorId, Guid TripId, bool IsActive);
    private sealed record CaseProvisionProof(string Tenant, Guid TripId, CaseGrant[] Grants, CaseScope[] Scopes,
        DevF01Evidence.TableState[] Before, DevF01Evidence.TableState[] After,
        DevF01Evidence.TableState[] AfterReplay, bool RevokedRetryDenied, bool RevocationPersisted);
    private sealed record SignedCaseProof(string Tenant, Guid TripId, JsonElement Maker, JsonElement Checker,
        int[] MakerGuards, int[] CheckerGuards, bool PeerTripDenied, bool UnknownTripDenied,
        int RevokedStatus, bool RevokedIssueDenied, int ScopeRevokedStatus, bool ScopeRevokedIssueDenied,
        bool ScopeRevocationPersisted, int[] OldTokenStatuses, bool OldDayIssueDenied);
    private sealed record Stage(string Phase, DateTime ClockUtc, string WebOrigin, int ApiPid, int VitePid,
        long ApiStartUtcTicks, long ViteStartUtcTicks, long ApiExitUtcTicks, long ViteExitUtcTicks,
        DatabaseIdentity[] BeforeDatabases, DatabaseIdentity[] AfterDatabases,
        DevF01Evidence.TableState[] BeforeBusiness, DevF01Evidence.TableState[] AfterBusiness,
        Denial[] Denials, int[] OldCredentialStatuses, bool ApiExited, bool ViteExited, bool NoQualificationCredentials);

    internal static async Task Run(string root, string source)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("B01E.4 requires Windows LocalDB.");
        App03OwnerTrialPreparation.RequireSource(source, source);
        foreach (string mode in new[] { "CashOnlyB", "MixedAB" })
            await RunMode(root, source, mode);
        await B01E4CaseAdmissionLifecycleEvidence.Run(root, source);
    }

    private static async Task RunMode(string root, string source, string mode)
    {
        var run = new DemoRun(Guid.NewGuid().ToString("N"));
        string output = Directory.CreateDirectory(Path.Combine(root, "TestResults", "b01e4-preparation", mode, run.Id)).FullName;
        string script = Path.Combine(root, "scripts", "Run-App03Dev.ps1");
        string manifest = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FmcgDms", "App03Dev", run.Id, "session.json");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        Task? hostTask = null;
        var stages = new List<Stage>();
        var oldTokens = Array.Empty<string>();
        var rejections = new List<string>();
        var firstDay = App03DayBootstrap.FirstDay;
        var morning = App03DayBootstrap.Clock(firstDay);
        var cutoff = morning.AddHours(1);
        bool passed = false, removed = false;
        CutoffProof? cutoffProof = null;
        var caseProofs = new List<CaseProvisionProof>();
        var signedCases = new List<SignedCaseProof>();
        var caseTokens = new Dictionary<string,(string Maker,string Checker)>();
        string[] caseGuardRoutes = ["/api/synthetic/app03/handoff","/api/synthetic/app03/owner-overview",
            "/api/synthetic/app02d3/offer","/api/synthetic/app02d3/accept"];
        var caseGuardTables = new[] { "B01E3CashDiscrepancy", "B01E3CashDiscrepancyAction", "B01E3CashDiscrepancyRecount",
            "CashHandoverOffer","CashHandoverAcceptance","CashierCountEvidence" };
        var roleTables = new[] { "App02ActorRoleGrant", "App05TripOperator" };

        try
        {
            await Phase("start", "Start", morning);
            var beforeCutoff = await DevF01Evidence.Capture(run, ProtectedTables);
            // Discover the current seeded trip only in each already-owned database.
            var trips = new Dictionary<string, Guid>();
            foreach (string tenant in DemoRun.Tenants)
            {
                await run.Verify(tenant, app03Session: true);
                await using var db = new SqlConnection(run.Connection(tenant));
                trips[tenant] = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                    SELECT Id FROM dbo.Trip WHERE TenantId=@Tenant AND BusinessDate=@Day AND Code=@Code
                    """, new { Tenant=tenant, Day=morning.Date, Code="DEV-" + firstDay.ToString("yyyyMMdd") + "-B" }, cancellationToken:ct));
            }
            var rolesBeforeDenials = await DevF01Evidence.Capture(run, roleTables);
            await Reject("peer-case-trip", "current nonclosed preparation trip",
                () => App03DevSession.ProvisionTrialCaseRoles(source, run.Id, "tenant-a", trips["tenant-b"]));
            await Reject("wrong-source", "exact clean creating source",
                () => App03DevSession.Run("AdvanceTrialCutoff", root, new string(source[0] == '0' ? '1' : '0', 40), run.Id, businessDate: firstDay));
            await Reject("invalid-case-tenant", "valid preparation tenant and trip",
                () => App03DevSession.ProvisionTrialCaseRoles(source, run.Id, "invalid", Guid.NewGuid()));
            await Reject("empty-case-trip", "valid preparation tenant and trip",
                () => App03DevSession.ProvisionTrialCaseRoles(source, run.Id, "tenant-a", Guid.Empty));
            await Reject("unknown-case-trip", "current nonclosed preparation trip",
                () => App03DevSession.ProvisionTrialCaseRoles(source, run.Id, "tenant-a", Guid.NewGuid()));
            await Reject("wrong-source-case-provision", "exact clean creating source",
                () => App03DevSession.ProvisionTrialCaseRoles(new string(source[0] == '0' ? '1' : '0', 40), run.Id, "tenant-a", Guid.NewGuid()));
            await Reject("wrong-day", "current bootstrap business date",
                () => App03DevSession.Run("AdvanceTrialCutoff", root, source, run.Id, businessDate: firstDay.AddDays(1)));
            foreach (string tenant in DemoRun.Tenants)
            {
                await Reject("wrong-mode-" + tenant, "manifest/database marker mismatch",
                    () => App03OwnerTrialPreparation.Verify(run.Connection(tenant), run.Id, tenant, source,
                        mode == "CashOnlyB" ? "MixedAB" : "CashOnlyB"));
                await Reject("absent-mode-" + tenant, "manifest/database marker mismatch",
                    () => App03OwnerTrialPreparation.Verify(run.Connection(tenant), run.Id, tenant, source, null));
            }
            await Reject("qualification-resume", "qualification-only authority",
                () => App03DevSession.Run("Resume", root, source, run.Id, _ => Task.CompletedTask,
                    successor: true, ownerB01WarehouseQualification: true));
            var rolesAfterDenials = await DevF01Evidence.Capture(run, roleTables);
            Require(rolesBeforeDenials.SequenceEqual(rolesAfterDenials), "Denied provisioning changed roles or scopes.");
            foreach (string tenant in DemoRun.Tenants)
            {
                Guid trip = trips[tenant];
                string maker = App03TrialCaseRoles.Maker(trip), checker = App03TrialCaseRoles.Checker(trip);
                var before = await DevF01Evidence.Capture(run, roleTables);
                await App03DevSessionEvidence.RunScript(script, run.Id, ct, "ProvisionTrialCaseRoles",
                    "-CaseTenant", tenant, "-CaseTrip", trip.ToString("D"));
                var after = await DevF01Evidence.Capture(run, roleTables);
                Require(before.Where(r=>r.Tenant!=tenant).SequenceEqual(after.Where(r=>r.Tenant!=tenant)),
                    "CASE provisioning changed peer role rows.");
                await using var db = new SqlConnection(run.Connection(tenant));
                var args = new { Tenant=tenant, Maker=maker, Checker=checker };
                var grants = (await db.QueryAsync<CaseGrant>(new CommandDefinition("""
                    SELECT ActorId,RoleCode,IsActive,ChangedBy FROM dbo.App02ActorRoleGrant
                    WHERE TenantId=@Tenant AND ActorId IN (@Maker,@Checker) ORDER BY ActorId,RoleCode
                    """, args, cancellationToken:ct))).ToArray();
                var scopes = (await db.QueryAsync<CaseScope>(new CommandDefinition("""
                    SELECT ActorId,TripId,IsActive FROM dbo.App05TripOperator
                    WHERE TenantId=@Tenant AND ActorId IN (@Maker,@Checker) ORDER BY ActorId,TripId
                    """, args, cancellationToken:ct))).ToArray();
                Require(grants.Length==2 && grants.Any(g=>g==new CaseGrant(maker,"cashier_supervisor",true,App03TrialCaseRoles.Provisioner))
                    && grants.Any(g=>g==new CaseGrant(checker,"case_checker",true,App03TrialCaseRoles.Provisioner))
                    && scopes.Length==2 && scopes.Contains(new CaseScope(maker,trip,true))
                    && scopes.Contains(new CaseScope(checker,trip,true)), "Unexpected CASE grant or trip scope.");
                await App03DevSessionEvidence.RunScript(script, run.Id, ct, "ProvisionTrialCaseRoles",
                    "-CaseTenant", tenant, "-CaseTrip", trip.ToString("D"));
                var replay = await DevF01Evidence.Capture(run, roleTables);
                Require(after.SequenceEqual(replay), "CASE provisioning replay changed grant rows.");
                caseProofs.Add(new(tenant,trip,grants,scopes,before,after,replay,false,false));
            }
            var beforeClock = await ReadClock();
            Require(beforeClock == morning, "Denied operation changed clock.");
            await App03DevSessionEvidence.RunScript(script, run.Id, ct, "AdvanceTrialCutoff", "-BusinessDate", firstDay.ToString("yyyy-MM-dd"));
            var afterClock = await ReadClock();
            Require(afterClock == cutoff, "Cutoff did not advance by exactly one hour.");
            await App03DevSessionEvidence.RunScript(script, run.Id, ct, "AdvanceTrialCutoff", "-BusinessDate", firstDay.ToString("yyyy-MM-dd"));
            var retryClock = await ReadClock();
            Require(retryClock == cutoff, "Same-date cutoff retry changed clock.");
            var afterCutoff = await DevF01Evidence.Capture(run, ProtectedTables);
            cutoffProof = new(beforeClock, afterClock, retryClock, beforeCutoff, afterCutoff);
            Require(beforeCutoff.SequenceEqual(afterCutoff),
                "Cutoff or denied operation changed protected business rows.");
            await Phase("resume-cutoff", "Resume", cutoff);
            Require(stages[0].AfterBusiness.SequenceEqual(stages[1].BeforeBusiness),
                "Same-day Resume changed protected business rows.");
            for (int i=0;i<caseProofs.Count;i++)
            {
                var proof=caseProofs[i];
                var revoked=await DevF01Evidence.Capture(run,roleTables);
                await Reject("revoked-case-"+proof.Tenant,"no automatic repair",
                    ()=>App03DevSession.ProvisionTrialCaseRoles(source,run.Id,proof.Tenant,proof.TripId));
                var afterRevoked=await DevF01Evidence.Capture(run,roleTables);
                Require(revoked.SequenceEqual(afterRevoked),"Denied provisioning restored or changed a revoked grant.");
                caseProofs[i]=proof with {RevokedRetryDenied=true};
            }
            await App03DevSessionEvidence.RunScript(script, run.Id, ct, "NextDay", "-BusinessDate", firstDay.AddDays(1).ToString("yyyy-MM-dd"));
            await Phase("next-day", "Resume", App03DayBootstrap.Clock(firstDay.AddDays(1)));
            for (int i = 0; i < caseProofs.Count; i++)
            {
                var proof = caseProofs[i];
                var beforeOld = await DevF01Evidence.Capture(run, roleTables);
                await Reject("old-day-case-" + proof.Tenant, "current nonclosed preparation trip",
                    () => App03DevSession.ProvisionTrialCaseRoles(source, run.Id, proof.Tenant, proof.TripId));
                var afterOld = await DevF01Evidence.Capture(run, roleTables);
                Require(beforeOld.SequenceEqual(afterOld), "Old-day provisioning changed role rows.");
                await using var db = new SqlConnection(run.Connection(proof.Tenant));
                var active = await db.QuerySingleAsync<bool>(new CommandDefinition("""
                    SELECT IsActive FROM dbo.App02ActorRoleGrant WHERE TenantId=@Tenant AND ActorId=@Checker AND RoleCode='case_checker'
                    """, new { proof.Tenant, Checker=App03TrialCaseRoles.Checker(proof.TripId) }, cancellationToken:ct));
                var makerScopeActive = await db.QuerySingleAsync<bool>(new CommandDefinition("""
                    SELECT IsActive FROM dbo.App05TripOperator
                    WHERE TenantId=@Tenant AND ActorId=@Maker AND TripId=@Trip
                    """, new { proof.Tenant, Maker=App03TrialCaseRoles.Maker(proof.TripId), Trip=proof.TripId },
                    cancellationToken:ct));
                Require(!active && !makerScopeActive, "Resume or NextDay reactivated a revoked role or trip scope.");
                caseProofs[i] = proof with { RevocationPersisted = true };
                int signedIndex = signedCases.FindIndex(p => p.Tenant == proof.Tenant);
                Require(signedIndex >= 0, "Missing signed CASE identity proof.");
                signedCases[signedIndex] = signedCases[signedIndex] with { ScopeRevocationPersisted = true };
            }
            await File.WriteAllTextAsync(Path.Combine(output,"case-role-provision.json"),
                JsonSerializer.Serialize(caseProofs,Json),ct);
            await File.WriteAllTextAsync(Path.Combine(output,"signed-case-identity.json"),
                JsonSerializer.Serialize(signedCases,Json),ct);
            Require(stages.Select(s => s.WebOrigin).Distinct().Count() == 1, "Preparation origin changed.");
            for (int i = 1; i < stages.Count; i++)
            {
                Require(Math.Min(stages[i].ApiStartUtcTicks,stages[i].ViteStartUtcTicks)
                    >= Math.Max(stages[i-1].ApiExitUtcTicks,stages[i-1].ViteExitUtcTicks),
                    "Resume did not start after both prior instances exited.");
                Require(stages[0].AfterDatabases.SequenceEqual(stages[i].BeforeDatabases)
                    && stages[0].AfterDatabases.SequenceEqual(stages[i].AfterDatabases), "Preparation database identity changed.");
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
                removed = !App03DevSession.HasManifest(run.Id)
                    && !await run.Exists("tenant-a") && !await run.Exists("tenant-b");
            }
            finally
            {
                await File.WriteAllTextAsync(Path.Combine(output, "preparation-review.json"), JsonSerializer.Serialize(new
                {
                    schema = "B01E4_PREPARATION_LIFECYCLE_V1", mode, source,
                    sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
                    runId = run.Id, workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    status = passed && removed ? "PREPARATION_VERIFIED" : "INCOMPLETE_OR_FAILED",
                    ownerLotWriteAdmission = "DISABLED", physicalOwnerTrial = "NOT_VERIFIED",
                    stages, rejections, cutoffProof, caseProofs, signedCases, removed
                }, Json));
            }
        }
        Require(passed && removed, "B01E.4 preparation or owned cleanup failed.");

        async Task Reject(string label, string message, Func<Task> action)
        {
            try { await action(); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(message, StringComparison.OrdinalIgnoreCase))
            {
                rejections.Add(label);
                return;
            }
            throw new InvalidOperationException("Expected rejection not observed: " + label);
        }

        async Task<DateTime> ReadClock()
        {
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifest, ct));
            var value = doc.RootElement;
            Require(value.GetProperty("OwnerTrialPreparation").GetString() == mode
                && value.GetProperty("CreatedSource").GetString() == source
                && value.GetProperty("Ready").GetBoolean(), "Preparation manifest identity differs.");
            var clock = value.GetProperty("ClockUtc").GetDateTime();
            Require(await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(manifest)!, "clock.utc"), ct) == clock.ToString("O"),
                "Published clock differs from manifest.");
            return clock;
        }

        async Task<DatabaseIdentity[]> Databases()
        {
            var rows = new List<DatabaseIdentity>();
            foreach (string tenant in DemoRun.Tenants)
            {
                await run.Verify(tenant, app03Session: true);
                await App03OwnerTrialPreparation.Verify(run.Connection(tenant), run.Id, tenant, source, mode);
                await using var db = new SqlConnection(run.Connection(tenant));
                var row = await db.QuerySingleAsync<DatabaseIdentity>(new CommandDefinition("""
                    SELECT DB_NAME() AS Name, CAST(DB_ID() AS int) AS DatabaseId, d.create_date AS CreatedAt,
                        p.RunId, p.TenantId, p.CreatedSource, p.Mode
                    FROM sys.databases d CROSS JOIN dbo.LocalApp03OwnerTrialPreparation p
                    WHERE d.database_id=DB_ID() AND p.Slot=1
                    """, cancellationToken: ct));
                Require(row.Name == run.Name(tenant) && row.RunId == run.Id && row.TenantId == tenant
                    && row.CreatedSource == source && row.Mode == mode, "Preparation SQL marker differs.");
                rows.Add(row);
            }
            Require(rows[0].DatabaseId != rows[1].DatabaseId, "Tenant database identities are not distinct.");
            return rows.ToArray();
        }

        async Task<App03DevHost> Open(string operation)
        {
            var ready = new TaskCompletionSource<App03DevHost>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostTask = App03DevSession.Run(operation, root, source, run.Id, host =>
            {
                ready.SetResult(host);
                return Task.CompletedTask;
            }, successor: operation == "Start", ownerTrialPreparation: operation == "Start" ? mode : null);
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

        async Task<int> Status(App03DevHost host, string token, string route, bool post)
        {
            using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get,
                $"http://127.0.0.1:{App02c1Dev.ApiPort}" + route);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (post) request.Content = JsonContent.Create(new { });
            using var response = await host.Client.SendAsync(request, ct);
            return (int)response.StatusCode;
        }

        async Task<JsonElement> CaseIdentity(App03DevHost host,string token,string tenant,Guid trip,string actor,string role)
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,host.WebUrl+"/api/synthetic/app03/session");
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            using var response=await host.Client.SendAsync(request,ct);
            Require(response.StatusCode==HttpStatusCode.OK,"Signed preparation identity denied.");
            using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var body=doc.RootElement.Clone();
            var identity=body.GetProperty("trialCasePreparation");
            Require(body.GetProperty("tenantId").GetString()==tenant && body.GetProperty("actorId").GetString()==actor
                && body.GetProperty("sessionId").GetString()==run.Id
                && body.GetProperty("businessDate").GetString()==firstDay.ToString("yyyy-MM-dd")
                && identity.GetProperty("tripId").GetGuid()==trip
                && identity.GetProperty("roleCode").GetString()==role && identity.GetProperty("mode").GetString()==mode
                && identity.GetProperty("admission").GetString()=="DISABLED"
                && !body.GetProperty("sales").GetBoolean() && !body.GetProperty("warehouse").GetBoolean()
                && !body.GetProperty("cashDiscrepancyWork").GetBoolean()
                && !body.GetProperty("ownerBLotWarehouse").GetBoolean(),"Signed preparation identity scope differs.");
            return body;
        }

        async Task Phase(string phase, string operation, DateTime expectedClock)
        {
            var host = await Open(operation);
            using var api = Process.GetProcessById(host.ApiPid);
            using var vite = Process.GetProcessById(host.VitePid);
            Require(!api.SafeHandle.IsInvalid && !vite.SafeHandle.IsInvalid && !api.HasExited && !vite.HasExited,
                "Preparation live process handles unavailable.");
            long apiStart=api.StartTime.ToUniversalTime().Ticks, viteStart=vite.StartTime.ToUniversalTime().Ticks;
            Require(!api.HasExited && !vite.HasExited && api.Id!=vite.Id,"Preparation host instance missing.");
            var clock = await ReadClock();
            Require(clock == expectedClock, "Preparation phase clock differs.");
            var dbBefore = await Databases();
            var businessBefore = await DevF01Evidence.Capture(run, ProtectedTables);
            if (phase == "start")
            {
                await Reject("live-cutoff", "in use", () => App03DevSession.Run(
                    "AdvanceTrialCutoff", root, source, run.Id, businessDate: firstDay));
                await Reject("live-case-provision", "in use", () => App03DevSession.ProvisionTrialCaseRoles(
                    source, run.Id, "tenant-a", Guid.NewGuid()));
            }
            var old = new List<int>();
            foreach (string token in oldTokens)
            {
                int status = await Status(host, token, "/api/synthetic/app03/session", false);
                old.Add(status);
                Require(status == 401, "Prior host credential accepted.");
            }
            string peerReceiver = host.PeerReceiverToken ?? throw new InvalidOperationException("Missing peer warehouse credential.");
            oldTokens = [host.SourceToken, host.PeerToken, host.ReceiverToken, peerReceiver];
            bool noQualification = host.CloseCredentials is not null
                && !host.CloseCredentials.Keys.Any(key => key.Contains("W3C", StringComparison.Ordinal));
            Require(noQualification, "Preparation unexpectedly received qualification-only credentials.");
            var denials = new List<Denial>();
            foreach (var (tenant, sales, warehouse) in new[]
            {
                ("tenant-a", host.SourceToken, host.ReceiverToken), ("tenant-b", host.PeerToken, peerReceiver)
            })
            {
                Require(await Status(host, sales, "/api/synthetic/app03/session", false) == 200, "Sales session missing.");
                Require(await Status(host, warehouse, "/api/synthetic/app03/session", false) == 200, "Warehouse session missing.");
                foreach (var (route, token) in WarehouseRoutes.Select(route => (route, warehouse))
                    .Concat(SalesRoutes.Select(route => (route, sales))))
                {
                    int status = await Status(host, token, route, true);
                    denials.Add(new(tenant, route, status));
                    await File.WriteAllTextAsync(Path.Combine(output, phase + "-denials.json"), JsonSerializer.Serialize(denials, Json), ct);
                    Require(status == 404, "Preparation exposed a restricted route: " + route);
                }
            }
            var issue=host.TrialCaseCredential ?? throw new InvalidOperationException("Preparation role selector missing.");
            var caseBefore=await DevF01Evidence.Capture(run,caseGuardTables);
            if (phase=="resume-cutoff")
            {
                foreach (var proof in caseProofs)
                {
                    string tenant=proof.Tenant; Guid trip=proof.TripId;
                    string peer=tenant=="tenant-a"?"tenant-b":"tenant-a";
                    string makerChoice=$"case-maker {tenant} {trip:D}",checkerChoice=$"case-checker {tenant} {trip:D}";
                    string maker=await issue(makerChoice)??throw new InvalidOperationException("Maker identity not issued.");
                    string checker=await issue(checkerChoice)??throw new InvalidOperationException("Checker identity not issued.");
                    caseTokens.Add(tenant,(maker,checker));
                    var makerIdentity=await CaseIdentity(host,maker,tenant,trip,App03TrialCaseRoles.Maker(trip),"cashier_supervisor");
                    var checkerIdentity=await CaseIdentity(host,checker,tenant,trip,App03TrialCaseRoles.Checker(trip),"case_checker");
                    var makerGuards=new List<int>(); var checkerGuards=new List<int>();
                    foreach (string path in caseGuardRoutes)
                    {
                        bool post=path.Contains("/app02d3/",StringComparison.Ordinal);
                        makerGuards.Add(await Status(host,maker,path,post));
                        checkerGuards.Add(await Status(host,checker,path,post));
                    }
                    Require(makerGuards.All(x=>x==401)&&checkerGuards.All(x=>x==401),"Preparation role accepted a business route.");
                    bool peerDenied=await issue($"case-maker {peer} {trip:D}") is null;
                    bool unknownDenied=await issue($"case-checker {tenant} {Guid.NewGuid():D}") is null;
                    Require(peerDenied&&unknownDenied,"Selector issued out-of-scope credential.");
                    // Scratch test only: revoke the Maker trip assignment while leaving its
                    // role grant live, then independently revoke the Checker role grant.
                    await using var db=new SqlConnection(run.Connection(tenant));
                    Require(await db.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.App05TripOperator SET IsActive=0
                        WHERE TenantId=@Tenant AND ActorId=@Maker AND TripId=@Trip AND IsActive=1
                        """,new {Tenant=tenant,Maker=App03TrialCaseRoles.Maker(trip),Trip=trip},
                        cancellationToken:ct))==1,"Expected one live Maker trip assignment.");
                    int scopeRevokedStatus=await Status(host,maker,"/api/synthetic/app03/session",false);
                    bool scopeRevokedIssueDenied=await issue(makerChoice) is null;
                    Require(scopeRevokedStatus==403 && scopeRevokedIssueDenied,"Revoked trip scope still accepted.");
                    Require(await db.QuerySingleAsync<int>(new CommandDefinition("""
                        SELECT COUNT(*) FROM dbo.App02ActorRoleGrant
                        WHERE TenantId=@Tenant AND ActorId=@Maker AND RoleCode='cashier_supervisor' AND IsActive=1
                        """,new {Tenant=tenant,Maker=App03TrialCaseRoles.Maker(trip)},cancellationToken:ct))==1,
                        "Maker role must remain active during trip-scope refusal.");
                    // Checker role revocation is a separate live-authority witness.

                    Require(await db.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.App02ActorRoleGrant SET IsActive=0
                        WHERE TenantId=@Tenant AND ActorId=@Checker AND RoleCode='case_checker'
                        """,new {Tenant=tenant,Checker=App03TrialCaseRoles.Checker(trip)},cancellationToken:ct))==1,
                        "Expected one live checker grant.");
                    int revokedStatus=await Status(host,checker,"/api/synthetic/app03/session",false);
                    bool revokedIssueDenied=await issue(checkerChoice) is null;
                    Require(revokedStatus==403&&revokedIssueDenied,"Revoked identity still accepted.");
                    signedCases.Add(new(tenant,trip,makerIdentity,checkerIdentity,makerGuards.ToArray(),checkerGuards.ToArray(),
                        peerDenied,unknownDenied,revokedStatus,revokedIssueDenied,
                        scopeRevokedStatus,scopeRevokedIssueDenied,false,[],false));
                }
            }
            if (phase=="next-day")
            {
                for(int i=0;i<signedCases.Count;i++)
                {
                    var proof=signedCases[i];
                    var tokens=caseTokens[proof.Tenant];
                    int[] statuses=[await Status(host,tokens.Maker,"/api/synthetic/app03/session",false),
                        await Status(host,tokens.Checker,"/api/synthetic/app03/session",false)];
                    bool oldDayDenied=await issue($"case-maker {proof.Tenant} {proof.TripId:D}") is null;
                    Require(statuses.All(s=>s==401)&&oldDayDenied,"Old CASE identity accepted.");
                    signedCases[i]=proof with {OldTokenStatuses=statuses,OldDayIssueDenied=oldDayDenied};
                }
            }
            var caseAfter=await DevF01Evidence.Capture(run,caseGuardTables);
            Require(caseBefore.SequenceEqual(caseAfter),"Signed preparation probes changed CASE or cash evidence.");
            await File.WriteAllTextAsync(Path.Combine(output,phase+"-case-guard-sql.json"),
                JsonSerializer.Serialize(new {before=caseBefore,after=caseAfter},Json),ct);
            var after = await DevF01Evidence.Capture(run, ProtectedTables);
            Require(businessBefore.SequenceEqual(after), "Containment probes changed protected business rows.");
            await Stop();
            Require(api.HasExited && vite.HasExited, "Stop left a child process running.");
            var dbAfter = await Databases();
            var businessAfterStop = await DevF01Evidence.Capture(run, ProtectedTables);
            Require(dbBefore.SequenceEqual(dbAfter) && after.SequenceEqual(businessAfterStop),
                "Stop changed owned databases or protected business rows.");
            var stage = new Stage(phase, clock, host.WebUrl, host.ApiPid, host.VitePid,
                apiStart,viteStart,api.ExitTime.ToUniversalTime().Ticks,vite.ExitTime.ToUniversalTime().Ticks,dbBefore, dbAfter,
                businessBefore, after, denials.ToArray(), old.ToArray(), api.HasExited, vite.HasExited, noQualification);
            stages.Add(stage);
            await File.WriteAllTextAsync(Path.Combine(output, phase + "-sql.json"), JsonSerializer.Serialize(stage, Json), ct);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
