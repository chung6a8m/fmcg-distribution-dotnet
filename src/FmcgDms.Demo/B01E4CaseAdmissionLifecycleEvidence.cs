using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Dedicated evidence runner only; no work-purpose credential or Owner lot-write
// admission is issued. Never operate on an existing Owner session.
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
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static async Task RunMode(string root, string source, string mode)
    {
        var run = new DemoRun(Guid.NewGuid().ToString("N"));
        string output = Directory.CreateDirectory(Path.Combine(root, "TestResults",
            "b01e4-case-admission-lifecycle", mode, run.Id)).FullName;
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
            await Phase("resume", "Resume", firstDay);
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
                        schema = "B01E4_CASE_ADMISSION_LIFECYCLE_V1", mode, source,
                        sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
                        runId = run.Id, workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                        workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                        admissionVersion = version, status = passed && removed ? "LIFECYCLE_VERIFIED" : "INCOMPLETE_OR_FAILED",
                        ownerLotWriteAdmission = "DISABLED", signedCaseWork = "NOT_ISSUED", physicalOwnerTrial = "NOT_VERIFIED",
                        stages, rejections, removed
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

        async Task<int> Status(App03DevHost host, string token, string route, bool post)
        {
            using var request = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get,
                $"http://127.0.0.1:{App02c1Dev.ApiPort}" + route);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (post) request.Content = JsonContent.Create(new { });
            using var response = await host.Client.SendAsync(request, ct);
            return (int)response.StatusCode;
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
