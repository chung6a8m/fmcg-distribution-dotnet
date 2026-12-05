using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Real ordinary launcher + two owned LocalDB tenants + Chromium. No isolated
// verifier flags, no fixture D2 rows, no sale/cash/ledger business writes.
internal static class B01E3W1AddressEvidence
{
    private const string Api = "/api/synthetic/app03/b-address";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] NoEffects = ["SaleDelivery", "ReceivableOpenItem", "CashReceipt",
        "VerifiedCashEvidence", "LedgerEffect", "BusinessSource", "PhysicalStockBalance", "StockRight"];
    private sealed record Subject(string Tenant, string Actor, Guid Trip, Guid Customer, Guid Selection);
    private sealed record BrowserReceipt(string RunId, string Tenant, string Phase, Guid Trip,
        Guid Customer, Guid Selection, Guid CommandId, Guid SnapshotId, string RequestJson,
        int Posts, int Lookups, string Status);
    private sealed record DatabaseIdentity(string Name, int DatabaseId, DateTime CreatedAt,
        string Owner, string Nonce, string BoundTenant);
    private sealed record Reply(int Status, JsonElement Body);
    private sealed record SqlFact(string Tenant, string Phase, Guid Trip, Guid Customer, Guid Selection,
        Guid Command, Guid Snapshot, string Actor, string Recipient, string Address,
        int BindingCount, int SnapshotCount, int CommandCount, int Sales, int CashWitnesses,
        int Receivables, int CashReceipts, int CrossTenantCount, bool HashMatches,
        string RequestHashBase64);

    internal static async Task Run(string root, string source)
    {
        var run = new DemoRun(Guid.NewGuid().ToString("N"));
        string folder = Directory.CreateDirectory(Path.Combine(root, "TestResults", "b01e3-w1", run.Id)).FullName;
        string script = Path.Combine(root, "scripts", "Run-App03Dev.ps1");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        Task? hostTask = null;
        App03DevHost? live = null;
        Exception? originalFailure = null;
        var subjects = new List<Subject>();
        var browsers = new List<BrowserReceipt>();
        var facts = new List<SqlFact>();
        var denials = new List<object>();
        var processes = new List<object>();
        var databases = new List<DatabaseIdentity[]>();
        var effectsBefore = Array.Empty<DevF01Evidence.TableState>();
        bool cleanEffects = false, completed = false, removed = false;
        string[] previousTokens = [];
        try
        {
            live = await Open("Start", false);
            foreach (var tenant in DemoRun.Tenants)
            {
                await Deny(live, tenant, Sales(live, tenant), Api + "/trips", 404, "default-off");
                subjects.Add(await Prepare(live, tenant));
            }
            effectsBefore = await DevF01Evidence.Capture(run, NoEffects);
            await Stop(live); live = null;

            live = await Open("Resume", true);
            foreach (var subject in subjects)
            {
                await Deny(live, subject.Tenant, Warehouse(live, subject.Tenant),
                    Api + "/trips/" + subject.Trip, 403, "warehouse-not-trip-writer");
                var peer = subjects.Single(x => x.Tenant != subject.Tenant);
                await Deny(live, subject.Tenant, Sales(live, subject.Tenant), Api + "/bind", 404,
                    "foreign-selection", new B01E3AddressInput(Guid.NewGuid(), subject.Trip, peer.Customer, peer.Selection, null));
                var receipt = await Browser(live, subject, "bind");
                browsers.Add(receipt);
                facts.Add(await CheckSql(subject, receipt, "bound"));
                var original = new B01E3AddressInput(receipt.CommandId, subject.Trip, subject.Customer, subject.Selection, null);
                var replay = await Send(live, Sales(live, subject.Tenant), Api + "/bind", original);
                Require(replay.Status == 200 && replay.Body.GetProperty("code").GetString() == "APPLIED"
                    && replay.Body.GetProperty("replayed").GetBoolean()
                    && replay.Body.GetProperty("id").GetGuid() == receipt.SnapshotId, "Original replay changed snapshot.");
                var mismatched = await Send(live, Sales(live, subject.Tenant), Api + "/bind",
                    original with { OutletId = Guid.NewGuid() });
                Require(mismatched.Status == 409
                    && mismatched.Body.GetProperty("code").GetString() == "COMMAND_PAYLOAD_CONFLICT",
                    "Same-ID different-payload did not conflict.");
                var anotherTrip = await Send(live, Sales(live, subject.Tenant),
                    Api + "/trips/" + Guid.NewGuid() + "/commands/" + receipt.CommandId);
                Require(anotherTrip.Status == 403, "Original outcome leaked across trip scope.");
                facts.Add(await CheckSql(subject, receipt, "replayed"));
            }
            await Stop(live); live = null;

            live = await Open("Resume", true);
            foreach (var subject in subjects)
            {
                var receipt = await Browser(live, subject, "resume");
                browsers.Add(receipt);
                facts.Add(await CheckSql(subject, receipt, "resumed"));
                var original = browsers.Single(x => x.Tenant == subject.Tenant && x.Phase == "bind");
                Require(receipt.CommandId == original.CommandId && receipt.SnapshotId == original.SnapshotId
                    && receipt.Posts == 0 && receipt.Lookups == 1, "Resume re-posted or invented an address identity.");
            }
            var effectsAfter = await DevF01Evidence.Capture(run, NoEffects);
            cleanEffects = effectsBefore.SequenceEqual(effectsAfter);
            Require(cleanEffects, "Address binding altered stock, sales, ledger, cash or AR.");
            await Stop(live); live = null;
            completed = true;
        }
        catch (Exception ex) { originalFailure = ex; throw; }
        finally
        {
            Exception? cleanupError = null;
            try
            {
                if (hostTask is { IsCompleted: false })
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    await App03DevSessionEvidence.RunScript(script, run.Id, cleanup.Token, "Stop");
                    await hostTask.WaitAsync(cleanup.Token);
                }
            }
            catch (Exception ex) { cleanupError ??= ex; }
            try
            {
                if (App03DevSession.HasManifest(run.Id))
                    await App03DevSession.Run("Remove", root, source, run.Id);
                removed = !App03DevSession.HasManifest(run.Id)
                    && !await run.Exists("tenant-a") && !await run.Exists("tenant-b");
                if (!removed) throw new InvalidOperationException("W1 owned DB cleanup failed.");
            }
            catch (Exception ex) { cleanupError ??= ex; }
            try
            {
                string report = Path.Combine(folder, "w1-review.json");
                await File.WriteAllTextAsync(report, JsonSerializer.Serialize(new
                {
                    schema = "B01E3_W1_ADDRESS_V1", source,
                    sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
                    workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    runId = run.Id, status = completed && removed && cleanEffects ? "COMPLETE" : "INCOMPLETE_OR_FAILED",
                    ordinaryDefault = "DISABLED", cashWitness = "DISABLED", lotSale = "DISABLED",
                    subjects, browsers, facts, denials, processes, databases, cleanEffects, removed
                }, Json));
            }
            catch (Exception ex) { cleanupError ??= ex; }
            if (cleanupError is not null)
            {
                if (originalFailure is not null)
                    Console.Error.WriteLine("W1 secondary cleanup: " + cleanupError.GetType().Name);
                else ExceptionDispatchInfo.Capture(cleanupError).Throw();
            }
        }
        Require(completed && removed && cleanEffects, "W1 qualification was not complete.");

        async Task<App03DevHost> Open(string action, bool qualified)
        {
            var ready = new TaskCompletionSource<App03DevHost>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostTask = App03DevSession.Run(action, root, source, run.Id, host =>
            {
                ready.TrySetResult(host);
                return Task.CompletedTask;
            }, settlement: true, finance: true, successor: true, ownerB01WarehouseQualification: qualified);
            if (await Task.WhenAny(ready.Task, hostTask).WaitAsync(ct) == hostTask) await hostTask;
            var h = await ready.Task.WaitAsync(ct);
            processes.Add(new { action, qualified, h.ApiPid, h.VitePid, h.WebUrl });
            foreach (string prior in previousTokens)
                await Deny(h, "expired", prior, "/api/synthetic/app03/session", 401, "revoked-host-token");
            previousTokens = [h.SourceToken, h.PeerToken, h.ReceiverToken];
            var rows = new List<DatabaseIdentity>();
            foreach (string tenant in DemoRun.Tenants)
            {
                await run.Verify(tenant, app03Session: true);
                await using var db = new SqlConnection(run.Connection(tenant));
                var row = await db.QuerySingleAsync<DatabaseIdentity>(new CommandDefinition("""
                    SELECT DB_NAME() AS Name,CAST(DB_ID() AS int) AS DatabaseId,
                        d.create_date AS CreatedAt,o.RunId AS Owner,m.Nonce,b.TenantId AS BoundTenant
                    FROM sys.databases d CROSS JOIN dbo.LocalDemoOwner o
                    CROSS JOIN dbo.App00ScratchMarker m CROSS JOIN dbo.AppTenantBinding b
                    WHERE d.database_id=DB_ID() AND b.Slot=1
                    """, cancellationToken: ct));
                Require(row.Name == run.Name(tenant) && row.Owner == run.Id
                    && row.Nonce == run.Id && row.BoundTenant == tenant, "W1 DB identity drift.");
                rows.Add(row);
            }
            var current = rows.ToArray();
            Require(current.Select(d => d.DatabaseId).Distinct().Count() == 2, "W1 tenants share database.");
            if (databases.Count > 0) Require(databases[0].SequenceEqual(current), "W1 resumed on another DB.");
            databases.Add(current);
            return h;
        }
        async Task Stop(App03DevHost h)
        {
            using var api = Process.GetProcessById(h.ApiPid);
            using var vite = Process.GetProcessById(h.VitePid);
            using var deadlineStop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await App03DevSessionEvidence.RunScript(script, run.Id, deadlineStop.Token, "Stop");
            if (hostTask is not null) await hostTask.WaitAsync(deadlineStop.Token);
            hostTask = null;
            Require(api.HasExited && vite.HasExited, "W1 Stop left child processes.");
        }
        async Task<Reply> Send(App03DevHost h, string token, string path, object? input = null)
        {
            using var request = new HttpRequestMessage(input is null ? HttpMethod.Get : HttpMethod.Post, h.WebUrl + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (input is not null) request.Content = JsonContent.Create(input, options: Json);
            using var response = await h.Client.SendAsync(request, ct);
            var raw = await response.Content.ReadAsStringAsync(ct);
            JsonElement value = default;
            if (!string.IsNullOrEmpty(raw)) try { using var document = JsonDocument.Parse(raw); value = document.RootElement.Clone(); }
                catch (JsonException) { }
            return new((int)response.StatusCode, value);
        }
        async Task Deny(App03DevHost h, string tenant, string token, string path,
            int status, string kind, object? body = null)
        {
            var response = await Send(h, token, path, body);
            denials.Add(new { tenant, kind, path, expected = status, actual = response.Status });
            Require(response.Status == status, "W1 containment failed: " + kind + " " + response.Status);
        }
        async Task<Subject> Prepare(App03DevHost h, string tenant)
        {
            string token = Sales(h, tenant);
            var session = await Send(h, token, "/api/synthetic/app03/session");
            Require(session.Status == 200, "Missing W1 signed session.");
            string actor = session.Body.GetProperty("actorId").GetString()!;
            var suffix = tenant[^1..].ToUpperInvariant();
            var customer = await Send(h, token, "/api/synthetic/app02c1/customers/save",
                new C1CustomerInput(Guid.NewGuid(), null, null, "B01W1-" + suffix, "W1 delivery customer " + suffix));
            Require(customer.Status == 200 && customer.Body.GetProperty("code").GetString() == "APPLIED", "W1 customer create failed.");
            Guid customerId = customer.Body.GetProperty("id").GetGuid();
            var select = await Send(h, token, "/api/synthetic/app02c1/ship-to-selections",
                new C1SelectionInput(Guid.NewGuid(), customerId, null, null, null,
                    new C1Address("VN", "HN", "Hai Phong", "Duong W1 " + suffix, "Nguoi nhan W1")));
            Require(select.Status == 200 && select.Body.GetProperty("code").GetString() == "APPLIED", "W1 original C1 selection failed.");
            Guid selectionId = select.Body.GetProperty("id").GetGuid();
            await using var db = new SqlConnection(run.Connection(tenant));
            var trip = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT t.Id FROM dbo.Trip t JOIN dbo.C4DeliveryWriter w
                  ON w.TenantId=t.TenantId AND w.TripId=t.Id AND w.ActorId COLLATE Latin1_General_100_BIN2=@Actor
                WHERE t.TenantId=@Tenant AND t.Code='DEV-20261123-A'
                """, new { Tenant = tenant, Actor = actor }, cancellationToken: ct));
            return new(tenant, actor, trip, customerId, selectionId);
        }
        async Task<BrowserReceipt> Browser(App03DevHost h, Subject subject, string phase)
        {
            var start = new ProcessStartInfo("node")
            {
                WorkingDirectory = Path.Combine(root, "web"), UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in new[] { "node_modules/@playwright/test/cli.js", "test",
                "--config", "playwright.b01e3-w1.config.ts" })
                start.ArgumentList.Add(arg);
            start.Environment["APP02C1_WEB_URL"] = h.WebUrl;
            start.Environment["APP02C1_RUN_ID"] = run.Id;
            start.Environment["B01W1_DIR"] = folder;
            start.Environment["B01W1_PHASE"] = phase;
            start.Environment["B01W1_TENANT"] = subject.Tenant;
            start.Environment["B01W1_TRIP"] = subject.Trip.ToString();
            start.Environment["B01W1_CUSTOMER"] = subject.Customer.ToString();
            start.Environment["B01W1_SELECTION"] = subject.Selection.ToString();
            start.Environment["B01W1_TOKEN"] = Sales(h, subject.Tenant);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("W1 Chromium missing.");
            try
            {
                await process.WaitForExitAsync(ct);
                Require(process.ExitCode == 0, "W1 Chromium failed: " + phase + " " + subject.Tenant);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            }
            var receipt = JsonSerializer.Deserialize<BrowserReceipt>(
                await File.ReadAllTextAsync(Path.Combine(folder, phase + "-" + subject.Tenant + ".json"), ct), Json)
                ?? throw new InvalidOperationException("W1 browser receipt missing.");
            Require(receipt.Status == "PASS" && receipt.RunId == run.Id && receipt.Tenant == subject.Tenant
                && receipt.Trip == subject.Trip && receipt.Customer == subject.Customer
                && receipt.Selection == subject.Selection && receipt.CommandId != Guid.Empty
                && receipt.SnapshotId != Guid.Empty
                && receipt.Posts == (phase == "bind" ? 1 : 0)
                && receipt.Lookups == 1, "W1 browser receipt contract mismatch.");
            return receipt;
        }
        async Task<SqlFact> CheckSql(Subject subject, BrowserReceipt receipt, string phase)
        {
            await run.Verify(subject.Tenant, app03Session: true);
            await using var db = new SqlConnection(run.Connection(subject.Tenant));
            var row = await db.QuerySingleAsync<(Guid Snapshot, string Actor, string Recipient,
                string Address, byte[] RequestHash)>(new CommandDefinition("""
                SELECT b.ShipToSnapshotId AS Snapshot,c.ActorId AS Actor,
                    sh.DisplayName AS Recipient,sh.Address AS Address,c.RequestHash
                FROM dbo.D2ShipToBinding b JOIN dbo.ShipToSnapshot sh
                   ON sh.TenantId=b.TenantId AND sh.Id=b.ShipToSnapshotId AND sh.CustomerId=b.CustomerId
                JOIN dbo.C1Command c ON c.TenantId=b.TenantId AND c.ResultId=b.ShipToSnapshotId
                   AND c.Kind='B01E3_ADDRESS_BIND' AND c.Code='APPLIED' AND c.HttpStatus=200
                   AND c.HashVersion=1 AND c.CommandId=@Command AND c.ActorId=@Actor
                WHERE b.TenantId=@Tenant AND b.CustomerId=@Customer AND b.SelectionId=@Selection
                """, new { Tenant = subject.Tenant, subject.Customer, subject.Selection,
                    Command = receipt.CommandId, subject.Actor }, cancellationToken: ct));
            string originalJson = JsonSerializer.Serialize(
                new B01E3AddressInput(receipt.CommandId, subject.Trip, subject.Customer, subject.Selection, null),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            bool hashMatch = CryptographicOperations.FixedTimeEquals(row.RequestHash,
                SHA256.HashData(Encoding.UTF8.GetBytes("B01E3_ADDRESS_BIND\n" + originalJson)));
            var counts = await db.QuerySingleAsync<(int Bindings, int Snapshots, int Commands,
                int Sales, int Cash, int Receivables, int CashReceipts, int Peer)>(new CommandDefinition("""
                SELECT (SELECT COUNT(*) FROM dbo.D2ShipToBinding WHERE TenantId=@Tenant AND SelectionId=@Selection) Bindings,
                (SELECT COUNT(*) FROM dbo.ShipToSnapshot WHERE TenantId=@Tenant AND Id=@Snapshot) Snapshots,
                (SELECT COUNT(*) FROM dbo.C1Command WHERE TenantId=@Tenant AND CommandId=@Command AND ActorId=@Actor) Commands,
                (SELECT COUNT(*) FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND CustomerId=@Customer) Sales,
                (SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WHERE TenantId=@Tenant AND CustomerId=@Customer) Cash,
                (SELECT COUNT(*) FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant AND CustomerId=@Customer) Receivables,
                (SELECT COUNT(*) FROM dbo.CashReceipt WHERE TenantId=@Tenant AND CustomerId=@Customer) CashReceipts,
                (SELECT COUNT(*) FROM dbo.D2ShipToBinding WHERE TenantId<>@Tenant AND SelectionId=@Selection) Peer
                """, new { Tenant = subject.Tenant, subject.Customer, subject.Selection, Snapshot = row.Snapshot,
                    Command = receipt.CommandId, subject.Actor }, cancellationToken: ct));
            // Two physically separate tenant databases: a WHERE TenantId<>@Tenant
            // query in the source database alone cannot prove peer containment.
            string peerTenant = DemoRun.Tenants.Single(x => x != subject.Tenant);
            await run.Verify(peerTenant, app03Session: true);
            await using var peerDb = new SqlConnection(run.Connection(peerTenant));
            int peerRows = await peerDb.QuerySingleAsync<int>(new CommandDefinition("""
                SELECT (SELECT COUNT(*) FROM dbo.C1ShipToSelection WHERE Id=@Selection)
                    + (SELECT COUNT(*) FROM dbo.C1Command WHERE CommandId=@Command AND Kind='B01E3_ADDRESS_BIND')
                    + (SELECT COUNT(*) FROM dbo.ShipToSnapshot WHERE Id=@Snapshot)
                    + (SELECT COUNT(*) FROM dbo.D2ShipToBinding WHERE SelectionId=@Selection OR ShipToSnapshotId=@Snapshot)
                """, new { Selection = subject.Selection, Command = receipt.CommandId, Snapshot = row.Snapshot },
                cancellationToken: ct));
            int crossTenantCount = counts.Peer + peerRows;
            Require(hashMatch && row.Snapshot == receipt.SnapshotId && row.Actor == subject.Actor
                && counts.Bindings == 1 && counts.Snapshots == 1 && counts.Commands == 1
                && counts.Sales == 0 && counts.Cash == 0 && counts.Receivables == 0
                && counts.CashReceipts == 0 && crossTenantCount == 0, "W1 independent SQL mismatch.");
            return new(subject.Tenant, phase, subject.Trip, subject.Customer, subject.Selection,
                receipt.CommandId, row.Snapshot, row.Actor, row.Recipient, row.Address,
                counts.Bindings, counts.Snapshots, counts.Commands, counts.Sales,
                counts.Cash, counts.Receivables, counts.CashReceipts, crossTenantCount, hashMatch,
                Convert.ToBase64String(row.RequestHash));
        }
    }
    private static string Sales(App03DevHost h, string tenant) =>
        tenant == "tenant-a" ? h.SourceToken : h.PeerToken;
    // Peer token may also be Sales+Warehouse; use warehouse-only receiver for denial.
    private static string Warehouse(App03DevHost h, string tenant) => tenant == "tenant-a"
        ? h.ReceiverToken : h.PeerReceiverToken ?? throw new InvalidOperationException("Tenant-b receiver credential missing.");
    private static void Require(bool passed, string reason)
    {
        if (!passed) throw new InvalidOperationException(reason);
    }
}
