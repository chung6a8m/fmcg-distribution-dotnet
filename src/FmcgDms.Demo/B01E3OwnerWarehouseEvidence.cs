using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// The ordinary executable and workspace, in an explicitly nonce-owned
// qualification session. No sale/witness admission and no fixture stock writes.
internal static class B01E3OwnerWarehouseEvidence
{
    private const string Api = "/api/synthetic/app03/b-lot-warehouse";
    private const string App03 = "/api/synthetic/app03";
    private const string D3 = "/api/synthetic/app02d3";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] ProtectedTables =
    [
        "StockPool", "StockRight", "BQuota", "PhysicalStockOpening", "PhysicalStockBalance",
        "PhysicalStockMovement", "BusinessCommand", "BusinessSource", "LedgerEffect",
        "TripManifest", "TripManifestLine", "F03Lot", "F03LotHold", "F03LotLoad", "App03LotUnload",
        "D3BQuotaRelease", "SaleDelivery", "ReceivableOpenItem", "CashReceipt", "D2ShipToBinding", "VerifiedCashEvidence"
    ];
    private static readonly string[] FinancialTables = ["SaleDelivery", "ReceivableOpenItem", "CashReceipt", "D2ShipToBinding", "VerifiedCashEvidence"];
    private sealed record Pair(string Tenant, Guid Warehouse, Guid Sku, Guid Trip, Guid Vehicle);
    private sealed record DatabaseIdentity(string Name, int DatabaseId, DateTime CreatedAt, string Owner, string Nonce, string BoundTenant);
    private sealed record Command(string Kind, Guid CommandId, Guid? SourceId, string RequestJson);
    private sealed record BrowserReceipt(string RunId, string Phase, string Tenant, Guid Trip, Guid Warehouse, Guid Sku,
        Guid RightId, Command[] Commands, int Posts, int[] Lookups, string Status,
        int OriginalPosts, int ReplayPosts, JsonElement[] RequestRecords, JsonElement[] UiRecovery);
    private sealed record Reply(int Status, JsonElement Body);
    private sealed record Snapshot(decimal MainQ, decimal MainV, decimal? VehicleQ, decimal? VehicleV,
        decimal PoolQ, decimal Allocated, decimal Granted, decimal HeldEarly, decimal HeldLate,
        decimal LoadedEarly, decimal LoadedLate, decimal ReturnEarly, decimal ReturnLate,
        decimal Released, decimal NeverLoaded, int Rights, int Manifests, int Sales);
    private static readonly Snapshot Prepared = new(10,120000,null,null,10,0,0,0,0,0,0,0,0,0,0,0,0,0);
    private static readonly Snapshot Loaded = new(6,72000,4,48000,6,1,5,4,1,4,0,0,0,0,0,1,1,0);
    private static readonly Snapshot Returned = new(10,120000,0,0,10,0,5,4,1,4,0,4,0,5,1,1,1,0);
    private static readonly string[] Kinds = ["quota", "open", "load"];
    private static readonly string[] Codes = ["B_QUOTA_GRANTED", "B_VEHICLE_OPENED", "MANIFEST_LOADED"];

    internal static async Task Run(string root, string source)
    {
        var run = new DemoRun(Guid.NewGuid().ToString("N"));
        string folder = Directory.CreateDirectory(Path.Combine(root, "TestResults", "b01e3-owner-warehouse", run.Id)).FullName;
        string script = Path.Combine(root, "scripts", "Run-App03Dev.ps1");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        Task? hostTask = null;
        bool passed = false, removed = false;
        Exception? journeyFailure = null;
        var pairs = new List<Pair>();
        var receipts = new List<BrowserReceipt>();
        var observations = new List<object>();
        var processIds = new List<object>();
        var denials = new List<object>();
        var databaseStages = new List<DatabaseIdentity[]>();
        string? origin = null;
        int priorApi = 0, priorVite = 0;
        string[] oldTokens = [];
        DevF01Evidence.TableState[]? loadedState = null;
        try
        {
            // Start ordinary session without capability; all original stock
            // preparation uses signed public commands, not seeded SQL data.
            var host = await Open("Start", false);
            foreach (string tenant in DemoRun.Tenants)
            {
                string token = WarehouseToken(host, tenant);
                await Deny(host, tenant, token, Api + "/catalog", 404, "default");
                var pair = await Prepare(host, tenant);
                pairs.Add(pair);
                await Check("prepared", pair, Prepared);
            }
            var initialFinance = await DevF01Evidence.Capture(run, FinancialTables);
            await Stop(host);
            host = await Open("Resume", true);
            foreach (var pair in pairs)
            {
                string token = WarehouseToken(host, pair.Tenant);
                string other = pairs.Single(p => p.Tenant != pair.Tenant).Tenant;
                var peerBefore = (await DevF01Evidence.Capture(run, ProtectedTables)).Where(x => x.Tenant == other).ToArray();
                await Deny(host, pair.Tenant, (pair.Tenant == "tenant-a" ? host.CommercialCheckerToken : host.PeerCommercialCheckerToken)
                        ?? throw new InvalidOperationException("Missing checker credential."),
                    Api + "/catalog", 403, "warehouse-role");
                var receipt = await Browser(host, "load", pair);
                receipts.Add(receipt);
                await Check("loaded", pair, Loaded);
                await CheckCommands(host, pair, receipt, lookupOnly: false);
                await Check("after-replay", pair, Loaded);
                var peerAfter = (await DevF01Evidence.Capture(run, ProtectedTables)).Where(x => x.Tenant == other).ToArray();
                observations.Add(new { pair.Tenant, stage = "load-peer", before = peerBefore, after = peerAfter });
                Require(peerBefore.SequenceEqual(peerAfter), "Peer changed during warehouse writes or replay.");
                // The ordinary B-sale catalog must still exclude the loaded lot.
                var sale = await Send(host, SalesToken(host, pair.Tenant), "/api/synthetic/app02d2/trips/" + pair.Trip);
                Require(sale.Status == 200 && !sale.Body.GetProperty("lines").EnumerateArray()
                    .Any(l => l.TryGetProperty("lotTracked", out var flag) && flag.GetBoolean()), "Lot sale leaked into ordinary field catalog.");
                observations.Add(new { pair.Tenant, stage = "sale-containment", tripId = pair.Trip, httpStatus = sale.Status, lotLines = sale.Body.GetProperty("lines").EnumerateArray()
                    .Count(l => l.TryGetProperty("lotTracked", out var flag) && flag.GetBoolean()) });
                await Deny(host, pair.Tenant, SalesToken(host, pair.Tenant), "/api/synthetic/app02d2/b01d/sales", 404, "sale-verifier", new { });
                foreach (string route in new[] { "/__b01e3-witness/address", "/__b01e3-witness/cash", "/__b01e3-witness/verify" })
                    await Deny(host, pair.Tenant, token, route, 404, "witness-verifier", new { });
            }
            loadedState = await DevF01Evidence.Capture(run, ProtectedTables);
            await Stop(host);

            host = await Open("Resume", true);
            var resumedState = await DevF01Evidence.Capture(run, ProtectedTables);
            Require(loadedState.SequenceEqual(resumedState), "Resume changed loaded business state.");
            foreach (var pair in pairs)
            {
                string token = WarehouseToken(host, pair.Tenant);
                var original = receipts.Single(r => r.Tenant == pair.Tenant && r.Phase == "load");
                var peer = pairs.Single(p => p.Tenant != pair.Tenant);
                var peerBefore = (await DevF01Evidence.Capture(run, ProtectedTables)).Where(x => x.Tenant == peer.Tenant).ToArray();
                await Check("resumed", pair, Loaded);
                var recovered = await Browser(host, "resume", pair);
                Require(original.Commands.SequenceEqual(recovered.Commands) && recovered.RightId == original.RightId,
                    "Browser changed original identities on Resume.");
                receipts.Add(recovered);
                await CheckCommands(host, pair, original, lookupOnly: true);
                var wrongTrip = await Send(host, token, Api + "/trips/" + peer.Trip + "/rights");
                denials.Add(new { pair.Tenant, scope = "peer-trip", status = wrongTrip.Status });
                Require(wrongTrip.Status is 403 or 404, "Peer trip visible.");
                string actor = (await Send(host, token, Api + "/catalog")).Body.GetProperty("actorId").GetString()!;
                string commandId = Guid.NewGuid().ToString("N");
                var input = new { producerId = actor, commandId, sourceNumber = "B01W-U-" + commandId, tripId = pair.Trip };
                var unloaded = await Send(host, token, D3 + "/unload", input);
                Require(unloaded.Status == 200 && unloaded.Body.GetProperty("status").GetString() == "APPLIED",
                    "No-sale D3 unload did not apply.");
                var replayInput = input;
                var unloadReplay = await Send(host, token, D3 + "/unload", replayInput);
                Require(unloadReplay.Status == 200 && unloadReplay.Body.GetProperty("replayed").GetBoolean()
                    && unloadReplay.Body.GetProperty("sourceId").GetGuid() == unloaded.Body.GetProperty("sourceId").GetGuid(),
                    "D3 exit replay changed source.");
                observations.Add(new { pair.Tenant, stage = "unload", input, replayInput, httpStatus = unloaded.Status, replayHttpStatus = unloadReplay.Status,
                    outcome = unloaded.Body, replay = unloadReplay.Body });
                await Check("returned", pair, Returned);
                var peerAfter = (await DevF01Evidence.Capture(run, ProtectedTables)).Where(x => x.Tenant == peer.Tenant).ToArray();
                observations.Add(new { pair.Tenant, stage = "return-peer", before = peerBefore, after = peerAfter });
                Require(peerBefore.SequenceEqual(peerAfter), "Peer changed during Resume recovery or D3 exit.");
            }
            var finalFinance = await DevF01Evidence.Capture(run, FinancialTables);
            observations.Add(new { tenant = "both", stage = "finance-containment", before = initialFinance, after = finalFinance });
            Require(initialFinance.SequenceEqual(finalFinance), "Warehouse qualification changed sale, AR, cash or witness tables.");
            await Stop(host);
            passed = true;
        }
        catch (Exception exception)
        {
            journeyFailure = exception;
            throw;
        }
        finally
        {
            Exception? cleanupFailure = null;
            try
            {
                if (hostTask is { IsCompleted: false }) await StopSignal();
            }
            catch (Exception exception) { cleanupFailure ??= exception; }
            try
            {
                if (App03DevSession.HasManifest(run.Id))
                    await App03DevSession.Run("Remove", root, source, run.Id);
                removed = !App03DevSession.HasManifest(run.Id) && !await run.Exists("tenant-a") && !await run.Exists("tenant-b");
                if (!removed) throw new InvalidOperationException("Owned session cleanup incomplete.");
            }
            catch (Exception exception) { cleanupFailure ??= exception; }
            try
            {
                await File.WriteAllTextAsync(Path.Combine(folder, "warehouse-review.json"), JsonSerializer.Serialize(new
                {
                    schema = "B01E3_OWNER_WAREHOUSE_V1", source,
                    sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
                    runId = run.Id, workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    status = passed && removed ? "WAREHOUSE_VERIFIED" : "INCOMPLETE_OR_FAILED",
                    ordinaryOwnerDefault = "DISABLED", lotSaleAdmission = "DISABLED",
                    paymentWitness = "AUTHORITY_CONTRACT_ONLY", integratedLotJourney = "NOT_VERIFIED",
                    pairs, receipts, observations, processIds, databaseStages, denials, removed
                }, Json));
            }
            catch (Exception exception) { cleanupFailure ??= exception; }
            if (cleanupFailure is not null)
            {
                if (journeyFailure is not null)
                    Console.Error.WriteLine("B01E.3 secondary finalization failure: " + cleanupFailure.GetType().Name);
                else
                    ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
        Require(passed && removed, "Owner warehouse qualification or owned cleanup failed.");

        async Task<App03DevHost> Open(string operation, bool capability)
        {
            var ready = new TaskCompletionSource<App03DevHost>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostTask = App03DevSession.Run(operation, root, source, run.Id, h =>
            {
                ready.SetResult(h);
                return Task.CompletedTask;
            }, settlement: true, finance: true, successor: true, ownerB01WarehouseQualification: capability);
            if (await Task.WhenAny(ready.Task, hostTask).WaitAsync(ct) == hostTask) await hostTask;
            var h = await ready.Task.WaitAsync(ct);
            Require(origin is null || origin == h.WebUrl, "Launcher origin changed.");
            origin = h.WebUrl;
            Require(h.ApiPid != priorApi && h.VitePid != priorVite, "Resume reused host processes.");
            priorApi = h.ApiPid; priorVite = h.VitePid;
            processIds.Add(new { operation, capability, h.ApiPid, h.VitePid, h.WebUrl });
            foreach (string old in oldTokens)
                await Deny(h, "prior-host", old, App03 + "/session", 401, "old-credential");
            oldTokens = DemoRun.Tenants.Select(t => WarehouseToken(h, t)).ToArray();
            var identities = new List<DatabaseIdentity>();
            foreach (string t in DemoRun.Tenants)
            {
                await run.Verify(t, app03Session: true);
                await using var db = new SqlConnection(run.Connection(t));
                var row = await db.QuerySingleAsync<DatabaseIdentity>(new CommandDefinition("""
                    SELECT DB_NAME() Name,CAST(DB_ID() AS int) DatabaseId,d.create_date CreatedAt,
                      o.RunId Owner,m.Nonce,b.TenantId BoundTenant
                    FROM sys.databases d CROSS JOIN dbo.LocalDemoOwner o CROSS JOIN dbo.App00ScratchMarker m
                    CROSS JOIN dbo.AppTenantBinding b WHERE d.database_id=DB_ID() AND b.Slot=1
                    """, cancellationToken: ct));
                Require(row.Name == run.Name(t) && row.Owner == run.Id && row.Nonce == run.Id && row.BoundTenant == t,
                    "Wrong owned database.");
                identities.Add(row);
            }
            Require(identities.Select(x => x.DatabaseId).Distinct().Count() == 2, "Shared database.");
            var current = identities.ToArray();
            if (databaseStages.Count != 0) Require(databaseStages[0].SequenceEqual(current), "Database identity changed.");
            databaseStages.Add(current);
            return h;
        }

        async Task StopSignal()
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await App03DevSessionEvidence.RunScript(script, run.Id, cleanup.Token, "Stop");
            if (hostTask is not null) await hostTask.WaitAsync(cleanup.Token);
            hostTask = null;
        }
        async Task Stop(App03DevHost host)
        {
            using var api = Process.GetProcessById(host.ApiPid);
            using var vite = Process.GetProcessById(host.VitePid);
            await StopSignal();
            Require(api.HasExited && vite.HasExited, "Stop left child processes.");
        }

        async Task<Reply> Send(App03DevHost h, string token, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, h.WebUrl + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null) request.Content = JsonContent.Create(body, options: Json);
            using var response = await h.Client.SendAsync(request, ct);
            string raw = await response.Content.ReadAsStringAsync(ct);
            JsonElement data = default;
            if (raw.Length != 0)
            {
                try { using var doc = JsonDocument.Parse(raw); data = doc.RootElement.Clone(); }
                catch (JsonException) { }
            }
            return new((int)response.StatusCode, data);
        }
        async Task Deny(App03DevHost h, string tenant, string token, string path, int expected, string scope, object? body = null)
        {
            var reply = await Send(h, token, path, body);
            denials.Add(new { tenant, scope, path, status = reply.Status, expected });
            Require(reply.Status == expected, "Unexpected admission status: " + scope + " " + path);
        }
        async Task<Guid> Applied(App03DevHost h, string tenant, string token, string path, object input)
        {
            var result = await Send(h, token, App03 + path, input);
            Require(result.Status == 200 && result.Body.GetProperty("code").GetString() == "APPLIED",
                "Stock preparation failed: " + path);
            observations.Add(new { tenant, stage = "preparation", path, input, outcome = result.Body });
            return result.Body.GetProperty("id").GetGuid();
        }
        async Task<Pair> Prepare(App03DevHost h, string t)
        {
            string wh = WarehouseToken(h, t), suffix = t[^1..].ToUpperInvariant();
            var sku = await Applied(h, t, SalesToken(h, t), "/skus/create",
                new { commandId = Guid.NewGuid(), code = "B01W-SKU-" + suffix, name = "B01W lot SKU", baseUom = "EA" });
            var warehouse = await Applied(h, t, wh, "/warehouses/save",
                new { commandId = Guid.NewGuid(), id = (Guid?)null, version = (string?)null, code = "B01W-WH-" + suffix });
            var catalog = await Send(h, wh, App03 + "/warehouses");
            Require(catalog.Status == 200, "Warehouse catalog unavailable.");
            string version = catalog.Body.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == warehouse).GetProperty("version").GetString()!;
            // DTO constructor property names come from the shared API contracts.
            Guid ready = await Applied(h, t, wh, "/goods-receipts/readiness",
                new FmcgDms.Api.Persistence.App03PrepareReceipt(Guid.NewGuid(), warehouse, version, sku, "EA", "1", true));
            await Applied(h, t, wh, "/goods-receipts/post",
                new FmcgDms.Api.Persistence.App03ReceiptInput(Guid.NewGuid(), warehouse, "B01W-EARLY-" + suffix, null, true,
                    [new(sku, "4", "EARLY", "2026-11-28", "12000")]));
            await Applied(h, t, wh, "/goods-receipts/post",
                new FmcgDms.Api.Persistence.App03ReceiptInput(Guid.NewGuid(), warehouse, "B01W-LATE-" + suffix, null, true,
                    [new(sku, "6", "LATE", "2026-11-30", "12000")]));
            await Applied(h, t, wh, "/goods-receipts/sales-readiness",
                new FmcgDms.Api.Persistence.App03PromoteSalesStock(Guid.NewGuid(), ready, warehouse, sku, version, "10", "120000", true));
            await run.Verify(t, app03Session: true);
            await using var db = new SqlConnection(run.Connection(t));
            var trip = await db.QuerySingleAsync<(Guid Id, Guid Vehicle)>(new CommandDefinition("""
                SELECT Id,VehicleLocationId FROM dbo.Trip WHERE TenantId=@t AND Code='DEV-20261123-A'
                """, new { t }, cancellationToken: ct));
            return new(t, warehouse, sku, trip.Id, trip.Vehicle);
        }

        async Task<BrowserReceipt> Browser(App03DevHost h, string phase, Pair pair)
        {
            var start = new ProcessStartInfo("node") { WorkingDirectory = Path.Combine(root, "web"), UseShellExecute = false, CreateNoWindow = true };
            foreach (string arg in new[] { "node_modules/@playwright/test/cli.js", "test", "--config", "playwright.b01e3-owner-warehouse.config.ts" })
                start.ArgumentList.Add(arg);
            start.Environment["APP02C1_WEB_URL"] = h.WebUrl;
            start.Environment["APP02C1_RUN_ID"] = run.Id;
            start.Environment["B01W_PHASE"] = phase;
            start.Environment["B01W_DIR"] = folder;
            start.Environment["B01W_TENANT"] = pair.Tenant;
            start.Environment["B01W_TOKEN"] = WarehouseToken(h, pair.Tenant);
            start.Environment["B01W_TRIP"] = pair.Trip.ToString();
            start.Environment["B01W_WH"] = pair.Warehouse.ToString();
            start.Environment["B01W_SKU"] = pair.Sku.ToString();
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Browser could not start.");
            try
            {
                await process.WaitForExitAsync(ct);
                Require(process.ExitCode == 0, "Warehouse browser failed: " + phase + " " + pair.Tenant);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            }
            var r = JsonSerializer.Deserialize<BrowserReceipt>(await File.ReadAllTextAsync(Path.Combine(folder, phase + "-" + pair.Tenant + ".json"), ct), Json)
                ?? throw new InvalidOperationException("Missing browser evidence.");
            Require(r.RunId == run.Id && r.Phase == phase && r.Tenant == pair.Tenant && r.Trip == pair.Trip
                && r.Warehouse == pair.Warehouse && r.Sku == pair.Sku && r.RightId != Guid.Empty
                && r.Commands.Select(c => c.Kind).SequenceEqual(Kinds) && r.Commands.Select(c => c.CommandId).Distinct().Count() == 3
                && r.Commands.All(c => c.CommandId != Guid.Empty) && r.Commands[0].SourceId.HasValue && r.Commands[1].SourceId is null
                && r.Commands[2].SourceId.HasValue && r.Status == "PASS"
                && r.OriginalPosts == (phase == "load" ? 3 : 0) && r.ReplayPosts == (phase == "load" ? 1 : 0)
                && r.Posts == (phase == "load" ? 4 : 0) && r.RequestRecords.Length == r.Posts
                && r.UiRecovery.Length == (phase == "load" ? 2 : 0)
                && r.Lookups.SequenceEqual(phase == "resume" ? new[] { 200, 200, 200 } : Array.Empty<int>()), "Invalid browser evidence.");
            return r;
        }

        async Task CheckCommands(App03DevHost h, Pair pair, BrowserReceipt receipt, bool lookupOnly)
        {
            string token = WarehouseToken(h, pair.Tenant);
            for (int i = 0; i < receipt.Commands.Length; i++)
            {
                var command = receipt.Commands[i];
                string path = Api + "/trips/" + pair.Trip + "/" + (command.Kind == "quota" ? "grants" : "commands") + "/" + command.CommandId;
                var outcome = await Send(h, token, path);
                Require(outcome.Status == 200 && outcome.Body.GetProperty("status").GetString() == "APPLIED"
                    && outcome.Body.GetProperty("outcomeCode").GetString() == Codes[i]
                    && outcome.Body.GetProperty("replayed").GetBoolean()
                    && (command.SourceId is Guid s ? outcome.Body.GetProperty("sourceId").GetGuid() == s
                        : outcome.Body.GetProperty("sourceId").ValueKind == JsonValueKind.Null), "Original lookup mismatch.");
                observations.Add(new { pair.Tenant, stage = lookupOnly ? "resume-lookup" : "load-lookup", command, outcome = outcome.Body });
                if (!lookupOnly)
                {
                    using var original = JsonDocument.Parse(command.RequestJson);
                    Require(original.RootElement.GetProperty("commandId").GetGuid() == command.CommandId
                        && original.RootElement.GetProperty("tripId").GetGuid() == pair.Trip, "Browser request identity mismatch.");
                    var replay = await Send(h, token, Api + "/" + command.Kind, original.RootElement);
                    Require(replay.Status == 200 && replay.Body.GetProperty("status").GetString() == "APPLIED"
                        && replay.Body.GetProperty("outcomeCode").GetString() == Codes[i]
                        && replay.Body.GetProperty("replayed").GetBoolean()
                        && (command.SourceId is Guid sourceId ? replay.Body.GetProperty("sourceId").GetGuid() == sourceId
                            : replay.Body.GetProperty("sourceId").ValueKind == JsonValueKind.Null), "Same-ID warehouse replay mismatch.");
                    observations.Add(new { pair.Tenant, stage = "same-id-replay", command, outcome = replay.Body });
                }
            }
        }

        async Task Check(string stage, Pair p, Snapshot expected)
        {
            await run.Verify(p.Tenant, app03Session: true);
            await using var db = new SqlConnection(run.Connection(p.Tenant));
            var actual = await db.QuerySingleAsync<Snapshot>(new CommandDefinition("""
                SELECT m.OnHandBaseQuantity MainQ,m.OnHandCostAmount MainV,v.OnHandBaseQuantity VehicleQ,v.OnHandCostAmount VehicleV,
                  p.OnHandBaseQuantity PoolQ,p.AllocatedBaseQuantity Allocated,
                  COALESCE((SELECT SUM(GrantedBaseQuantity) FROM dbo.StockRight WHERE TenantId=@Tenant AND TripId=@Trip AND SkuId=@Sku AND RightKind='B'),0) Granted,
                  COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotHold h JOIN dbo.StockRight r ON r.TenantId=h.TenantId AND r.Id=h.StockRightId JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='EARLY'),0) HeldEarly,
                  COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotHold h JOIN dbo.StockRight r ON r.TenantId=h.TenantId AND r.Id=h.StockRightId JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='LATE'),0) HeldLate,
                  COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotLoad h JOIN dbo.TripManifestLine r ON r.TenantId=h.TenantId AND r.Id=h.ManifestLineId JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='EARLY'),0) LoadedEarly,
                  COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotLoad h JOIN dbo.TripManifestLine r ON r.TenantId=h.TenantId AND r.Id=h.ManifestLineId JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='LATE'),0) LoadedLate,
                  COALESCE((SELECT SUM(h.Quantity) FROM dbo.App03LotUnload h JOIN dbo.TripManifestLine r ON r.TenantId=h.TenantId AND r.Id=h.ManifestLineId JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='EARLY'),0) ReturnEarly,
                  COALESCE((SELECT SUM(h.Quantity) FROM dbo.App03LotUnload h JOIN dbo.TripManifestLine r ON r.TenantId=h.TenantId AND r.Id=h.ManifestLineId JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='LATE'),0) ReturnLate,
                  COALESCE((SELECT SUM(ReleasedBaseQuantity) FROM dbo.D3BQuotaRelease WHERE TenantId=@Tenant AND TripId=@Trip AND SkuId=@Sku),0) Released,
                  COALESCE((SELECT SUM(NeverLoadedBaseQuantity) FROM dbo.D3BQuotaRelease WHERE TenantId=@Tenant AND TripId=@Trip AND SkuId=@Sku),0) NeverLoaded,
                  (SELECT COUNT(*) FROM dbo.StockRight WHERE TenantId=@Tenant AND TripId=@Trip AND SkuId=@Sku AND RightKind='B') Rights,
                  (SELECT COUNT(*) FROM dbo.TripManifestLine WHERE TenantId=@Tenant AND TripId=@Trip AND SkuId=@Sku AND RightKind='B') Manifests,
                  (SELECT COUNT(*) FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND TripId=@Trip) Sales
                FROM dbo.PhysicalStockBalance m JOIN dbo.StockPool p ON p.TenantId=m.TenantId AND p.StockLocationId=m.StockLocationId AND p.SkuId=m.SkuId
                LEFT JOIN dbo.PhysicalStockBalance v ON v.TenantId=m.TenantId AND v.StockLocationId=@Vehicle AND v.SkuId=m.SkuId
                WHERE m.TenantId=@Tenant AND m.StockLocationId=@Warehouse AND m.SkuId=@Sku
                """, p, cancellationToken: ct));
            observations.Add(new { p.Tenant, stage, expected, actual });
            Require(actual == expected, "Raw SQL quantity, cost, FEFO, quota or exit mismatch: " + p.Tenant + " " + stage);
        }
    }

    private static string SalesToken(App03DevHost h, string t) => t == "tenant-a" ? h.SourceToken : h.PeerToken;
    private static string WarehouseToken(App03DevHost h, string t) => t == "tenant-a" ? h.ReceiverToken : h.PeerToken;
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
