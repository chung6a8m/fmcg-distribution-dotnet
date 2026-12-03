using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using FmcgDms.Api.Persistence;
using FmcgDms.Api.Tenancy;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    // Actual loopback Kestrel and TCP reset after upstream HTTP 200, then
    // stop the OS process and resume the same two owned databases with a
    // different PID. Three B operations use a non-deployable test host;
    // D3 and all outcome lookups use the actual application route mappings.
    // No claim of Owner launcher, browser, physical laptop or public B write.
    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public async Task B01B_lost_tcp_ack_and_os_process_resume(string tenant)
    {
        await using var scratch = new SqlScratchFixture();
        await scratch.InitializeAsync();
        string directory = Path.Combine(Path.GetTempPath(), scratch.Nonce);
        Directory.CreateDirectory(directory);
        string clock = Path.GetFullPath(Path.Combine(directory, "clock.utc"));
        string peer = tenant == "tenant-a" ? "tenant-b" : "tenant-a";
        string cs = tenant == "tenant-a" ? scratch.TenantAConnectionString : scratch.TenantBConnectionString;
        string peerCs = tenant == "tenant-a" ? scratch.TenantBConnectionString : scratch.TenantAConnectionString;
        string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var comparisons = new List<Comparison>();
        var steps = new List<object>();
        string? peerBefore = null, peerAfter = null;
        Guid warehouse = Guid.Empty, sku = Guid.Empty, trip = Guid.Empty, vehicle = Guid.Empty;
        App01e4ApiProcess? host = null;
        bool completed = false;
        string phase = "setup";
        try
        {
            Assert.True(OperatingSystem.IsWindows());
            Assert.Equal(@"(localdb)\MSSQLLocalDB", scratch.SqlServer, ignoreCase: true);
            await File.WriteAllTextAsync(clock, ClockStart, ct);
            foreach (var (id, dbCs) in new[] { (tenant, cs), (peer, peerCs) })
            {
                await using var owned = new SqlConnection(dbCs);
                await owned.ExecuteAsync(new CommandDefinition("""
                    CREATE TABLE dbo.LocalDemoOwner(RunId char(32) NOT NULL PRIMARY KEY);
                    INSERT dbo.LocalDemoOwner VALUES(@Nonce);
                    """, new { scratch.Nonce }, cancellationToken: ct));
                ScratchMigrator.MigrateApp03A1(dbCs, id, scratch.Nonce, field: true, settlement: true,
                    finance: true, closeReadiness: true, tripClosure: true, successor: true);
                await owned.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy) VALUES
                        (@Tenant,@WarehouseActor,'warehouse',1,'B01B-recovery-fixture'),
                        (@Tenant,@SalesActor,'sales',1,'B01B-recovery-fixture'),
                        (@Tenant,@CashierActor,'cashier',1,'B01B-recovery-fixture');
                    """, new { Tenant = id, WarehouseActor, SalesActor, CashierActor }, cancellationToken: ct));
            }

            var cfg = Configuration(scratch, clock);
            var connections = new TenantConnections(cfg, new TestEnvironment());
            var commands = new App01a2CommandService(connections);
            var c1 = new App02c1Service(connections);
            var wh = Principal(tenant, WarehouseActor, "warehouse");
            var sales = Principal(tenant, SalesActor, "sales");
            var checker = Principal(tenant, Checker, App03CommercialRules.CheckerRole);
            await using var db = new SqlConnection(cs);
            await db.OpenAsync(ct);
            (warehouse, sku) = await NewPair(wh, sales, c1);
            var (peerWarehouse, peerSku) = await NewPair(Principal(peer, WarehouseActor, "warehouse"),
                Principal(peer, SalesActor, "sales"), c1);
            Assert.NotEqual(warehouse, peerWarehouse);
            Assert.NotEqual(sku, peerSku);
            (trip, vehicle) = await PrepareTrip(db, tenant, "B01B-RECOVERY", new DateTime(2026, 11, 23));
            foreach (var (id, dbCs) in new[] { (tenant, cs), (peer, peerCs) })
            {
                await using var owned = new SqlConnection(dbCs);
                await owned.ExecuteAsync(new CommandDefinition("""
                    CREATE TABLE dbo.LocalApp03Bootstrap(Slot int PRIMARY KEY CHECK(Slot=1), Version varchar(40) NOT NULL);
                    INSERT dbo.LocalApp03Bootstrap VALUES(1,@DayVersion);
                    CREATE TABLE dbo.LocalApp05Bootstrap(Slot int PRIMARY KEY CHECK(Slot=1), Version varchar(40) NOT NULL);
                    INSERT dbo.LocalApp05Bootstrap VALUES(1,@CloseVersion);
                    CREATE TABLE dbo.LocalApp05TripBootstrap(TripId uniqueidentifier PRIMARY KEY REFERENCES dbo.Trip(Id));
                    INSERT dbo.LocalApp05TripBootstrap SELECT Id FROM dbo.Trip WHERE TenantId=@Tenant AND BusinessDate IS NOT NULL;
                    """, new { Tenant = id, DayVersion = App03A1Profile.DayBootstrapVersion,
                        CloseVersion = App03A1Profile.CloseReadinessBootstrapVersion }, cancellationToken: ct));
            }

            Guid customer = Applied(await c1.SaveCustomer(sales, new(Guid.NewGuid(), null, null, "B01B-REC-C", "Recovery customer"), ct));
            var from = DateTimeOffset.Parse(ClockStart);
            Guid proposal = Applied(await c1.ProposeCommercial(sales, new(Guid.NewGuid(), customer, 0, from,
                from.AddDays(7), "EXCLUSIVE", "0", 7, "1000000", [new(sku, "20000", "0")], true), ct));
            string hash = (await c1.CommercialCatalog(checker, ct)).Proposals.Single(x => x.Id == proposal).Hash;
            Applied(await c1.ApproveCommercial(checker, new(Guid.NewGuid(), proposal, hash, true), ct));
            Guid selection = Applied(await c1.SelectAddress(sales, new(Guid.NewGuid(), customer, null, null, null,
                new C1Address("VN", "HN", "DEV", "01 B01B recovery", "Receiver")), ct));
            Guid order = Applied(await commands.DraftC2(sales, new(Guid.NewGuid(), customer, trip, selection, [new(sku, 3)]), ct));
            Guid confirm = Applied(await commands.ConfirmC2(sales, new(Guid.NewGuid(), order), ct));
            Guid line = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM dbo.AOrderLine WHERE TenantId=@Tenant AND AOrderId=@Order",
                new { Tenant = tenant, Order = order }, cancellationToken: ct));
            Guid aSource = Applied(await commands.ReserveC2(wh, new(Guid.NewGuid(), order, line, warehouse, 3, confirm), ct));
            steps.Add(new { stage = "fixture", aSource, order, confirm, line, peerWarehouse, peerSku });

            // On the normal application host these endpoints do not exist,
            // even with a fully migrated synthetic workspace. This is a
            // separate TestServer route-boundary probe, not the TCP evidence.
            cfg["App03:B01BVerifier"] = "false";
            cfg["App02D4:Nonce"] = scratch.Nonce;
            cfg["App02D4:PartnerKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            cfg["App02D4:Origin"] = "http://127.0.0.1:51889";
            cfg["urls"] = "http://127.0.0.1:51889";
            using (var baseFactory = scratch.CreateFactory())
            using (var factory = baseFactory.WithWebHostBuilder(b =>
                b.ConfigureAppConfiguration((_, c) => c.AddConfiguration(cfg))))
            using (var normal = SqlScratchFixture.WithTenant(factory.CreateClient(), tenant, WarehouseActor, ["warehouse"]))
            {
                foreach (string path in new[] { "/__b01b-verifier/quota", "/__b01b-verifier/open", "/__b01b-verifier/load" })
                {
                    using var response = await normal.PostAsJsonAsync(path, new { }, ct);
                    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                    steps.Add(new { stage = "normal-api-boundary", path, status = (int)response.StatusCode });
                }
                using var responseRead = await normal.GetAsync($"/api/synthetic/app02c3/b-readiness?warehouseId={warehouse}&tripId={trip}", ct);
                Assert.Equal(HttpStatusCode.OK, responseRead.StatusCode);
                var read = await responseRead.Content.ReadFromJsonAsync<App03BReadinessCatalog>(ct);
                Assert.NotNull(read);
                Assert.False(read.BWriteEnabled);
                steps.Add(new { stage = "normal-api-readiness", read.BWriteEnabled });
            }

            var mainIdentity = await RecoveryDbIdentity(cs);
            var peerIdentity = await RecoveryDbIdentity(peerCs);
            Assert.Equal(scratch.Nonce, mainIdentity.Nonce);
            Assert.Equal(scratch.Nonce, peerIdentity.Nonce);
            Assert.Equal(scratch.Nonce, mainIdentity.Owner);
            Assert.Equal(scratch.Nonce, peerIdentity.Owner);
            Assert.Equal(tenant, mainIdentity.Tenant);
            Assert.Equal(peer, peerIdentity.Tenant);
            Assert.NotEqual(mainIdentity.DatabaseId, peerIdentity.DatabaseId);
            peerBefore = await RecoveryDigest(peerCs);
            string clockHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(clock, ct)));
            steps.Add(new { stage = "database-baseline", mainIdentity, peerIdentity, clockHash });

            await Check("A-held", [10,120000,null,null,10,3,7,3,0,0,0,0,0,0,0,0,0,0,0,0]);
            phase = "initial-start";
            host = await StartB01BProcess(scratch, key, ct);
            steps.Add(new { stage = "initial-start", process = host.SnapshotState() });
            string c2 = "C2-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(WarehouseActor)));
            var quota = NewQuota(trip, warehouse, sku, 5);
            var quotaAudit = await Recover("quota", "/__b01b-verifier/quota",
                $"/api/synthetic/app02d1/trips/{trip}/grants/{quota.CommandId}", quota, quota with { BaseQuantity = 4 },
                "D1-" + c2, quota.CommandId, "B_QUOTA_GRANTED", sourceExpected: true,
                [10,120000,null,null,10,8,2,3,5,1,4,0,0,0,0,0,0,0,0,0], HttpStatusCode.NotFound);
            Guid quotaSource = Assert.IsType<Guid>(quotaAudit.SourceId);
            Guid right = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT r.Id FROM dbo.StockRight r JOIN dbo.BusinessSourceLine l
                    ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind='B'
                """, new { Tenant = tenant, Source = quotaSource }, cancellationToken: ct));
            var opening = new B01BOpenVehicleInput(Guid.NewGuid(), trip, right, true);
            await Recover("opening", "/__b01b-verifier/open",
                $"/api/synthetic/app02d1/trips/{trip}/commands/{opening.CommandId}", opening, opening with { Confirmed = false },
                c2, opening.CommandId.ToString("N"), "B_VEHICLE_OPENED", sourceExpected: false,
                [10,120000,0,0,10,8,2,3,5,1,4,0,0,0,0,0,0,0,0,0], HttpStatusCode.Forbidden);
            var load = new C3LoadInput(Guid.NewGuid(), trip, [new(right, 5, 4)]);
            var loadAudit = await Recover("load", "/__b01b-verifier/load",
                $"/api/synthetic/app02d1/trips/{trip}/commands/{load.CommandId}", load, load with { Lines = [new(right, 5, 3)] },
                c2, load.CommandId.ToString("N"), "MANIFEST_LOADED", sourceExpected: true,
                [6,72000,4,48000,6,4,2,3,5,1,4,1,3,0,0,0,0,0,0,0], HttpStatusCode.Forbidden);
            var unload = NewUnload(trip);
            var exitAudit = await Recover("unload", "/api/synthetic/app02d3/unload",
                $"/api/synthetic/app02d3/trips/{trip}/commands/{unload.ProducerId}/{unload.CommandId}", unload,
                unload with { SourceNumber = "B01B-CONFLICT-" + Guid.NewGuid().ToString("N") },
                unload.ProducerId, unload.CommandId, "TRIP_REMAINDER_UNLOADED", sourceExpected: true,
                [10,120000,0,0,10,3,7,3,5,1,4,1,3,1,3,5,1,0,0,0], HttpStatusCode.Forbidden);
            Assert.NotEqual(loadAudit.SourceId, exitAudit.SourceId);
            var activeHost = host ?? throw new InvalidOperationException("Resume process missing.");
            using (var owner = RecoveryClient(activeHost.BaseAddress, tenant, WarehouseActor, "warehouse", key))
            {
                using var response = await owner.GetAsync($"/api/synthetic/app02d3/trips/{trip}", ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var report = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                steps.Add(new { stage = "resumed-d3-report", report, quotaSource, right, loadAudit.SourceId, unloadSource = exitAudit.SourceId });
                Assert.Equal(3m, ReadNumber(report.GetProperty("aHold")));
                Assert.Equal(0m, ReadNumber(report.GetProperty("bQuota")));
                Assert.Equal(0m, ReadNumber(report.GetProperty("tripQty")));
            }
            peerAfter = await RecoveryDigest(peerCs);
            Assert.Equal(peerBefore, peerAfter);
            phase = "final-stop";
            await activeHost.DisposeAsync();
            Assert.True(activeHost.SnapshotState().Exited);
            steps.Add(new { stage = "final-stop", process = activeHost.SnapshotState() });
            host = null;
            completed = true;

            async Task<RecoveryAudit> Recover<T>(string stage, string path, string lookupPath, T original, T conflict,
                string producer, string commandId, string outcomeCode, bool sourceExpected, decimal?[] expected,
                HttpStatusCode hiddenLookup)
            {
                phase = stage + "-before";
                var first = host ?? throw new InvalidOperationException("Recovery host missing.");
                using (var owner = RecoveryClient(first.BaseAddress, tenant, WarehouseActor, "warehouse", key))
                    await ExpectGet(owner, lookupPath, HttpStatusCode.NotFound, stage + "-unknown-before");
                var previous = await ReadCommand(producer, commandId, stage);
                Add(stage + "-before", "commandCount", 0, previous?.CommandCount ?? 0);
                string before = await RecoveryDigest(cs);
                string transport;
                string callerError;
                phase = stage + "-drop";
                await using (var proxy = new App01e4TcpAckDrop())
                using (var lost = RecoveryClient(proxy.BaseAddress, tenant, WarehouseActor, "warehouse", key))
                using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));
                    Task<string> reset = proxy.DropOneAsync(first.Port, deadline.Token);
                    try
                    {
                        var error = await Assert.ThrowsAsync<HttpRequestException>(async () =>
                        {
                            using var response = await lost.PostAsJsonAsync(path, original, deadline.Token);
                        });
                        callerError = error.GetType().Name;
                        transport = await reset;
                    }
                    finally
                    {
                        // Never leave an in-flight fault proxy task or retry a write.
                        deadline.Cancel();
                        try { await reset; }
                        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                    }
                }
                Assert.StartsWith("HTTP/1.1 200", transport);
                phase = stage + "-committed";
                var audit = await ReadCommand(producer, commandId, stage);
                Assert.NotNull(audit);
                Assert.Equal("APPLIED", audit.Status);
                Assert.Equal(outcomeCode, audit.OutcomeCode);
                Assert.Null(audit.ReasonCode);
                Assert.Equal(sourceExpected, audit.SourceId.HasValue);
                Assert.Matches("^[0-9A-F]{64}$", audit.PayloadHash);
                Assert.True(audit.HashVersion > 0);
                Add(stage + "-committed", "commandCount", 1, audit.CommandCount);
                Add(stage + "-committed", "sourceCount", sourceExpected ? 1 : 0, audit.SourceCount);
                Add(stage + "-committed", "scopeCount", 1, audit.ScopeCount);
                await Check(stage + "-committed", expected);
                string committed = await RecoveryDigest(cs);
                Assert.NotEqual(before, committed);
                var firstRunning = first.SnapshotState();
                Assert.False(firstRunning.Exited);
                steps.Add(new { stage = stage + "-lost-ack", path, original, producer, commandId,
                    transport, callerError, forwardedResponseBytes = 0, beforeDigest = before,
                    committedDigest = committed, audit, process = firstRunning });

                phase = stage + "-stop";
                await first.DisposeAsync();
                var stopped = first.SnapshotState();
                Assert.True(stopped.Exited);
                Assert.NotNull(stopped.StoppedUtc);
                host = null;
                var stoppedAudit = await ReadCommand(producer, commandId, stage);
                string stoppedDigest = await RecoveryDigest(cs);
                Assert.Equal(audit, stoppedAudit);
                Assert.Equal(committed, stoppedDigest);
                await Check(stage + "-stopped", expected);
                steps.Add(new { stage = stage + "-stopped", process = stopped, audit = stoppedAudit, committedDigest = committed, stoppedDigest });

                phase = stage + "-resume";
                var resumed = await StartB01BProcess(scratch, key, ct);
                host = resumed;
                var running = resumed.SnapshotState();
                Assert.NotEqual(stopped.Pid, running.Pid);
                Assert.True(running.StartedUtc >= stopped.StoppedUtc!.Value);
                Assert.False(running.Exited);
                var resumedMain = await RecoveryDbIdentity(cs);
                var resumedPeer = await RecoveryDbIdentity(peerCs);
                string resumedClockHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(clock, ct)));
                string resumedDigest = await RecoveryDigest(cs);
                var resumedAudit = await ReadCommand(producer, commandId, stage);
                Assert.Equal(mainIdentity, resumedMain);
                Assert.Equal(peerIdentity, resumedPeer);
                Assert.Equal(clockHash, resumedClockHash);
                Assert.Equal(committed, resumedDigest);
                Assert.Equal(audit, resumedAudit);
                await Check(stage + "-resumed", expected);
                using var restoredOwner = RecoveryClient(resumed.BaseAddress, tenant, WarehouseActor, "warehouse", key);
                var session = await ExpectGet(restoredOwner, "/api/synthetic/app02d3/session", HttpStatusCode.OK, stage + "-signed-session");
                Assert.Equal(tenant, session.GetProperty("tenantId").GetString());
                Assert.Equal(WarehouseActor, session.GetProperty("actorId").GetString());
                Assert.Equal(scratch.Nonce, session.GetProperty("sessionId").GetString());
                Assert.Equal("warehouse", Assert.Single(session.GetProperty("roles").EnumerateArray()).GetString());
                var recovered = await ExpectGet(restoredOwner, lookupPath, HttpStatusCode.OK, stage + "-lookup");
                AssertOutcome(recovered, audit, replayed: true);
                steps.Add(new { stage = stage + "-resumed", process = running, previousProcess = stopped,
                    mainIdentity = resumedMain, peerIdentity = resumedPeer, clockHash = resumedClockHash,
                    session, recovered, audit = resumedAudit, committedDigest = committed, resumedDigest });

                phase = stage + "-authorization";
                using (var otherTenant = RecoveryClient(resumed.BaseAddress, peer, WarehouseActor, "warehouse", key))
                {
                    await ExpectGet(otherTenant, lookupPath, hiddenLookup, stage + "-cross-tenant-lookup");
                    await ExpectPost(otherTenant, path, original, HttpStatusCode.Forbidden, stage + "-cross-tenant-write");
                }
                using (var wrongRole = RecoveryClient(resumed.BaseAddress, tenant, SalesActor, "sales", key))
                    await ExpectPost(wrongRole, path, original, HttpStatusCode.Forbidden, stage + "-wrong-role");
                using (var unsigned = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                    { BaseAddress = resumed.BaseAddress, Timeout = TimeSpan.FromSeconds(30) })
                    await ExpectPost(unsigned, path, original, HttpStatusCode.Unauthorized, stage + "-unsigned");
                Assert.Equal(1, await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.App02ActorRoleGrant SET IsActive=0
                    WHERE TenantId=@Tenant AND ActorId=@WarehouseActor AND RoleCode='warehouse' AND IsActive=1
                    """, new { Tenant = tenant, WarehouseActor }, cancellationToken: ct)));
                try
                {
                    await ExpectGet(restoredOwner, lookupPath, hiddenLookup, stage + "-revoked-lookup");
                    await ExpectPost(restoredOwner, path, original, HttpStatusCode.Forbidden, stage + "-revoked-replay");
                }
                finally
                {
                    Assert.Equal(1, await db.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.App02ActorRoleGrant SET IsActive=1
                        WHERE TenantId=@Tenant AND ActorId=@WarehouseActor AND RoleCode='warehouse' AND IsActive=0
                        """, new { Tenant = tenant, WarehouseActor }, cancellationToken: CancellationToken.None)));
                }

                phase = stage + "-replay";
                var replay = await ExpectPost(restoredOwner, path, original, HttpStatusCode.OK, stage + "-replay");
                AssertOutcome(replay, audit, replayed: true);
                string replayDigest = await RecoveryDigest(cs);
                Assert.Equal(committed, replayDigest);
                var changed = await ExpectPost(restoredOwner, path, conflict, HttpStatusCode.Conflict, stage + "-conflict");
                Assert.Equal("CONFLICT", changed.GetProperty("status").GetString());
                Assert.Equal("IDEMPOTENCY_PAYLOAD_MISMATCH", changed.GetProperty("reasonCode").GetString());
                string after = await RecoveryDigest(cs);
                Assert.Equal(committed, after);
                var finalAudit = await ReadCommand(producer, commandId, stage);
                Assert.Equal(audit, finalAudit);
                await Check(stage + "-after-recovery", expected);
                string peerDigest = await RecoveryDigest(peerCs);
                Assert.Equal(peerBefore, peerDigest);
                steps.Add(new { stage = stage + "-recovery-verified", original, conflict, recovered, replay, changed,
                    audit = finalAudit, committedDigest = committed, replayDigest, afterDigest = after, peerDigest });
                return audit;
            }

            async Task<RecoveryAudit?> ReadCommand(string producer, string commandId, string stage) =>
                await db.QuerySingleOrDefaultAsync<RecoveryAudit>(new CommandDefinition("""
                    SELECT c.Id,c.Status,c.OutcomeCode,c.ReasonCode,
                        CONVERT(varchar(64),c.PayloadHash,2) AS PayloadHash,CONVERT(int,c.PayloadHashVersion) AS HashVersion,
                        COUNT(*) OVER() AS CommandCount,
                        (SELECT s.Id FROM dbo.BusinessSource s WHERE s.TenantId=c.TenantId AND s.BusinessCommandId=c.Id) AS SourceId,
                        (SELECT COUNT(*) FROM dbo.BusinessSource s WHERE s.TenantId=c.TenantId AND s.BusinessCommandId=c.Id) AS SourceCount,
                        CASE WHEN @Stage='unload' THEN
                            (SELECT COUNT(*) FROM dbo.D3CommandScope s WHERE s.TenantId=c.TenantId AND s.CommandRowId=c.Id
                                AND s.RoleCode='warehouse' AND s.TripId=@Trip)
                        WHEN @Stage='quota' THEN
                            (SELECT COUNT(*) FROM dbo.C2CommandScope s WHERE s.TenantId=c.TenantId AND s.CommandRowId=c.Id
                                AND s.RoleCode='warehouse' AND s.D1GrantTripId=@Trip)
                        ELSE
                            (SELECT COUNT(*) FROM dbo.C2CommandScope s WHERE s.TenantId=c.TenantId AND s.CommandRowId=c.Id
                                AND s.RoleCode='warehouse' AND s.LoadTripId=@Trip AND s.IsD1Load=1)
                        END AS ScopeCount
                    FROM dbo.BusinessCommand c WHERE c.TenantId=@Tenant AND c.ActorId=@Actor
                        AND c.ProducerId=@Producer AND c.CommandId=@Command
                    """, new { Tenant = tenant, Actor = WarehouseActor, Producer = producer, Command = commandId,
                        Stage = stage, Trip = trip }, cancellationToken: ct));

            async Task<JsonElement> ExpectGet(HttpClient client, string path, HttpStatusCode expected, string stage)
            {
                using var response = await client.GetAsync(path, ct);
                Assert.Equal(expected, response.StatusCode);
                JsonElement result = expected == HttpStatusCode.OK
                    ? await response.Content.ReadFromJsonAsync<JsonElement>(ct) : JsonSerializer.SerializeToElement<object?>(null);
                steps.Add(new { stage, path, expectedStatus = (int)expected, actualStatus = (int)response.StatusCode, result });
                return result;
            }

            async Task<JsonElement> ExpectPost<T>(HttpClient client, string path, T input, HttpStatusCode expected, string stage)
            {
                using var response = await client.PostAsJsonAsync(path, input, ct);
                Assert.Equal(expected, response.StatusCode);
                JsonElement result = expected is HttpStatusCode.OK or HttpStatusCode.Conflict
                    ? await response.Content.ReadFromJsonAsync<JsonElement>(ct) : JsonSerializer.SerializeToElement<object?>(null);
                steps.Add(new { stage, path, input, expectedStatus = (int)expected, actualStatus = (int)response.StatusCode, result });
                return result;
            }

            async Task Check(string stage, decimal?[] expected)
            {
                Assert.Equal(Columns.Length, expected.Length);
                decimal?[] actual = await ReadOracle(cs, tenant, warehouse, sku, trip, vehicle);
                for (int i = 0; i < Columns.Length; i++) Add(stage, Columns[i], expected[i], actual[i]);
            }

            void Add(string stage, string metric, decimal? expected, decimal? actual)
            {
                comparisons.Add(new(stage, metric, expected, actual,
                    expected.HasValue && actual.HasValue ? actual.Value - expected.Value : null));
                Assert.Equal(expected, actual);
            }
        }
        catch
        {
            if (host is not null)
            {
                try
                {
                    await host.CaptureFailureAsync($"b01b-{tenant}-recovery-process", phase, CancellationToken.None);
                }
                catch (Exception capture)
                {
                    steps.Add(new { stage = "diagnostic-capture-failed", type = capture.GetType().Name });
                }
            }
            throw;
        }
        finally
        {
            try
            {
                if (host is not null)
                {
                    await host.DisposeAsync();
                    steps.Add(new { stage = "cleanup-stop", process = host.SnapshotState() });
                }
            }
            finally
            {
                await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory, $"b01b-{tenant}-tcp-recovery",
                    new
                    {
                        schema = "DEV_B01B_TCP_RECOVERY_SQL_V1", scope = "TEST_ONLY_KESTREL_TCP_OS_PROCESS_RESUME",
                        tenant, peer, fixtureNonce = scratch.Nonce, sourceHeadSha = FailureDiagnostics.Sha(
                            Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                        workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                        runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                        attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                        warehouse, sku, trip, vehicle, peerBefore, peerAfter, completed, phase, comparisons, steps
                    }, CancellationToken.None);
                File.Delete(clock);
                Directory.Delete(directory);
            }
        }
    }

    private sealed record RecoveryAudit(Guid Id, string Status, string OutcomeCode, string? ReasonCode,
        string PayloadHash, int HashVersion, int CommandCount, Guid? SourceId, int SourceCount, int ScopeCount);
    private sealed record RecoveryDb(string Name, int DatabaseId, DateTime CreatedAt, string Nonce,
        string Owner, string Tenant, string Versions);

    private async Task<RecoveryDb> RecoveryDbIdentity(string cs)
    {
        await using var db = new SqlConnection(cs);
        return await db.QuerySingleAsync<RecoveryDb>(new CommandDefinition("""
            SELECT DB_NAME() AS Name,CONVERT(int,DB_ID()) AS DatabaseId,d.create_date AS CreatedAt,
                (SELECT Nonce FROM dbo.App00ScratchMarker) AS Nonce,
                (SELECT RunId FROM dbo.LocalDemoOwner) AS Owner,
                (SELECT TenantId FROM dbo.AppTenantBinding WHERE Slot=1) AS Tenant,
                (SELECT STRING_AGG(CONVERT(varchar(max),Version),',') WITHIN GROUP(ORDER BY Version) FROM dbo.VersionInfo) AS Versions
            FROM sys.databases d WHERE d.database_id=DB_ID()
            """, cancellationToken: ct));
    }

    private async Task<string> RecoveryDigest(string cs) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(await Digest(cs) + ":" + await DefensiveEffectDigest(cs))));

    private static decimal ReadNumber(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? decimal.Parse(value.GetString()!, System.Globalization.CultureInfo.InvariantCulture)
        : value.GetDecimal();

    private static void AssertOutcome(JsonElement response, RecoveryAudit audit, bool replayed)
    {
        Assert.Equal(audit.Status, response.GetProperty("status").GetString());
        Assert.Equal(audit.OutcomeCode, response.GetProperty("outcomeCode").GetString());
        Assert.Equal(replayed, response.GetProperty("replayed").GetBoolean());
        Assert.Equal(audit.ReasonCode, response.GetProperty("reasonCode").GetString());
        var source = response.GetProperty("sourceId");
        Assert.Equal(audit.SourceId, source.ValueKind == JsonValueKind.Null ? (Guid?)null : source.GetGuid());
    }

    private static HttpClient RecoveryClient(Uri address, string tenant, string actor, string role, string key)
    {
        // Fresh signed identity for each client/process, same actor and tenant.
        // Per-fixture secret is never included in evidence or a command line.
        static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string header = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        string body = B64(JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = "fmcg-synthetic-app00", aud = "fmcg-synthetic-app00", sub = actor,
            actor_id = actor, producer_id = actor, tenant_id = tenant, synthetic_role = new[] { role },
            iat = now, nbf = now - 1, exp = now + 900
        }));
        string data = header + "." + body;
        string signature = B64(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.ASCII.GetBytes(data)));
        var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            BaseAddress = address, Timeout = TimeSpan.FromSeconds(30),
            DefaultRequestVersion = HttpVersion.Version11, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", data + "." + signature);
        client.DefaultRequestHeaders.ConnectionClose = true;
        return client;
    }

    private static async Task<App01e4ApiProcess> StartB01BProcess(SqlScratchFixture scratch, string key, CancellationToken ct,
        bool b01d = false, bool browser = false, bool b01e = false)
    {
        if (b01e && (!b01d || browser)) throw new ArgumentException("B01E requires explicit isolated HTTP mode.");
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "FmcgDms.slnx")))
            root = Directory.GetParent(root)?.FullName;
        if (root is null) throw new InvalidOperationException("Cannot locate solution root.");
        string project = Path.Combine(root, "tests", "FmcgDms.B01B.Verifier");
        string assembly = Path.Combine(project, "bin", "Release", "net10.0", "FmcgDms.B01B.Verifier.dll");
        if (!File.Exists(assembly)) throw new FileNotFoundException("B01B verifier requires the pre-built Release test host.", assembly);
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = project, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add(assembly);
        start.ArgumentList.Add(scratch.Nonce);
        start.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (b01d) start.ArgumentList.Add(b01e ? "b01e" : "b01d");
        start.Environment["B01D_VERIFIER_BROWSER"] = browser ? "1" : "0";
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "IntegrationTest";
        start.Environment["DOTNET_ENVIRONMENT"] = "IntegrationTest";
        start.Environment["ASPNETCORE_PREVENTHOSTINGSTARTUP"] = "true";
        start.Environment["ASPNETCORE_HOSTINGSTARTUPASSEMBLIES"] = "";
        start.Environment["B01B_VERIFIER_KEY"] = key;
        start.Environment["DOTNET_NOLOGO"] = "1";
        var host = App01e4ApiProcess.Launch(start, port, workerEnabled: false, AppContext.BaseDirectory);
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
            { BaseAddress = host.BaseAddress, Timeout = TimeSpan.FromSeconds(3) };
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ready.CancelAfter(TimeSpan.FromSeconds(20));
            while (!ready.IsCancellationRequested)
            {
                if (host.SnapshotState().Exited) throw new InvalidOperationException("B01B verifier exited before readiness.");
                try
                {
                    using var response = await client.GetAsync("/health/live", ready.Token);
                    if (response.IsSuccessStatusCode)
                    {
                        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ready.Token);
                        if (b01d)
                            Assert.Equal(b01e ? "B01E_TEST_PROCESS_ONLY" : "B01D_TEST_PROCESS_ONLY", body.GetProperty("verifierScope").GetString());
                        else
                            Assert.Equal("B01B_TEST_PROCESS_ONLY", body.GetProperty("scope").GetString());
                        Assert.Equal(scratch.Nonce, body.GetProperty("nonce").GetString());
                        Assert.Equal(host.Pid, body.GetProperty("pid").GetInt32());
                        return host;
                    }
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!ready.IsCancellationRequested) { }
                await Task.Delay(150, ready.Token);
            }
            throw new TimeoutException("B01B verifier readiness timed out.");
        }
        catch
        {
            try { await host.CaptureFailureAsync("b01b-kestrel-readiness", "readiness", CancellationToken.None); }
            finally { await host.DisposeAsync(); }
            throw;
        }
    }
}
