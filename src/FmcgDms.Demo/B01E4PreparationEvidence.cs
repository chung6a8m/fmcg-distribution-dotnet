using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Preparation lifecycle only: does not admit Owner lot writes or provision CASE roles.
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
    private sealed record Stage(string Phase, DateTime ClockUtc, string WebOrigin, int ApiPid, int VitePid,
        DatabaseIdentity[] BeforeDatabases, DatabaseIdentity[] AfterDatabases,
        DevF01Evidence.TableState[] BeforeBusiness, DevF01Evidence.TableState[] AfterBusiness,
        Denial[] Denials, int[] OldCredentialStatuses, bool ApiExited, bool ViteExited, bool NoQualificationCredentials);

    internal static async Task Run(string root, string source)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("B01E.4 requires Windows LocalDB.");
        App03OwnerTrialPreparation.RequireSource(source, source);
        foreach (string mode in new[] { "CashOnlyB", "MixedAB" })
            await RunMode(root, source, mode);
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

        try
        {
            await Phase("start", "Start", morning);
            var beforeCutoff = await DevF01Evidence.Capture(run, ProtectedTables);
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
            await App03DevSessionEvidence.RunScript(script, run.Id, ct, "NextDay", "-BusinessDate", firstDay.AddDays(1).ToString("yyyy-MM-dd"));
            await Phase("next-day", "Resume", App03DayBootstrap.Clock(firstDay.AddDays(1)));
            Require(stages.Select(s => s.WebOrigin).Distinct().Count() == 1, "Preparation origin changed.");
            for (int i = 1; i < stages.Count; i++)
            {
                Require(stages[i - 1].ApiPid != stages[i].ApiPid && stages[i - 1].VitePid != stages[i].VitePid,
                    "Resume did not replace the host processes.");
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
                    stages, rejections, cutoffProof, removed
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

        async Task Phase(string phase, string operation, DateTime expectedClock)
        {
            var host = await Open(operation);
            using var api = Process.GetProcessById(host.ApiPid);
            using var vite = Process.GetProcessById(host.VitePid);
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
            var after = await DevF01Evidence.Capture(run, ProtectedTables);
            Require(businessBefore.SequenceEqual(after), "Containment probes changed protected business rows.");
            await Stop();
            Require(api.HasExited && vite.HasExited, "Stop left a child process running.");
            var dbAfter = await Databases();
            var businessAfterStop = await DevF01Evidence.Capture(run, ProtectedTables);
            Require(dbBefore.SequenceEqual(dbAfter) && after.SequenceEqual(businessAfterStop),
                "Stop changed owned databases or protected business rows.");
            var stage = new Stage(phase, clock, host.WebUrl, host.ApiPid, host.VitePid, dbBefore, dbAfter,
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
