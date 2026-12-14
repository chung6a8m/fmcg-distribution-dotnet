using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Real ordinary host + real Chromium + independently read physical tenant DBs.
// No isolated verifier, no direct business writes, no cashier acceptance.
internal static class B01E3W3BProductEvidence
{
    private const string Api = "/api/synthetic/app03/b-cash";
    private const string App03 = "/api/synthetic/app03";
    private const string AddressApi = App03 + "/b-address";
    private const string WarehouseApi = App03 + "/b-lot-warehouse";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] ProtectedTables = [
        "StockPool", "StockRight", "BQuota", "PhysicalStockOpening", "PhysicalStockBalance",
        "PhysicalStockMovement", "BusinessCommand", "BusinessSource", "BusinessSourceLine", "LedgerEffect",
        "TripManifest", "TripManifestLine", "F03Lot", "F03LotHold", "F03LotLoad", "F03LotIssue",
        "SaleDelivery", "DeliveryStockIssue", "ReceivableOpenItem", "CashReceipt", "ReceiptAllocation",
        "CashHandoverAcceptance", "D2ShipToBinding", "VerifiedCashEvidence"];
    private sealed record Subject(string Tenant, string Actor, Guid Trip, Guid Customer, Guid Selection,
        Guid Warehouse, Guid Sku, Guid Vehicle, Guid Snapshot = default, Guid Pending = default,
        Guid Right = default, Guid Manifest = default, Guid AOrder = default, Guid ALine = default,
        Guid AConfirm = default, Guid ARight = default);
    private sealed record BrowserReceipt(string RunId, string Tenant, string Phase, Guid Trip,
        Guid Customer, Guid Selection, Guid Snapshot, Guid Sku, Guid Manifest, string CommandId, Guid SourceId,
        string RequestJson, int Posts, int Lookups, JsonElement Outcome, JsonElement Lookup,
        string ReplayJson, JsonElement Replay, JsonElement Guards, int RevokedStatus, string Status);
    private sealed record DatabaseIdentity(string Name, int DatabaseId, DateTime CreatedAt,
        string Owner, string Nonce, string BoundTenant);
    private sealed record Reply(int Status, JsonElement Body);
    private sealed record HostInstance(string Action, bool Qualified, int ApiPid, int VitePid,
        long ApiStartUtcTicks, long ViteStartUtcTicks);
    private sealed class W3AOracle
    {
        public decimal Sold { get; set; }
        public decimal Collected { get; set; }
        public decimal Applied { get; set; }
        public decimal Outstanding { get; set; }
        public decimal Custody { get; set; }
        public decimal Issued { get; set; }
        public decimal Early { get; set; }
        public decimal Late { get; set; }
        public decimal Counted { get; set; }
        public decimal Pending { get; set; }
        public decimal Fund { get; set; }
        public decimal FundEffects { get; set; }
        public decimal CashierAcceptances { get; set; }
        public decimal QuotaConsumed { get; set; }
        public decimal LedgerQuotaConsumed { get; set; }
        public decimal LedgerCogs { get; set; }
    }

    private sealed class W3ACommittedRow
    {
        public Guid SourceId { get; set; }
        public string ProducerId { get; set; } = "";
        public string CommandId { get; set; } = "";
        public string ActorId { get; set; } = "";
        public string CommandStatus { get; set; } = "";
        public string OutcomeCode { get; set; } = "";
        public string EvidenceRef { get; set; } = "";
        public string VerifiedBy { get; set; } = "";
        public string VerificationStatus { get; set; } = "";
        public decimal VerifiedAmount { get; set; }
        public decimal ReceivedAmount { get; set; }
        public decimal AppliedAmount { get; set; }
        public decimal PayableAmount { get; set; }
        public decimal BaseQuantity { get; set; }
        public decimal CostAmount { get; set; }
        public Guid TripId { get; set; }
        public Guid CustomerId { get; set; }
        public Guid ShipToSnapshotId { get; set; }
    }


    internal static async Task Run(string root, string source, bool w3c = false, bool w3d = false, string? positiveMode = null)
    {
        if (w3d && !w3c) throw new ArgumentException("W3D requires W3C continuity.");
        if (positiveMode is not null && (w3c || w3d || positiveMode is not ("b-only" or "mixed")))
            throw new ArgumentException("W3D positive mode must be an independent owned run.");
        bool mixed = positiveMode == "mixed";
        var run = new DemoRun(Guid.NewGuid().ToString("N"));
        string folder = Directory.CreateDirectory(positiveMode is not null
            ? Path.Combine(root,"TestResults","b01e3-w3d-positive",positiveMode,run.Id,"w3b-preparation")
            : w3c ? Path.Combine(root, "TestResults", w3d ? "b01e3-w3d" : "b01e3-w3c", run.Id, "w3b-preparation")
            : Path.Combine(root, "TestResults", "b01e3-w3b", run.Id)).FullName;
        var w3cEvidence = w3c ? new B01E3W3CProductEvidence(root, run, Directory.GetParent(folder)!.FullName) : null;
        var w3dEvidence = w3d ? new B01E3W3DIntegratedEvidence(run, Directory.GetParent(folder)!.FullName, root) : null;
        var positive = positiveMode is not null ? new B01E3W3DPositiveEvidence(run, Directory.GetParent(folder)!.FullName, root, positiveMode) : null;
        string script = Path.Combine(root, "scripts", "Run-App03Dev.ps1");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(w3d || positiveMode is not null ? 15 : w3c ? 12 : 7));
        var ct = deadline.Token;
        Task? hostTask = null;
        App03DevHost? live = null;
        Exception? originalFailure = null;
        var subjects = new List<Subject>();
        var browsers = new List<BrowserReceipt>();
        var sql = new List<object>();
        var denials = new List<object>();
        var processes = new List<HostInstance>();
        var stops = new List<object>();
        var databases = new List<DatabaseIdentity[]>();
        var replays = new List<object>();
        var peerComparisons = new List<object>();
        var preparation = new List<object>();
        var revocations = new List<object>();
        var cutoffInterruptions = new List<object>();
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
                subjects.Add(await Prepare(live, tenant));
            }
            await Stop(live); live = null;
            live = await Open("Resume", true);
            for (int i = 0; i < subjects.Count; i++) subjects[i] = await Load(live, subjects[i]);
            foreach (var subject in subjects)
            {
                var peer = subjects.Single(x => x.Tenant != subject.Tenant);
                await Deny(live, subject.Tenant, Sales(live, subject.Tenant),
                    Api + "/trips/" + peer.Trip + "/sale-workspace", 403, "peer-trip");
                await Deny(live, subject.Tenant, WarehouseOnly(live, subject.Tenant),
                    Api + "/trips/" + subject.Trip + "/sale-workspace", 403, "warehouse-not-sales");
                var peerBefore = (await DevF01Evidence.Capture(run, ProtectedTables)).Where(x => x.Tenant == peer.Tenant).ToArray();
                sql.Add(await CheckSql(subject, "before"));
                var receipt = await Browser(live, subject, "sell");
                browsers.Add(receipt);
                sql.Add(await CheckSql(subject, "posted"));
                var original = JsonSerializer.Deserialize<B01E3AtomicSaleInput>(receipt.RequestJson, Json)
                    ?? throw new InvalidOperationException("Missing original W3B input.");
                var beforeReplay = await DevF01Evidence.Capture(run, ProtectedTables);
                var replay = await SendRaw(live, Sales(live, subject.Tenant), Api + "/sales", receipt.RequestJson);
                Require(replay.Status == 200 && replay.Body.GetProperty("replayed").GetBoolean()
                    && replay.Body.GetProperty("sourceId").GetGuid() == receipt.SourceId
                    && replay.Body.GetProperty("outcomeCode").GetString() == "B01E3_W3A_POSTED", "Original replay mismatch.");
                var conflict = await Send(live, Sales(live, subject.Tenant), Api + "/sales",
                    original with { CountedCashAmount = 41000m });
                Require(conflict.Status == 409 && conflict.Body.GetProperty("status").GetString() == "CONFLICT",
                    "Changed same-ID body must conflict.");
                var afterReplay = await DevF01Evidence.Capture(run, ProtectedTables);
                Require(beforeReplay.SequenceEqual(afterReplay), "Replay or conflict mutated business tables.");
                replays.Add(new { subject.Tenant, receipt.CommandId, receipt.SourceId, replayStatus = replay.Status,
                    replayBody = replay.Body, conflictStatus = conflict.Status, conflictBody = conflict.Body,
                    before = beforeReplay, after = afterReplay });
                var peerAfter = afterReplay.Where(x => x.Tenant == peer.Tenant).ToArray();
                Require(peerBefore.SequenceEqual(peerAfter), "Sale changed peer tenant.");
                peerComparisons.Add(new { subject.Tenant, peer = peer.Tenant, before = peerBefore, after = peerAfter });
            }
            baseline = await DevF01Evidence.Capture(run, ProtectedTables);
            await Stop(live); live = null;
            live = await Open("Resume", true);
            foreach (var subject in subjects)
            {
                var receipt = await Browser(live, subject, "resume");
                var original = browsers.Single(x => x.Tenant == subject.Tenant && x.Phase == "sell");
                Require(receipt.CommandId == original.CommandId && receipt.SourceId == original.SourceId
                    && receipt.RequestJson == original.RequestJson, "Resume changed original source.");
                browsers.Add(receipt);
                sql.Add(await CheckSql(subject, "resumed"));
            }
            after = await DevF01Evidence.Capture(run, ProtectedTables);
            noEffects = baseline.SequenceEqual(after);
            Require(noEffects, "Stop/Resume or fresh browser mutated business tables.");
            if (w3cEvidence is not null)
                live = await w3cEvidence.Execute(live,
                    subjects.Select(x => new B01E3W3CProductEvidence.Subject(x.Tenant,x.Actor,x.Trip)).ToArray(),
                    async host => { await Stop(host); live=null; live=await Open("Resume",true); return live; },ct);
            if (w3dEvidence is not null)
                live = await w3dEvidence.Execute(live, subjects.Select(x => new B01E3W3DIntegratedEvidence.Subject(
                    x.Tenant,x.Trip,x.Warehouse,x.Sku,x.Vehicle,x.Right,
                    browsers.Single(r => r.Tenant == x.Tenant && r.Phase == "sell").SourceId)).ToArray(),
                    async (host, nextDay) =>
                    {
                        await Stop(host); live = null;
                        var day = App03DayBootstrap.FirstDay;
                        DateTime before = await App03DevSession.ReadW3DClock(source, run.Id);
                        DateTime published, retry, sameDay;
                        if (nextDay)
                        {
                            await App03DevSession.Run("NextDay", root, source, run.Id, businessDate: day.AddDays(1));
                            published = await App03DevSession.ReadW3DClock(source, run.Id);
                            await App03DevSession.Run("NextDay", root, source, run.Id, businessDate: day.AddDays(1));
                            retry = await App03DevSession.ReadW3DClock(source, run.Id);
                            sameDay = retry;
                        }
                        else
                        {
                            published = await App03DevSession.AdvanceW3DCutoff(source, run.Id, day);
                            retry = await App03DevSession.AdvanceW3DCutoff(source, run.Id, day);
                            await App03DevSession.Run("NextDay", root, source, run.Id, businessDate: day);
                            sameDay = await App03DevSession.ReadW3DClock(source, run.Id);
                        }
                        live = await Open("Resume", true);
                        return (live, before, published, retry, sameDay);
                    },ct);
            if (positive is not null)
                live = await positive.Execute(live, subjects.Select(x => new B01E3W3DPositiveEvidence.Subject(
                    x.Tenant,x.Trip,x.Warehouse,x.Sku,x.Vehicle,x.Right,
                    browsers.Single(r => r.Tenant == x.Tenant && r.Phase == "sell").SourceId,
                    x.AOrder,x.ALine,x.AConfirm,x.ARight)).ToArray(),
                    async (current, day, advanceDay) =>
                    {
                        await Stop(current); live=null;
                        var before = await App03DevSession.ReadW3DClock(source,run.Id);
                        DateTime published, retry, sameDay;
                        if (advanceDay)
                        {
                            await App03DevSession.Run("NextDay",root,source,run.Id,businessDate:day.AddDays(1));
                            published = await App03DevSession.ReadW3DClock(source,run.Id);
                            await App03DevSession.Run("NextDay",root,source,run.Id,businessDate:day.AddDays(1));
                            retry = await App03DevSession.ReadW3DClock(source,run.Id);
                            sameDay = retry;
                        }
                        else
                        {
                            if(day==App03DayBootstrap.FirstDay)
                            {
                                App03DevSession.W3DCutoffInterrupted? interrupted=null;
                                try { await App03DevSession.AdvanceW3DCutoff(source,run.Id,day,interruptAfterPublish:true); }
                                catch(App03DevSession.W3DCutoffInterrupted ex) { interrupted=ex; }
                                var witness=interrupted ?? throw new InvalidOperationException("Expected cutoff interruption");
                                Require(witness.ManifestUtc==before.AddHours(1) &&
                                    witness.ClockFile==before.ToString("O"),"actual manifest/clock split");
                                live=await Open("Resume",true);
                                int resumedApiPid=live.ApiPid, resumedVitePid=live.VitePid;
                                await Stop(live);live=null;
                                published=await App03DevSession.ReadW3DClock(source,run.Id);
                                Require(published==witness.ManifestUtc,"Resume did not converge published cutoff");
                                cutoffInterruptions.Add(new{day,before,manifestUtc=witness.ManifestUtc,
                                    clockFileBeforeResume=witness.ClockFile,published,resumedApiPid,resumedVitePid});
                            }
                            else published = await App03DevSession.AdvanceW3DCutoff(source,run.Id,day);
                            retry = await App03DevSession.AdvanceW3DCutoff(source,run.Id,day);
                            await App03DevSession.Run("NextDay",root,source,run.Id,businessDate:day);
                            sameDay = await App03DevSession.ReadW3DClock(source,run.Id);
                        }
                        live = await Open("Resume",true);
                        return (live,before,published,retry,sameDay);
                    },ct);
            await Stop(live); live = null;
            completed = true;
        }
        catch (Exception ex) { originalFailure = ex; throw; }
        finally
        {
            Exception? cleanupError = null;
            // Preserve the scenario evidence before destructive owned-scratch cleanup.
            // The post-cleanup receipt remains the only acceptance candidate.
            try { await WriteReport("w3b-precleanup.json"); }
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
                if (!removed) throw new InvalidOperationException("W3B owned DB cleanup failed.");
            }
            catch (Exception ex) { cleanupError ??= ex; }
            try
            {
                await WriteReport("w3b-review.json");
                if(w3cEvidence is not null)
                    await w3cEvidence.WriteReport(source,completed,removed,
                        w3d ? processes.Take(4).ToArray() : processes.ToArray(),
                        w3d ? stops.Take(4).ToArray() : stops.ToArray(),
                        w3d ? databases.Take(4).ToArray() : databases.ToArray());
                if (w3dEvidence is not null)
                    await w3dEvidence.WriteReport(source,completed,removed,originalFailure?.GetType().Name,
                        processes,stops,databases);
                if(positive is not null)
                    await positive.WriteReport(source,completed,removed,originalFailure?.GetType().Name,
                        processes,stops,databases);
            }
            catch (Exception ex) { cleanupError ??= ex; }
            if (cleanupError is not null)
            {
                if (originalFailure is not null)
                    Console.Error.WriteLine("W3B secondary cleanup: " + cleanupError.GetType().Name);
                else ExceptionDispatchInfo.Capture(cleanupError).Throw();
            }
        }
        Require(completed && removed && noEffects, "W3B ordinary qualification incomplete.");

        Task WriteReport(string name) => File.WriteAllTextAsync(Path.Combine(folder, name),
            JsonSerializer.Serialize(new
            {
                schema = "B01E3_W3B_PRODUCT_V1", source,
                sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
                workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                runId = run.Id, status = completed && removed && noEffects ? "COMPLETE" : "INCOMPLETE_OR_FAILED",
                failureType = originalFailure?.GetType().Name,
                subjects, browsers, sql, denials, processes, stops, databases, replays, peerComparisons,
                preparation, revocations, positiveMode, cutoffInterruptions,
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
            using (var api = Process.GetProcessById(h.ApiPid))
            using (var vite = Process.GetProcessById(h.VitePid))
            {
                Require(!api.HasExited && !vite.HasExited && api.Id != vite.Id, "W3B host instance missing.");
                processes.Add(new(action, qualified, api.Id, vite.Id,
                    api.StartTime.ToUniversalTime().Ticks, vite.StartTime.ToUniversalTime().Ticks));
            }
            foreach (var old in previousTokens)
                await Deny(h, old.Tenant, old.Token, "/api/synthetic/app03/session", 401, "old-host-token",
                    credentialRole: old.Role);
            previousTokens = [("tenant-a", "sales", h.SourceToken), ("tenant-b", "sales", h.PeerToken),
                ("tenant-a", "warehouse", h.ReceiverToken),
                ("tenant-b", "warehouse", WarehouseOnly(h, "tenant-b"))];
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
                    && row.Nonce == run.Id && row.BoundTenant == tenant, "W3B DB identity drift.");
                rows.Add(row);
            }
            var current = rows.ToArray();
            Require(current.Select(d => d.DatabaseId).Distinct().Count() == 2, "W3B same tenant database.");
            if (databases.Count > 0) Require(databases[0].SequenceEqual(current), "W3B changed database at resume.");
            databases.Add(current);
            return h;
        }
        async Task Stop(App03DevHost host)
        {
            using var api = Process.GetProcessById(host.ApiPid);
            using var vite = Process.GetProcessById(host.VitePid);
            // Process.GetProcessById does not retain a handle merely by reading StartTime.
            // Pin each live OS process before Stop; ExitTime must refer to this instance,
            // even when Windows reuses its PID after the host has exited.
            Require(!api.SafeHandle.IsInvalid && !vite.SafeHandle.IsInvalid && !api.HasExited && !vite.HasExited,
                "W3B live process handles unavailable.");
            var instance = processes[^1];
            long apiStartUtcTicks = api.StartTime.ToUniversalTime().Ticks;
            long viteStartUtcTicks = vite.StartTime.ToUniversalTime().Ticks;
            Require(api.Id == instance.ApiPid && vite.Id == instance.VitePid &&
                apiStartUtcTicks == instance.ApiStartUtcTicks && viteStartUtcTicks == instance.ViteStartUtcTicks,
                "W3B Stop does not refer to the observed live host instances.");
            using var stopDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await App03DevSessionEvidence.RunScript(script, run.Id, stopDeadline.Token, "Stop");
            if (hostTask is not null) await hostTask.WaitAsync(stopDeadline.Token);
            hostTask = null;
            Require(api.HasExited && vite.HasExited, "W3B Stop left child processes.");
            stops.Add(new { host.ApiPid, host.VitePid, apiStartUtcTicks, viteStartUtcTicks,
                apiExitUtcTicks = api.ExitTime.ToUniversalTime().Ticks,
                viteExitUtcTicks = vite.ExitTime.ToUniversalTime().Ticks,
                apiExited = api.HasExited, viteExited = vite.HasExited });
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
            Require(reply.Status == status, "W3B containment failure " + kind + ": " + reply.Status);
        }

        async Task<Reply> SendRaw(App03DevHost host, string token, string path, string raw)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, host.WebUrl + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new StringContent(raw, Encoding.UTF8, "application/json");
            using var reply = await host.Client.SendAsync(req, ct);
            using var document = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(ct));
            return new((int)reply.StatusCode, document.RootElement.Clone());
        }

        async Task<Guid> Applied(App03DevHost h, string tenant, string token, string path, object input)
        {
            var reply = await Send(h, token, App03 + path, input);
            Require(reply.Status == 200 && reply.Body.GetProperty("code").GetString() == "APPLIED",
                "W3B preparation failed: " + tenant + " " + path);
            return reply.Body.GetProperty("id").GetGuid();
        }

        async Task<Subject> Prepare(App03DevHost host, string tenant)
        {
            var token = Sales(host, tenant);
            var h = host; string t = tenant;
            string wh = Warehouse(h, t), suffix = t[^1..].ToUpperInvariant();
            var sku = await Applied(h, t, Sales(h, t), "/skus/create",
                new { commandId = Guid.NewGuid(), code = "B01W3B-SKU-" + suffix, name = "B01W lot SKU", baseUom = "EA" });
            var warehouse = await Applied(h, t, wh, "/warehouses/save",
                new { commandId = Guid.NewGuid(), id = (Guid?)null, version = (string?)null, code = "B01W3B-WH-" + suffix });
            var catalog = await Send(h, wh, App03 + "/warehouses");
            Require(catalog.Status == 200, "Warehouse catalog unavailable.");
            string version = catalog.Body.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == warehouse).GetProperty("version").GetString()!;
            // DTO constructor property names come from the shared API contracts.
            Guid ready = await Applied(h, t, wh, "/goods-receipts/readiness",
                new FmcgDms.Api.Persistence.App03PrepareReceipt(Guid.NewGuid(), warehouse, version, sku, "EA", "1", true));
            await Applied(h, t, wh, "/goods-receipts/post",
                new FmcgDms.Api.Persistence.App03ReceiptInput(Guid.NewGuid(), warehouse, "B01W3B-EARLY-" + suffix, null, true,
                    [new(sku, "4", "EARLY", "2026-11-28", "12000")]));
            await Applied(h, t, wh, "/goods-receipts/post",
                new FmcgDms.Api.Persistence.App03ReceiptInput(Guid.NewGuid(), warehouse, "B01W3B-LATE-" + suffix, null, true,
                    [new(sku, "6", "LATE", "2026-11-30", "12000")]));
            await Applied(h, t, wh, "/goods-receipts/sales-readiness",
                new FmcgDms.Api.Persistence.App03PromoteSalesStock(Guid.NewGuid(), ready, warehouse, sku, version, "10", "120000", true));

            var session = await Send(host, token, "/api/synthetic/app03/session");
            Require(session.Status == 200, "Missing signed W3B session.");
            string actor = session.Body.GetProperty("actorId").GetString()!;

            var customer = await Send(host, token, "/api/synthetic/app02c1/customers/save",
                new C1CustomerInput(Guid.NewGuid(), null, null, "B01W3B-" + suffix,
                    "W3B cash proposal customer " + suffix));
            Require(customer.Status == 200 && customer.Body.GetProperty("code").GetString() == "APPLIED",
                "W3B C1 customer creation failed.");
            Guid customerId = customer.Body.GetProperty("id").GetGuid();
            var select = await Send(host, token, "/api/synthetic/app02c1/ship-to-selections",
                new C1SelectionInput(Guid.NewGuid(), customerId, null, null, null,
                    new C1Address("VN", "HN", "Hai Phong", "Duong W3B " + suffix, "Nguoi nhan W3B")));
            Require(select.Status == 200 && select.Body.GetProperty("code").GetString() == "APPLIED",
                "W3B C1 source selection failed.");
            await using var db = new SqlConnection(run.Connection(tenant));
            Guid trip = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT t.Id FROM dbo.Trip t JOIN dbo.C4DeliveryWriter w
                  ON w.TenantId=t.TenantId AND w.TripId=t.Id AND w.ActorId COLLATE Latin1_General_100_BIN2=@Actor
                WHERE t.TenantId=@Tenant AND t.Code='DEV-20261123-A'
                """, new { Tenant = tenant, Actor = actor }, cancellationToken: ct));
            Guid vehicle = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT VehicleLocationId FROM dbo.Trip WHERE TenantId=@tenant AND Id=@trip",
                new { tenant, trip }, cancellationToken: ct));
            var from = DateTimeOffset.Parse("2026-11-23T02:00:00Z");
            string checker = (tenant == "tenant-a" ? host.CommercialCheckerToken : host.PeerCommercialCheckerToken)
                ?? throw new InvalidOperationException("Missing commercial checker.");
            Guid aOrder=Guid.Empty,aLine=Guid.Empty,aConfirm=Guid.Empty,aRight=Guid.Empty;
            if(mixed)
            {
                Guid aPlan=await Applied(host,tenant,token,"/commercial-a/propose",
                    new App03CommercialProposalInput(Guid.NewGuid(),customerId,0,from,from.AddDays(7),
                        "EXCLUSIVE","0",7,"1000000",[new(sku,"18000","0")],true));
                var aProposals=await Send(host,checker,App03+"/commercial-a");
                Require(aProposals.Status==200,"missing A checker proposals");
                string aHash=aProposals.Body.GetProperty("proposals").EnumerateArray()
                    .Single(x=>x.GetProperty("id").GetGuid()==aPlan).GetProperty("hash").GetString()!;
                await Applied(host,tenant,checker,"/commercial-a/approve",
                    new App03CommercialApproveInput(Guid.NewGuid(),aPlan,aHash,true));
                var aSelect=await Send(host,token,"/api/synthetic/app02c1/ship-to-selections",
                    new C1SelectionInput(Guid.NewGuid(),customerId,null,null,null,
                        new C1Address("VN","HN","Hai Phong","Duong W3D A "+suffix,"Nguoi nhan A")));
                Require(aSelect.Status==200 && aSelect.Body.GetProperty("code").GetString()=="APPLIED","A selection");
                Guid aSelection=aSelect.Body.GetProperty("id").GetGuid();
                aOrder=await ACommand("/api/synthetic/app02c2/drafts",token,
                    new C2DraftInput(Guid.NewGuid(),customerId,trip,aSelection,[new(sku,3)]));
                aConfirm=await ACommand("/api/synthetic/app02c2/confirm",token,
                    new C2ConfirmInput(Guid.NewGuid(),aOrder));
                aLine=await db.QuerySingleAsync<Guid>(new CommandDefinition(
                    "SELECT Id FROM dbo.AOrderLine WHERE TenantId=@Tenant AND AOrderId=@Order",
                    new {Tenant=tenant,Order=aOrder},cancellationToken:ct));
                Guid aReserve=await ACommand("/api/synthetic/app02c2/reserve",wh,
                    new C2ReserveInput(Guid.NewGuid(),aOrder,aLine,warehouse,3,aConfirm));
                aRight=await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                    SELECT r.Id FROM dbo.StockRight r JOIN dbo.BusinessSourceLine l
                        ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                    WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind='A'
                    """,new{Tenant=tenant,Source=aReserve},cancellationToken:ct));
            }

            Guid plan = await Applied(host, tenant, token, "/commercial-b/propose",
                new App03CommercialProposalInput(Guid.NewGuid(), customerId, mixed?1:0, from, from.AddDays(7),
                    "EXCLUSIVE", "0", 0, "0", [new(sku, "20000", "0")], true));
            var proposals = await Send(host, checker, App03 + "/commercial-b");
            Require(proposals.Status == 200, "Missing checker proposals.");
            string hash = proposals.Body.GetProperty("proposals").EnumerateArray()
                .Single(x => x.GetProperty("id").GetGuid() == plan).GetProperty("hash").GetString()!;
            await Applied(host, tenant, checker, "/commercial-b/approve",
                new App03CommercialApproveInput(Guid.NewGuid(), plan, hash, true));
            return new(tenant, actor, trip, customerId, select.Body.GetProperty("id").GetGuid(),
                warehouse, sku, vehicle,AOrder:aOrder,ALine:aLine,AConfirm:aConfirm,ARight:aRight);

            async Task<Guid> ACommand(string path,string signed,object input)
            {
                var result=await Send(host,signed,path,input);
                preparation.Add(new{Tenant=tenant,kind=path,request=input,response=result});
                Require(result.Status==200 && result.Body.GetProperty("status").GetString()=="APPLIED","W3D A preparation "+path);
                return result.Body.GetProperty("sourceId").GetGuid();
            }
        }

        async Task<Subject> Load(App03DevHost h, Subject s)
        {
            string sales = Sales(h, s.Tenant), wh = Warehouse(h, s.Tenant);
            Guid snapshot = await Applied(h, s.Tenant, sales, "/b-address/bind",
                new B01E3AddressInput(Guid.NewGuid(), s.Trip, s.Customer, s.Selection, null));
            Guid pending = await Applied(h, s.Tenant, sales, "/b-cash/proposals",
                new B01E3CashInput(Guid.NewGuid(), s.Trip, s.Customer, s.Selection, snapshot, null, "VND", 40000m, true));
            await run.Verify(s.Tenant, app03Session: true);
            await using var db = new SqlConnection(run.Connection(s.Tenant));
            var identity = await Send(h, wh, App03 + "/session");
            Require(identity.Status == 200, "W3B warehouse session unavailable: " + s.Tenant);
            string warehouseActor = identity.Body.GetProperty("actorId").GetString()!;
            var assigned = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM dbo.C3TripWriter
                WHERE TenantId=@Tenant AND TripId=@Trip AND ActorId COLLATE Latin1_General_100_BIN2=@Actor
                """, new { s.Tenant, s.Trip, Actor = warehouseActor }, cancellationToken: ct));
            preparation.Add(new { s.Tenant, kind = "warehouse-writer", s.Trip, warehouseActor, assigned });
            Require(assigned == 1, "W3B warehouse actor is not assigned: " + s.Tenant);
            var grantId = Guid.NewGuid();
            var grant = await Send(h, wh, WarehouseApi + "/quota",
                new B01OwnerQuotaInput(grantId, s.Trip, s.Warehouse, s.Sku, 5));
            RecordPreparation("grant", grantId, grant);
            Require(grant.Status == 200 && grant.Body.GetProperty("status").GetString() == "APPLIED", "W3B grant failed: " + s.Tenant + " HTTP " + grant.Status);
            Guid quotaSource = grant.Body.GetProperty("sourceId").GetGuid();
            Guid right = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT r.Id FROM dbo.StockRight r
                JOIN dbo.BusinessSourceLine l ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind='B'
                """, new { s.Tenant, Source = quotaSource }, cancellationToken: ct));
            var openId = Guid.NewGuid();
            if(mixed)
            {
                var opening=await Send(h,wh,"/api/synthetic/app02c3/open-a-vehicle",
                    new C3OpenAVehicleInput(openId,s.Trip,s.ARight,true));
                RecordPreparation("open-a",openId,opening);
                Require(opening.Status==200 && opening.Body.GetProperty("outcomeCode").GetString()=="A_VEHICLE_OPENED","W3D A opening");
                Guid aLoadId=Guid.NewGuid();
                var aLoad=await Send(h,wh,"/api/synthetic/app02c3/load",
                    new C3LoadInput(aLoadId,s.Trip,[new(s.ARight,3,3)]));
                RecordPreparation("load-a",aLoadId,aLoad);
                Require(aLoad.Status==200 && aLoad.Body.GetProperty("status").GetString()=="APPLIED","W3D A load");
            }
            else
            {
                var opening = await Send(h, wh, WarehouseApi + "/open",
                    new B01BOpenVehicleInput(openId, s.Trip, right, true));
                RecordPreparation("open", openId, opening);
                Require(opening.Status == 200 && opening.Body.GetProperty("status").GetString() == "APPLIED", "W3B opening failed: " + s.Tenant + " HTTP " + opening.Status);
            }
            var loadId = Guid.NewGuid();
            var load = await Send(h, wh, WarehouseApi + "/load", new C3LoadInput(loadId, s.Trip, [new(right, 5, 4)]));
            RecordPreparation("load", loadId, load);
            Require(load.Status == 200 && load.Body.GetProperty("status").GetString() == "APPLIED", "W3B load failed: " + s.Tenant + " HTTP " + load.Status);
            Guid manifest = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT Id FROM dbo.TripManifestLine WHERE TenantId=@Tenant AND StockRightId=@Right
                """, new { s.Tenant, Right = right }, cancellationToken: ct));
            return s with { Snapshot = snapshot, Pending = pending, Right = right, Manifest = manifest };

            void RecordPreparation(string kind, Guid commandId, Reply reply)
            {
                string? ReadCode(string key) => reply.Body.ValueKind == JsonValueKind.Object
                    && reply.Body.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : null;
                preparation.Add(new { s.Tenant, kind, s.Trip, s.Warehouse, s.Sku, commandId,
                    httpStatus = reply.Status, status = ReadCode("status"), outcomeCode = ReadCode("outcomeCode"),
                    reasonCode = ReadCode("reasonCode"), sourceId = ReadCode("sourceId") });
            }
        }

        async Task<BrowserReceipt> Browser(App03DevHost host, Subject subject, string phase)
        {
            var processInfo = new ProcessStartInfo("node")
            {
                WorkingDirectory = Path.Combine(root, "web"), UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in new[] { "node_modules/@playwright/test/cli.js", "test",
                "--config", "playwright.b01e3-w3b.config.ts" })
                processInfo.ArgumentList.Add(arg);
            processInfo.Environment["APP02C1_WEB_URL"] = host.WebUrl;
            processInfo.Environment["APP02C1_RUN_ID"] = run.Id;
            processInfo.Environment["B01W3B_DIR"] = folder;
            processInfo.Environment["B01W3B_PHASE"] = phase;
            processInfo.Environment["B01W3B_TENANT"] = subject.Tenant;
            processInfo.Environment["B01W3B_TRIP"] = subject.Trip.ToString();
            processInfo.Environment["B01W3B_CUSTOMER"] = subject.Customer.ToString();
            processInfo.Environment["B01W3B_SELECTION"] = subject.Selection.ToString();
            processInfo.Environment["B01W3B_SNAPSHOT"] = subject.Snapshot.ToString();
            processInfo.Environment["B01W3B_SKU"] = subject.Sku.ToString();
            processInfo.Environment["B01W3B_MANIFEST"] = subject.Manifest.ToString();
            processInfo.Environment["B01W3B_TOKEN"] = Sales(host, subject.Tenant);
            processInfo.Environment["B01W3B_ACTOR"] = subject.Actor;
            using var process = Process.Start(processInfo) ?? throw new InvalidOperationException("W3B Chromium unavailable.");
            int disabled = 0;
            try
            {
                if (phase == "resume")
                {
                    // Real current-role revocation in the owned scratch only, while
                    // the original browser request is held before forwarding.
                    string ready = Path.Combine(folder, "revoke-ready-" + subject.Tenant);
                    while (!process.HasExited && !File.Exists(ready))
                        await Task.Delay(50, ct);
                    Require(File.Exists(ready), "W3B live revocation was not requested.");
                    await run.Verify(subject.Tenant, app03Session: true);
                    await using var authDb = new SqlConnection(run.Connection(subject.Tenant));
                    disabled = await authDb.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.App02ActorRoleGrant SET IsActive=0
                        WHERE TenantId=@Tenant AND ActorId=@Actor AND RoleCode='sales' AND IsActive=1
                        """, new { subject.Tenant, subject.Actor }, cancellationToken: ct));
                    Require(disabled == 1, "W3B live Sales revocation did not change one grant.");
                    await File.WriteAllTextAsync(Path.Combine(folder, "revoke-done-" + subject.Tenant), "REVOKED", ct);
                }
                await process.WaitForExitAsync(ct);
                Require(process.ExitCode == 0, "W3B Chromium failed " + phase + "/" + subject.Tenant);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
                if (disabled == 1)
                {
                    using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await using var authDb = new SqlConnection(run.Connection(subject.Tenant));
                    int restored = await authDb.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.App02ActorRoleGrant SET IsActive=1
                        WHERE TenantId=@Tenant AND ActorId=@Actor AND RoleCode='sales' AND IsActive=0
                        """, new { subject.Tenant, subject.Actor }, cancellationToken: restore.Token));
                    revocations.Add(new { subject.Tenant, subject.Actor, disabled, restored });
                    Require(restored == 1, "W3B live Sales grant was not restored.");
                }
            }
            var browser = JsonSerializer.Deserialize<BrowserReceipt>(await File.ReadAllTextAsync(
                Path.Combine(folder, phase + "-" + subject.Tenant + ".json"), ct), Json)
                ?? throw new InvalidOperationException("W3B browser receipt missing.");
            Require(browser.Status == "PASS" && browser.RunId == run.Id
                && browser.Tenant == subject.Tenant && browser.Trip == subject.Trip
                && browser.Customer == subject.Customer && browser.Selection == subject.Selection
                && browser.Sku == subject.Sku && browser.Manifest == subject.Manifest && browser.Snapshot == subject.Snapshot
                && !string.IsNullOrWhiteSpace(browser.CommandId) && browser.SourceId != Guid.Empty
                && browser.Posts == (phase == "sell" ? 2 : 0) && browser.Lookups == (phase == "sell" ? 1 : 2)
                && browser.RevokedStatus == (phase == "sell" ? 0 : 403),
                "W3B browser identity or request inventory mismatch.");
            return browser;
        }

        async Task<object> CheckSql(Subject subject, string phase)
        {
            await run.Verify(subject.Tenant, app03Session: true);
            await using var db = new SqlConnection(run.Connection(subject.Tenant));
            var values = await db.QuerySingleAsync<W3AOracle>(new CommandDefinition("""
                SELECT
                    (SELECT COALESCE(SUM(BaseQuantity),0) FROM dbo.SaleDelivery
                        WHERE TenantId=@Tenant AND TripId=@Trip AND RightKind='B') AS Sold,
                    (SELECT COALESCE(SUM(ReceivedAmount),0) FROM dbo.CashReceipt
                        WHERE TenantId=@Tenant AND TripId=@Trip) AS Collected,
                    (SELECT COALESCE(SUM(a.AppliedAmount),0) FROM dbo.ReceiptAllocation a
                        JOIN dbo.CashReceipt r ON r.TenantId=a.TenantId AND r.Id=a.CashReceiptId
                        WHERE r.TenantId=@Tenant AND r.TripId=@Trip) AS Applied,
                    (SELECT COALESCE(SUM(a.OutstandingAmount),0) FROM dbo.ReceivableOpenItem a
                        JOIN dbo.SaleDelivery d ON d.TenantId=a.TenantId AND d.Id=a.SaleDeliveryId
                        WHERE d.TenantId=@Tenant AND d.TripId=@Trip) AS Outstanding,
                    (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect e
                        JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='CUSTODY') AS Custody,
                    (SELECT COALESCE(SUM(i.BaseQuantity),0) FROM dbo.DeliveryStockIssue i
                        JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.SaleDeliveryId
                        WHERE d.TenantId=@Tenant AND d.TripId=@Trip) AS Issued,
                    (SELECT COALESCE(SUM(i.Quantity),0) FROM dbo.F03LotIssue i
                        JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId
                        JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.DeliveryId
                        WHERE d.TenantId=@Tenant AND d.TripId=@Trip AND l.Code='EARLY') AS Early,
                    (SELECT COALESCE(SUM(i.Quantity),0) FROM dbo.F03LotIssue i
                        JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId
                        JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.DeliveryId
                        WHERE d.TenantId=@Tenant AND d.TripId=@Trip AND l.Code='LATE') AS Late,
                    (SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WHERE TenantId=@Tenant
                        AND EvidenceRef LIKE 'B01E3-W3A-%' AND VerificationStatus='VERIFIED'
                        AND VerifiedBy=@Actor AND VerifiedAtUtc IS NOT NULL) AS Counted,
                    (SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WHERE TenantId=@Tenant
                        AND EvidenceRef=@Pending AND VerificationStatus='PENDING'
                        AND VerifiedBy IS NULL AND VerifiedAtUtc IS NULL) AS Pending,
                    (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect e
                        JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='FUND') AS Fund,
                    (SELECT COUNT(*) FROM dbo.LedgerEffect e
                        JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='FUND') AS FundEffects,
                    (SELECT COUNT(*) FROM dbo.CashHandoverAcceptance
                        WHERE TenantId=@Tenant AND TripId=@Trip) AS CashierAcceptances,
                    (SELECT COALESCE(SUM(r.ConsumedBaseQuantity),0) FROM dbo.StockRight r
                        WHERE r.TenantId=@Tenant AND r.Id=@Right AND r.RightKind='B') AS QuotaConsumed,
                    (SELECT COALESCE(SUM(-e.QuantityDelta),0) FROM dbo.LedgerEffect e
                        JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='RIGHT_B_CONSUMED') AS LedgerQuotaConsumed,
                    (SELECT COALESCE(SUM(e.AmountDelta),0) FROM dbo.LedgerEffect e
                        JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='COGS') AS LedgerCogs
                """, new { Tenant = subject.Tenant, Trip = subject.Trip, Actor = subject.Actor, Right = subject.Right,
                    Pending = App02c1Service.B01E3CashRef(subject.Pending) }, cancellationToken: ct));
            var stock = await db.QuerySingleAsync<(decimal Quantity,decimal Value)>(new CommandDefinition("""
                SELECT OnHandBaseQuantity AS Quantity,OnHandCostAmount AS Value
                FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku
                """, new { Tenant = subject.Tenant, Vehicle = subject.Vehicle, Sku = subject.Sku }, cancellationToken: ct));
            var rows = (await db.QueryAsync<W3ACommittedRow>(new CommandDefinition("""
                SELECT s.Id AS SourceId,c.ProducerId,c.CommandId,c.ActorId,c.Status AS CommandStatus,c.OutcomeCode,
                    e.EvidenceRef,e.VerifiedBy,e.VerificationStatus,e.VerifiedAmount,
                    r.ReceivedAmount,r.AppliedAmount,d.PayableAmount,d.BaseQuantity,d.CostAmount,
                    d.TripId,d.CustomerId,d.ShipToSnapshotId
                FROM dbo.SaleDelivery d
                JOIN dbo.BusinessSource s ON s.TenantId=d.TenantId AND s.Id=d.BusinessSourceId
                JOIN dbo.BusinessCommand c ON c.TenantId=s.TenantId AND c.Id=s.BusinessCommandId
                JOIN dbo.CashReceipt r ON r.TenantId=d.TenantId AND r.SaleDeliveryId=d.Id
                JOIN dbo.VerifiedCashEvidence e ON e.TenantId=r.TenantId
                    AND e.EvidenceRef=r.VerificationEvidenceRef
                WHERE d.TenantId=@Tenant AND d.TripId=@Trip AND d.RightKind='B'
                ORDER BY c.CommandId
                """, new { Tenant = subject.Tenant, Trip = subject.Trip }, cancellationToken: ct))).ToArray();

            return new { subject.Tenant, phase, subject.Trip, subject.Right, values,
                stock = new { stock.Quantity, stock.Value }, rows };
        }
    }
    private static string Sales(App03DevHost h, string tenant) =>
        tenant == "tenant-a" ? h.SourceToken : h.PeerToken;
    // App03DayBootstrap assigns tenant-b C3TripWriter to the peer Sales
    // actor, whose existing credential carries both roles. Do not broaden
    // assignments or substitute that credential in warehouse-only denials.
    private static string Warehouse(App03DevHost h, string tenant) =>
        tenant == "tenant-a" ? h.ReceiverToken : h.PeerToken;
    private static string WarehouseOnly(App03DevHost h, string tenant) =>
        tenant == "tenant-a" ? h.ReceiverToken :
            h.PeerReceiverToken ?? throw new InvalidOperationException("Tenant-b warehouse-only credential missing.");
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
