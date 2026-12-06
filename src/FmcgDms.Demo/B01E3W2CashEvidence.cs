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

// Only the nonce-owned ordinary DEV host; never enables independent verifier,
// B sale, custody, AR, finance or stock writes.
internal static class B01E3W2CashEvidence
{
    private const string Api = "/api/synthetic/app03/b-cash";
    private const string AddressApi = "/api/synthetic/app03/b-address";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] Unchanged = ["SaleDelivery", "ReceivableOpenItem", "CashReceipt",
        "LedgerEffect", "BusinessSource", "PhysicalStockBalance", "StockRight", "StockPool"];
    private sealed record Subject(string Tenant, string Actor, Guid Trip, Guid Customer, Guid Selection,
        Guid AddressCommand = default, Guid Snapshot = default);
    private sealed record BrowserReceipt(string RunId, string Tenant, string Phase, Guid Trip,
        Guid Customer, Guid Selection, Guid Snapshot, Guid AddressCommand, Guid ProposalCommand,
        string RequestJson, int Posts, int Lookups, string Status);
    private sealed record DatabaseIdentity(string Name, int DatabaseId, DateTime CreatedAt,
        string Owner, string Nonce, string BoundTenant);
    private sealed record Reply(int Status, JsonElement Body);
    private sealed record CashDbRow(string Tenant, Guid Trip, Guid Customer, Guid Selection,
        Guid AddressCommand, Guid Snapshot, Guid ProposalCommand, string Actor, decimal Amount,
        string VerificationStatus, string? VerifiedBy, DateTime? VerifiedAtUtc, string PaymentMethod,
        string Reference, byte[] RequestHash, byte[] AddressHash);
    private sealed record CashSql(string Tenant, string Phase, Guid Trip, Guid Customer, Guid Selection,
        Guid AddressCommand, Guid Snapshot, Guid ProposalCommand, string Actor,
        decimal Amount, string Currency, string VerificationStatus, string? VerifiedBy,
        DateTime? VerifiedAtUtc, string PaymentMethod, string Reference, bool HashMatches,
        string RequestHashBase64, string AddressHashBase64, int ProposalRows, int AppliedProposals,
        int VerificationCommands, int CashReceipts, int ArRows, int Sales, int PeerRows);

    internal static async Task Run(string root, string source)
    {
        var run = new DemoRun(Guid.NewGuid().ToString("N"));
        string folder = Directory.CreateDirectory(Path.Combine(root, "TestResults", "b01e3-w2", run.Id)).FullName;
        string script = Path.Combine(root, "scripts", "Run-App03Dev.ps1");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        Task? hostTask = null;
        App03DevHost? live = null;
        Exception? originalFailure = null;
        var subjects = new List<Subject>();
        var browsers = new List<BrowserReceipt>();
        var sql = new List<CashSql>();
        var denials = new List<object>();
        var processes = new List<object>();
        var databases = new List<DatabaseIdentity[]>();
        var replays = new List<object>();
        var baseline = Array.Empty<DevF01Evidence.TableState>();
        var after = Array.Empty<DevF01Evidence.TableState>();
        bool completed = false, removed = false, noEffects = false;
        (string Tenant, string Role, string Token)[] previousTokens = [];
        try
        {
            live = await Open("Start", false);
            foreach (string tenant in DemoRun.Tenants)
            {
                await Deny(live, tenant, Sales(live, tenant), Api + "/trips", 404, "default-off");
                await Deny(live, tenant, Sales(live, tenant), Api + "/verify", 404, "no-verify-default");
                subjects.Add(await Prepare(live, tenant));
            }
            baseline = await DevF01Evidence.Capture(run, Unchanged);
            await Stop(live); live = null;

            live = await Open("Resume", true);
            for (int i = 0; i < subjects.Count; i++)
            {
                var current = subjects[i];
                Guid command = Guid.NewGuid();
                var bind = await Send(live, Sales(live, current.Tenant), AddressApi + "/bind",
                    new B01E3AddressInput(command, current.Trip, current.Customer, current.Selection, null));
                Require(bind.Status == 200 && bind.Body.GetProperty("code").GetString() == "APPLIED",
                    "W2 requires original authorized W1 immutable address binding.");
                subjects[i] = current with
                {
                    AddressCommand = command,
                    Snapshot = bind.Body.GetProperty("id").GetGuid()
                };
            }
            foreach (var subject in subjects)
            {
                var peer = subjects.Single(s => s.Tenant != subject.Tenant);
                var sales = Sales(live, subject.Tenant);
                var empty = new B01E3CashInput(Guid.NewGuid(), subject.Trip, subject.Customer,
                    subject.Selection, subject.Snapshot, null, "VND", 20000m, false);
                await Deny(live, subject.Tenant, Warehouse(live, subject.Tenant),
                    Api + "/trips/" + subject.Trip, 403, "warehouse-read-not-writer");
                await Deny(live, subject.Tenant, Warehouse(live, subject.Tenant),
                    Api + "/proposals", 403, "warehouse-write-not-writer", empty with { Counted = true });
                await Deny(live, subject.Tenant, sales, Api + "/proposals", 400, "uncounted", empty);
                await Deny(live, subject.Tenant, sales, Api + "/proposals", 400,
                    "currency-not-authorized", empty with { CommandId = Guid.NewGuid(), Currency = "USD", Counted = true });
                await Deny(live, subject.Tenant, sales, Api + "/proposals", 400,
                    "nonpositive", empty with { CommandId = Guid.NewGuid(), Amount = 0, Counted = true });
                await Deny(live, subject.Tenant, sales, Api + "/proposals", 404,
                    "peer-binding", empty with { CommandId = Guid.NewGuid(), CustomerId = peer.Customer,
                        SelectionId = peer.Selection, ShipToSnapshotId = peer.Snapshot, Counted = true });
                // Probe route *existence*, not a business 404 from a mapped handler.
                // Vite serves its SPA fallback with 200 for unproxied GET paths;
                // both checks must POST malformed bodies directly to Kestrel.
                await Deny(live, subject.Tenant, sales, Api + "/verify", 404,
                    "ordinary-checker-absent", new { RouteAbsentProbe = true }, directApi: true);
                string checker = live.FinanceCredentials?[
                    subject.Tenant == "tenant-a" ? "ACCOUNTANT" : "PEER_ACCOUNTANT"]
                    ?? throw new InvalidOperationException("Tenant-scoped checker probe credential missing.");
                await Deny(live, subject.Tenant, checker, "/__b01e3-witness/verify", 404,
                    "isolated-checker-absent", new { RouteAbsentProbe = true }, directApi: true);
                var browser = await Browser(live, subject, "propose");
                browsers.Add(browser);
                sql.Add(await CheckSql(subject, browser, "proposed"));
                var body = JsonSerializer.Deserialize<B01E3CashInput>(browser.RequestJson, Json)
                    ?? throw new InvalidOperationException("Original W2 browser command missing.");
                var replay = await Send(live, sales, Api + "/proposals", body);
                Require(replay.Status == 200 && replay.Body.GetProperty("id").GetGuid() == browser.ProposalCommand
                    && replay.Body.GetProperty("replayed").GetBoolean(), "W2 original replay changed proposal.");
                var changed = body with { Amount = 21000m };
                var mismatch = await Send(live, sales, Api + "/proposals", changed);
                replays.Add(new { tenant = subject.Tenant, commandId = browser.ProposalCommand,
                    originalAmount = body.Amount, changedAmount = changed.Amount,
                    replayStatus = replay.Status, replayBody = replay.Body,
                    conflictStatus = mismatch.Status, conflictBody = mismatch.Body });
                Require(mismatch.Status == 409
                    && mismatch.Body.GetProperty("code").GetString() == "COMMAND_PAYLOAD_CONFLICT",
                    "W2 same-ID mismatch was not rejected.");
                await Deny(live, subject.Tenant, sales,
                    Api + "/trips/" + Guid.NewGuid() + "/commands/" + browser.ProposalCommand,
                    403, "wrong-trip-original-outcome");
            }
            await Stop(live); live = null;

            live = await Open("Resume", true);
            foreach (var subject in subjects)
            {
                var browser = await Browser(live, subject, "resume");
                browsers.Add(browser);
                sql.Add(await CheckSql(subject, browser, "resumed"));
                var original = browsers.Single(b => b.Phase == "propose" && b.Tenant == subject.Tenant);
                Require(original.ProposalCommand == browser.ProposalCommand &&
                    browser.Posts == 0 && browser.Lookups == 1, "W2 resumed browser posted new cash.");
            }
            after = await DevF01Evidence.Capture(run, Unchanged);
            noEffects = baseline.SequenceEqual(after);
            Require(noEffects, "W2 proposal affected stock, sales, AR, ledger or custody.");
            await Stop(live); live = null;
            completed = true;
        }
        catch (Exception ex) { originalFailure = ex; throw; }
        finally
        {
            Exception? cleanupError = null;
            // Preserve the scenario evidence before destructive owned-scratch cleanup.
            // The post-cleanup receipt remains the only acceptance candidate.
            try { await WriteReport("w2-precleanup.json"); }
            catch (Exception ex) { cleanupError ??= ex; }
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
                if (!removed) throw new InvalidOperationException("W2 owned DB cleanup failed.");
            }
            catch (Exception ex) { cleanupError ??= ex; }
            try { await WriteReport("w2-review.json"); }
            catch (Exception ex) { cleanupError ??= ex; }
            if (cleanupError is not null)
            {
                if (originalFailure is not null)
                    Console.Error.WriteLine("W2 secondary cleanup: " + cleanupError.GetType().Name);
                else ExceptionDispatchInfo.Capture(cleanupError).Throw();
            }
        }
        Require(completed && removed && noEffects, "W2 ordinary qualification incomplete.");

        Task WriteReport(string name) => File.WriteAllTextAsync(Path.Combine(folder, name),
            JsonSerializer.Serialize(new
            {
                schema = "B01E3_W2_PENDING_V2", source,
                sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
                workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                runId = run.Id, status = completed && removed && noEffects ? "COMPLETE" : "INCOMPLETE_OR_FAILED",
                checkerAuthority = B01OrdinaryCashRoutes.CheckerAuthority,
                verificationAllowed = false, saleAllowed = false, failureType = originalFailure?.GetType().Name,
                subjects, browsers, sql, denials, processes, databases, replays,
                tableStatesBefore = baseline, tableStatesAfter = after, noEffects, removed
            }, Json));

        async Task<App03DevHost> Open(string action, bool qualified)
        {
            var ready = new TaskCompletionSource<App03DevHost>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostTask = App03DevSession.Run(action, root, source, run.Id, h =>
            {
                ready.TrySetResult(h);
                return Task.CompletedTask;
            }, settlement: true, finance: true, successor: true, ownerB01WarehouseQualification: qualified);
            if (await Task.WhenAny(ready.Task, hostTask).WaitAsync(ct) == hostTask) await hostTask;
            var h = await ready.Task.WaitAsync(ct);
            processes.Add(new { action, qualified, h.ApiPid, h.VitePid });
            foreach (var old in previousTokens)
                await Deny(h, old.Tenant, old.Token, "/api/synthetic/app03/session", 401, "old-host-token",
                    credentialRole: old.Role);
            previousTokens = [("tenant-a", "sales", h.SourceToken), ("tenant-b", "sales", h.PeerToken),
                ("tenant-a", "warehouse", h.ReceiverToken)];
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
                    && row.Nonce == run.Id && row.BoundTenant == tenant, "W2 DB identity drift.");
                rows.Add(row);
            }
            var current = rows.ToArray();
            Require(current.Select(d => d.DatabaseId).Distinct().Count() == 2, "W2 same tenant database.");
            if (databases.Count > 0) Require(databases[0].SequenceEqual(current), "W2 changed database at resume.");
            databases.Add(current);
            return h;
        }
        async Task Stop(App03DevHost host)
        {
            using var api = Process.GetProcessById(host.ApiPid);
            using var vite = Process.GetProcessById(host.VitePid);
            using var stopDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await App03DevSessionEvidence.RunScript(script, run.Id, stopDeadline.Token, "Stop");
            if (hostTask is not null) await hostTask.WaitAsync(stopDeadline.Token);
            hostTask = null;
            Require(api.HasExited && vite.HasExited, "W2 Stop left child processes.");
        }
        async Task<Reply> Send(App03DevHost host, string token, string path, object? input = null, bool directApi = false)
        {
            string origin = directApi ? $"http://127.0.0.1:{App02c1Dev.ApiPort}" : host.WebUrl;
            using var request = new HttpRequestMessage(input is null ? HttpMethod.Get : HttpMethod.Post, origin + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (input is not null) request.Content = JsonContent.Create(input, options: Json);
            using var response = await host.Client.SendAsync(request, ct);
            var raw = await response.Content.ReadAsStringAsync(ct);
            JsonElement value = default;
            if (!string.IsNullOrEmpty(raw))
                try { using var document = JsonDocument.Parse(raw); value = document.RootElement.Clone(); }
                catch (JsonException) { }
            return new((int)response.StatusCode, value);
        }
        async Task Deny(App03DevHost host, string tenant, string token, string path,
            int status, string kind, object? input = null, bool directApi = false, string? credentialRole = null)
        {
            var reply = await Send(host, token, path, input, directApi);
            denials.Add(new { tenant, kind, path, stage = processes.Count, credentialRole,
                method = input is null ? "GET" : "POST",
                transport = directApi ? "API_DIRECT" : "VITE_PROXY", expected = status, actual = reply.Status });
            Require(reply.Status == status, "W2 containment failure " + kind + ": " + reply.Status);
        }
        async Task<Subject> Prepare(App03DevHost host, string tenant)
        {
            var token = Sales(host, tenant);
            var session = await Send(host, token, "/api/synthetic/app03/session");
            Require(session.Status == 200, "Missing signed W2 session.");
            string actor = session.Body.GetProperty("actorId").GetString()!;
            var suffix = tenant[^1..].ToUpperInvariant();
            var customer = await Send(host, token, "/api/synthetic/app02c1/customers/save",
                new C1CustomerInput(Guid.NewGuid(), null, null, "B01W2-" + suffix,
                    "W2 cash proposal customer " + suffix));
            Require(customer.Status == 200 && customer.Body.GetProperty("code").GetString() == "APPLIED",
                "W2 C1 customer creation failed.");
            Guid customerId = customer.Body.GetProperty("id").GetGuid();
            var select = await Send(host, token, "/api/synthetic/app02c1/ship-to-selections",
                new C1SelectionInput(Guid.NewGuid(), customerId, null, null, null,
                    new C1Address("VN", "HN", "Hai Phong", "Duong W2 " + suffix, "Nguoi nhan W2")));
            Require(select.Status == 200 && select.Body.GetProperty("code").GetString() == "APPLIED",
                "W2 C1 source selection failed.");
            await using var db = new SqlConnection(run.Connection(tenant));
            Guid trip = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT t.Id FROM dbo.Trip t JOIN dbo.C4DeliveryWriter w
                  ON w.TenantId=t.TenantId AND w.TripId=t.Id AND w.ActorId COLLATE Latin1_General_100_BIN2=@Actor
                WHERE t.TenantId=@Tenant AND t.Code='DEV-20261123-A'
                """, new { Tenant = tenant, Actor = actor }, cancellationToken: ct));
            return new(tenant, actor, trip, customerId, select.Body.GetProperty("id").GetGuid());
        }
        async Task<BrowserReceipt> Browser(App03DevHost host, Subject subject, string phase)
        {
            var processInfo = new ProcessStartInfo("node")
            {
                WorkingDirectory = Path.Combine(root, "web"), UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in new[] { "node_modules/@playwright/test/cli.js", "test",
                "--config", "playwright.b01e3-w2.config.ts" })
                processInfo.ArgumentList.Add(arg);
            processInfo.Environment["APP02C1_WEB_URL"] = host.WebUrl;
            processInfo.Environment["APP02C1_RUN_ID"] = run.Id;
            processInfo.Environment["B01W2_DIR"] = folder;
            processInfo.Environment["B01W2_PHASE"] = phase;
            processInfo.Environment["B01W2_TENANT"] = subject.Tenant;
            processInfo.Environment["B01W2_TRIP"] = subject.Trip.ToString();
            processInfo.Environment["B01W2_CUSTOMER"] = subject.Customer.ToString();
            processInfo.Environment["B01W2_SELECTION"] = subject.Selection.ToString();
            processInfo.Environment["B01W2_SNAPSHOT"] = subject.Snapshot.ToString();
            processInfo.Environment["B01W2_ADDRESS_COMMAND"] = subject.AddressCommand.ToString();
            processInfo.Environment["B01W2_TOKEN"] = Sales(host, subject.Tenant);
            using var process = Process.Start(processInfo) ?? throw new InvalidOperationException("W2 Chromium unavailable.");
            try
            {
                await process.WaitForExitAsync(ct);
                Require(process.ExitCode == 0, "W2 Chromium failed " + phase + "/" + subject.Tenant);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            }
            var browser = JsonSerializer.Deserialize<BrowserReceipt>(await File.ReadAllTextAsync(
                Path.Combine(folder, phase + "-" + subject.Tenant + ".json"), ct), Json)
                ?? throw new InvalidOperationException("W2 browser receipt missing.");
            Require(browser.Status == "PASS" && browser.RunId == run.Id
                && browser.Tenant == subject.Tenant && browser.Trip == subject.Trip
                && browser.Customer == subject.Customer && browser.Selection == subject.Selection
                && browser.AddressCommand == subject.AddressCommand && browser.Snapshot == subject.Snapshot
                && browser.ProposalCommand != Guid.Empty
                && browser.Posts == (phase == "propose" ? 1 : 0) && browser.Lookups == 1,
                "W2 browser identity or request inventory mismatch.");
            return browser;
        }
        async Task<CashSql> CheckSql(Subject subject, BrowserReceipt receipt, string phase)
        {
            await run.Verify(subject.Tenant, app03Session: true);
            await using var db = new SqlConnection(run.Connection(subject.Tenant));
            var row = await db.QuerySingleAsync<CashDbRow>(new CommandDefinition("""
                SELECT e.TenantId AS Tenant,e.TripId AS Trip,e.CustomerId AS Customer,b.SelectionId AS Selection,
                    ac.CommandId AS AddressCommand,e.ShipToSnapshotId AS Snapshot,c.CommandId AS ProposalCommand,
                    c.ActorId AS Actor,e.VerifiedAmount AS Amount,e.VerificationStatus,e.VerifiedBy,e.VerifiedAtUtc,
                    e.PaymentMethod,e.EvidenceRef AS Reference,c.RequestHash,ac.RequestHash AS AddressHash
                FROM dbo.VerifiedCashEvidence e
                JOIN dbo.C1Command c ON c.TenantId=e.TenantId AND c.CommandId=@Command
                    AND c.Kind='B01E3_CASH_PROPOSE' AND c.ResultId=@Command
                    AND c.HttpStatus=200 AND c.Code='APPLIED' AND c.HashVersion=1
                JOIN dbo.D2ShipToBinding b ON b.TenantId=e.TenantId
                    AND b.ShipToSnapshotId=e.ShipToSnapshotId AND b.CustomerId=e.CustomerId
                JOIN dbo.C1ShipToSelection a ON a.TenantId=b.TenantId AND a.CustomerId=b.CustomerId AND a.Id=b.SelectionId
                    AND a.ActorId COLLATE Latin1_General_100_BIN2=c.ActorId AND a.OutletId IS NULL
                JOIN dbo.C1Command ac ON ac.TenantId=e.TenantId AND ac.CommandId=@AddressCommand
                    AND ac.ActorId COLLATE Latin1_General_100_BIN2=c.ActorId AND ac.ResultId=b.ShipToSnapshotId
                    AND ac.Kind='B01E3_ADDRESS_BIND' AND ac.Code='APPLIED' AND ac.HttpStatus=200 AND ac.HashVersion=1
                WHERE e.TenantId=@Tenant AND e.EvidenceRef=@Reference
                    AND e.TripId=@Trip AND e.CustomerId=@Customer AND b.SelectionId=@Selection
                    AND e.ShipToSnapshotId=@Snapshot
                """, new { Tenant = subject.Tenant, Trip = subject.Trip, Customer = subject.Customer,
                    Selection = subject.Selection, subject.Snapshot, subject.AddressCommand, Command = receipt.ProposalCommand,
                    Reference = App02c1Service.B01E3CashRef(receipt.ProposalCommand) }, cancellationToken: ct));
            var original = JsonSerializer.Deserialize<B01E3CashInput>(receipt.RequestJson, Json)
                ?? throw new InvalidOperationException("W2 original browser body unreadable.");
            bool hash = CryptographicOperations.FixedTimeEquals(row.RequestHash,
                SHA256.HashData(Encoding.UTF8.GetBytes("B01E3_CASH_PROPOSE\n" + receipt.RequestJson)));
            string addressJson = JsonSerializer.Serialize(new B01E3AddressInput(subject.AddressCommand,
                subject.Trip, subject.Customer, subject.Selection, null), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            bool addressHash = CryptographicOperations.FixedTimeEquals(row.AddressHash,
                SHA256.HashData(Encoding.UTF8.GetBytes("B01E3_ADDRESS_BIND\n" + addressJson)));
            var counts = await db.QuerySingleAsync<(int Proposals, int Applied, int Verifications, int Receipts,
                int Ar, int Sales)>(new CommandDefinition("""
                SELECT (SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WHERE TenantId=@Tenant AND EvidenceRef LIKE 'B01E3-CASH-%'),
                    (SELECT COUNT(*) FROM dbo.C1Command WHERE TenantId=@Tenant AND Kind='B01E3_CASH_PROPOSE' AND Code='APPLIED' AND HttpStatus=200),
                    (SELECT COUNT(*) FROM dbo.C1Command WHERE TenantId=@Tenant AND Kind='B01E3_CASH_VERIFY'),
                    (SELECT COUNT(*) FROM dbo.CashReceipt WHERE TenantId=@Tenant AND CustomerId=@Customer),
                    (SELECT COUNT(*) FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant AND CustomerId=@Customer),
                    (SELECT COUNT(*) FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND CustomerId=@Customer)
                """, new { Tenant = subject.Tenant, Customer = subject.Customer }, cancellationToken: ct));
            string peerTenant = DemoRun.Tenants.Single(t => t != subject.Tenant);
            await run.Verify(peerTenant, app03Session: true);
            await using var peerDb = new SqlConnection(run.Connection(peerTenant));
            int peer = await peerDb.QuerySingleAsync<int>(new CommandDefinition("""
                SELECT (SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WHERE EvidenceRef=@Reference)
                    + (SELECT COUNT(*) FROM dbo.C1Command WHERE CommandId=@Command)
                    + (SELECT COUNT(*) FROM dbo.D2ShipToBinding WHERE ShipToSnapshotId=@Snapshot)
                """, new { Reference = row.Reference, Command = receipt.ProposalCommand, Snapshot = subject.Snapshot },
                cancellationToken: ct));
            Require(hash && addressHash && row.VerificationStatus == "PENDING" && row.VerifiedBy is null
                && row.VerifiedAtUtc is null && row.PaymentMethod == "CASH" && row.Amount == 20000m
                && row.Actor == subject.Actor && row.ProposalCommand == receipt.ProposalCommand
                && row.Tenant == subject.Tenant && row.Trip == subject.Trip && row.Customer == subject.Customer
                && row.Selection == subject.Selection && row.AddressCommand == subject.AddressCommand
                && row.Snapshot == subject.Snapshot
                && original.CommandId == receipt.ProposalCommand && original.TripId == subject.Trip
                && original.CustomerId == subject.Customer && original.SelectionId == subject.Selection
                && original.ShipToSnapshotId == subject.Snapshot && original.Amount == 20000m
                && original.Currency == "VND" && original.Counted && original.OutletId is null
                && counts.Proposals == 1 && counts.Applied == 1 && counts.Verifications == 0 && counts.Receipts == 0
                && counts.Ar == 0 && counts.Sales == 0 && peer == 0,
                "W2 independent SQL mismatch.");
            return new(row.Tenant, phase, row.Trip, row.Customer, row.Selection,
                row.AddressCommand, row.Snapshot, row.ProposalCommand, row.Actor,
                row.Amount, "VND", row.VerificationStatus, row.VerifiedBy, row.VerifiedAtUtc,
                row.PaymentMethod, row.Reference, hash, Convert.ToBase64String(row.RequestHash),
                Convert.ToBase64String(row.AddressHash), counts.Proposals, counts.Applied, counts.Verifications,
                counts.Receipts, counts.Ar, counts.Sales, peer);
        }
    }

    private static string Sales(App03DevHost h, string tenant) =>
        tenant == "tenant-a" ? h.SourceToken : h.PeerToken;
    private static string Warehouse(App03DevHost h, string tenant) =>
        tenant == "tenant-a" ? h.ReceiverToken :
            h.PeerReceiverToken ?? throw new InvalidOperationException("Tenant-b warehouse credential missing.");
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
