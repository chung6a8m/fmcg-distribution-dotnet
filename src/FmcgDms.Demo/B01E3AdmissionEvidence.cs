using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Containment and persistent launcher witness only. No positive lot-write admission.
internal static class B01E3AdmissionEvidence
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] BusinessTables =
    [
        "PhysicalStockBalance", "PhysicalStockOpening", "PhysicalStockMovement",
        "StockPool", "StockRight", "BQuota", "BusinessCommand", "BusinessSource",
        "LedgerEffect", "SaleDelivery", "ReceivableOpenItem", "CashReceipt",
        "F03Lot", "F03LotIssue", "TripManifestLine"
    ];
    private static readonly string[] VerifierRoutes =
    [
        "/__b01b-verifier/quota", "/__b01b-verifier/open", "/__b01b-verifier/load",
        "/api/synthetic/app02d2/b01d/preview", "/api/synthetic/app02d2/b01d/sales"
    ];
    private sealed record BrowserReceipt(string RunId, string Phase, string Tenant, string BusinessDate,
        string Code, Guid CommandId, Guid WarehouseId, int OriginalPosts, int? LookupStatus,
        int? PeerLookupStatus, Guid TripId, bool LotSaleVerifier, int LotLines, int PreviewStatus, int SaleStatus);
    private sealed record DatabaseIdentity(string Name, int DatabaseId, DateTime CreatedAt, string Owner,
        string Nonce, string Tenant, string SessionRunId, string BoundTenant);
    private sealed record WarehouseCommand(string Tenant, Guid Id, string Code, string LocationKind,
        bool IsActive, string Version, Guid CommandId, string ActorId, string CommandKind,
        int HttpStatus, string OutcomeCode, Guid ResultId, string RequestHash, int Warehouses, int Commands,
        int PeerWarehouseRows, int PeerCommandRows);
    private sealed record Denial(string Tenant, string Route, int Status);
    private sealed record Stage(string Phase, string BusinessDate, string WebOrigin, int ApiPid, int VitePid,
        BrowserReceipt[] Browser, DatabaseIdentity[] BeforeDatabases, DatabaseIdentity[] AfterDatabases,
        WarehouseCommand[] Sql, DevF01Evidence.TableState[] BeforeBusiness, DevF01Evidence.TableState[] AfterBusiness,
        Denial[] Denials, bool ApiExited, bool ViteExited, int? OldCredentialStatus);

    internal static async Task Run(string root, string source)
    {
        var run = new DemoRun(Guid.NewGuid().ToString("N"));
        string folder = Directory.CreateDirectory(Path.Combine(root, "TestResults", "b01e3", run.Id)).FullName;
        string script = Path.Combine(root, "scripts", "Run-App03Dev.ps1");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        Task? hostTask = null;
        var stages = new List<Stage>();
        bool passed = false, removed = false;
        string? oldToken = null;
        try
        {
            await Phase("start", "Start", "2026-11-23");
            await Phase("resume", "Resume", "2026-11-23");
            await App03DevSessionEvidence.RunScript(script, run.Id, ct, "NextDay", "-BusinessDate", "2026-11-24");
            await Phase("next-day", "Resume", "2026-11-24");

            Require(stages.Count == 3, "Three launcher stages are required.");
            Require(stages.Select(s => s.WebOrigin).Distinct().Count() == 1, "Browser origin changed.");
            for (int i = 1; i < stages.Count; i++)
            {
                Require(stages[i].ApiPid != stages[i - 1].ApiPid && stages[i].VitePid != stages[i - 1].VitePid,
                    "Resume did not start new host processes.");
                Require(stages[0].AfterDatabases.SequenceEqual(stages[i].BeforeDatabases)
                    && stages[0].AfterDatabases.SequenceEqual(stages[i].AfterDatabases), "Database identity changed.");
                Require(stages[0].Sql.SequenceEqual(stages[i].Sql), "Warehouse or original command changed across Resume.");
                Require(stages[i].OldCredentialStatus == 401, "Old host signing credential was not rejected.");
            }
            Require(stages[0].AfterBusiness.SequenceEqual(stages[1].BeforeBusiness),
                "Same-day Stop/Resume changed protected business tables.");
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
                await File.WriteAllTextAsync(Path.Combine(folder, "admission-review.json"),
                    JsonSerializer.Serialize(new
                    {
                        schema = "B01E3_ADMISSION_CONTAINMENT_V1",
                        source, sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
                        runId = run.Id, workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                        workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                        status = passed && removed ? "CONTAINMENT_VERIFIED" : "INCOMPLETE_OR_FAILED",
                        ownerLotWriteAdmission = "DISABLED", integratedLotJourney = "NOT_VERIFIED",
                        stages, removed
                    }, Json));
            }
        }
        Require(passed && removed, "B01E.3 containment or owned cleanup failed.");

        async Task<App03DevHost> Open(string operation)
        {
            var ready = new TaskCompletionSource<App03DevHost>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostTask = App03DevSession.Run(operation, root, source, run.Id, host =>
            {
                ready.SetResult(host);
                return Task.CompletedTask;
            }, settlement: true, finance: true, successor: true);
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

        async Task Phase(string phase, string operation, string date)
        {
            var host = await Open(operation);
            using var api = Process.GetProcessById(host.ApiPid);
            using var vite = Process.GetProcessById(host.VitePid);
            int? oldCredentialStatus = null;
            if (oldToken is not null)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    host.WebUrl + "/api/synthetic/app03/session");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", oldToken);
                using var response = await host.Client.SendAsync(request, ct);
                oldCredentialStatus = (int)response.StatusCode;
                Require(response.StatusCode == HttpStatusCode.Unauthorized, "Prior process token accepted.");
            }
            oldToken = host.SourceToken;
            var dbBefore = await Databases();
            var businessBefore = await DevF01Evidence.Capture(run, BusinessTables);
            var denials = new List<Denial>();
            foreach (var (tenant, token) in new[] { ("tenant-a", host.SourceToken), ("tenant-b", host.PeerToken) })
            foreach (string route in VerifierRoutes)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{App02c1Dev.ApiPort}" + route);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Content = JsonContent.Create(new { });
                using var response = await host.Client.SendAsync(request, ct);
                denials.Add(new(tenant, route, (int)response.StatusCode));
                // Retain the observed status before asserting, including a surprising failure.
                await File.WriteAllTextAsync(Path.Combine(folder, phase + "-http-denials.json"),
                    JsonSerializer.Serialize(denials, Json), ct);
                Require(response.StatusCode == HttpStatusCode.NotFound, $"Verifier route exposed: {tenant} {route}.");
            }
            await Browser(host, phase, date);
            var receipts = new List<BrowserReceipt>();
            foreach (string tenant in DemoRun.Tenants)
            {
                var receipt = JsonSerializer.Deserialize<BrowserReceipt>(
                    await File.ReadAllTextAsync(Path.Combine(folder, $"{phase}-{tenant}.json"), ct), Json)
                    ?? throw new InvalidOperationException("Missing browser receipt.");
                Require(receipt.RunId == run.Id && receipt.Phase == phase && receipt.Tenant == tenant
                    && receipt.BusinessDate == date && receipt.CommandId != Guid.Empty && receipt.WarehouseId != Guid.Empty
                    && receipt.TripId != Guid.Empty && receipt.Code == Code(tenant)
                    && !receipt.LotSaleVerifier && receipt.LotLines == 0
                    && receipt.PreviewStatus == 404 && receipt.SaleStatus == 404
                    && receipt.OriginalPosts == (phase == "start" ? 1 : 0)
                    && (phase == "start" ? receipt.LookupStatus is null && receipt.PeerLookupStatus is null
                        : receipt.LookupStatus == 200 && receipt.PeerLookupStatus == 404),
                    "Browser receipt identity or disposition differs.");
                receipts.Add(receipt);
            }
            Require(receipts[0].CommandId != receipts[1].CommandId && receipts[0].WarehouseId != receipts[1].WarehouseId,
                "Tenant evidence reused identity.");
            var businessAfter = await DevF01Evidence.Capture(run, BusinessTables);
            Require(businessBefore.SequenceEqual(businessAfter), "Browser master/denial probes changed stock or financial history.");
            await Stop();
            Require(api.HasExited && vite.HasExited, "Stop left a child process running.");
            var dbAfter = await Databases();
            Require(dbBefore.SequenceEqual(dbAfter), "Stop changed database identity.");
            var sql = new List<WarehouseCommand>();
            foreach (var receipt in receipts)
                sql.Add(await Warehouse(receipt, receipts.Single(r => r.Tenant != receipt.Tenant)));
            var businessAfterStop = await DevF01Evidence.Capture(run, BusinessTables);
            Require(businessAfter.SequenceEqual(businessAfterStop), "Stop changed business rows.");
            var stage = new Stage(phase, date, host.WebUrl, host.ApiPid, host.VitePid, receipts.ToArray(),
                dbBefore, dbAfter, sql.ToArray(), businessBefore, businessAfter, denials.ToArray(),
                api.HasExited, vite.HasExited, oldCredentialStatus);
            stages.Add(stage);
            await File.WriteAllTextAsync(Path.Combine(folder, phase + "-sql.json"), JsonSerializer.Serialize(stage, Json), ct);
        }

        async Task<DatabaseIdentity[]> Databases()
        {
            var rows = new List<DatabaseIdentity>();
            foreach (string tenant in DemoRun.Tenants)
            {
                await run.Verify(tenant, app03Session: true);
                await using var db = new SqlConnection(run.Connection(tenant));
                var row = await db.QuerySingleAsync<DatabaseIdentity>(new CommandDefinition("""
                    SELECT DB_NAME() AS Name, DB_ID() AS DatabaseId, d.create_date AS CreatedAt,
                           o.RunId AS Owner,m.Nonce,s.TenantId AS Tenant,s.RunId AS SessionRunId,
                           b.TenantId AS BoundTenant
                    FROM sys.databases d CROSS JOIN dbo.LocalDemoOwner o CROSS JOIN dbo.App00ScratchMarker m
                    CROSS JOIN dbo.LocalApp03Session s CROSS JOIN dbo.AppTenantBinding b
                    WHERE d.database_id=DB_ID() AND b.Slot=1
                    """, cancellationToken: ct));
                Require(row.Name == run.Name(tenant) && row.Owner == run.Id && row.Nonce == run.Id
                    && row.SessionRunId == run.Id && row.Tenant == tenant && row.BoundTenant == tenant,
                    "Database ownership or binding differs.");
                rows.Add(row);
            }
            Require(rows[0].DatabaseId != rows[1].DatabaseId, "Tenant databases are not distinct.");
            return rows.ToArray();
        }

        async Task<WarehouseCommand> Warehouse(BrowserReceipt own, BrowserReceipt peer)
        {
            await run.Verify(own.Tenant, app03Session: true);
            await using var db = new SqlConnection(run.Connection(own.Tenant));
            var row = await db.QuerySingleAsync<WarehouseCommand>(new CommandDefinition("""
                SELECT l.TenantId AS Tenant,l.Id,l.Code,l.Kind AS LocationKind,l.IsActive,
                       CONVERT(varchar(16),CONVERT(binary(8),l.RowVersion),2) AS Version,
                       c.CommandId,c.ActorId,c.Kind AS CommandKind,CAST(c.HttpStatus AS int) AS HttpStatus,c.Code AS OutcomeCode,c.ResultId,
                       CONVERT(varchar(64),c.RequestHash,2) AS RequestHash,
                       (SELECT COUNT(*) FROM dbo.StockLocation WHERE Code=@Code) AS Warehouses,
                       (SELECT COUNT(*) FROM dbo.C1Command WHERE CommandId=@CommandId) AS Commands,
                       (SELECT COUNT(*) FROM dbo.StockLocation WHERE Id=@PeerId OR Code=@PeerCode) AS PeerWarehouseRows,
                       (SELECT COUNT(*) FROM dbo.C1Command WHERE CommandId=@PeerCommand) AS PeerCommandRows
                FROM dbo.StockLocation l JOIN dbo.C1Command c ON c.TenantId=l.TenantId AND c.ResultId=l.Id
                WHERE l.TenantId=@Tenant AND l.Id=@WarehouseId AND c.CommandId=@CommandId
                """, new { own.Tenant, own.Code, own.WarehouseId, own.CommandId, PeerId = peer.WarehouseId,
                    PeerCode = peer.Code, PeerCommand = peer.CommandId }, cancellationToken: ct));
            Require(row.Tenant == own.Tenant && row.Id == own.WarehouseId && row.ResultId == own.WarehouseId
                && row.Code == own.Code && row.LocationKind == "WAREHOUSE" && !row.IsActive
                && row.CommandId == own.CommandId && row.ActorId == "c1-dev-sales" && row.CommandKind == "WAREHOUSE_SAVE"
                && row.HttpStatus == 200 && row.OutcomeCode == "APPLIED" && row.RequestHash.Length == 64
                && row.Warehouses == 1 && row.Commands == 1 && row.PeerWarehouseRows == 0 && row.PeerCommandRows == 0,
                "Raw warehouse/command/peer facts differ.");
            return row;
        }

        async Task Browser(App03DevHost host, string phase, string date)
        {
            var start = new ProcessStartInfo("node")
            {
                WorkingDirectory = Path.Combine(root, "web"), UseShellExecute = false, CreateNoWindow = true
            };
            foreach (string arg in new[] { "node_modules/@playwright/test/cli.js", "test", "--config", "playwright.b01e3-admission.config.ts" })
                start.ArgumentList.Add(arg);
            start.Environment["APP02C1_WEB_URL"] = host.WebUrl;
            start.Environment["APP02C1_RUN_ID"] = run.Id;
            start.Environment["B01E3_PHASE"] = phase;
            start.Environment["B01E3_BUSINESS_DATE"] = date;
            start.Environment["B01E3_EVIDENCE_DIR"] = folder;
            start.Environment["B01E3_TOKEN_A"] = host.SourceToken;
            start.Environment["B01E3_TOKEN_B"] = host.PeerToken;
            using var browser = Process.Start(start) ?? throw new InvalidOperationException("Chromium runner did not start.");
            try
            {
                await browser.WaitForExitAsync(ct);
                Require(browser.ExitCode == 0, $"B01E.3 browser failed in {phase} ({browser.ExitCode}).");
            }
            finally
            {
                if (!browser.HasExited)
                {
                    browser.Kill(entireProcessTree: true);
                    await browser.WaitForExitAsync();
                }
            }
        }
    }

    private static string Code(string tenant) => tenant == "tenant-a" ? "WH-B01E3-A" : "WH-B01E3-B";
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
