using System.Net;
using System.Net.Http.Json;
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
    // Actual APP-05 authorization, follow-up, close, assign, reserve and transfer
    // endpoints on signed TestServer; B writes stay internal verifier services.
    // Only ownership, trip/actor assignments and DEV bootstrap markers are seeded.
    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public async Task B01B_successor_held_and_unheld_respect_single_warehouse_exit(string tenant)
    {
        const string opsActor = "b01b-successor-ops";
        const string assignee = "b01b-successor-assignee";
        const string root = "/api/synthetic/app05/trip-close/trips";
        await using var scratch = new SqlScratchFixture();
        await scratch.InitializeAsync();
        string directory = Path.Combine(Path.GetTempPath(), scratch.Nonce);
        Directory.CreateDirectory(directory);
        string clock = Path.Combine(directory, "clock.utc");
        string peer = tenant == "tenant-a" ? "tenant-b" : "tenant-a";
        string cs = tenant == "tenant-a" ? scratch.TenantAConnectionString : scratch.TenantBConnectionString;
        string peerCs = tenant == "tenant-a" ? scratch.TenantBConnectionString : scratch.TenantAConnectionString;
        var comparisons = new List<Comparison>();
        var steps = new List<object>();
        string? peerBefore = null, peerAfter = null;
        bool completed = false;
        Guid warehouse = Guid.Empty, sku = Guid.Empty, otherWarehouse = Guid.Empty, otherSku = Guid.Empty;
        Guid mixedTrip = Guid.Empty, mixedVehicle = Guid.Empty, pendingTrip = Guid.Empty;
        try
        {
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
                        (@Tenant,@WarehouseActor,'warehouse',1,'B01B-successor-fixture'),
                        (@Tenant,@SalesActor,'sales',1,'B01B-successor-fixture'),
                        (@Tenant,@CashierActor,'cashier',1,'B01B-successor-fixture'),
                        (@Tenant,@OpsActor,'tenant_ops',1,'B01B-successor-fixture'),
                        (@Tenant,@Assignee,'trip_assignee',1,'B01B-successor-fixture');
                    """, new { Tenant = id, WarehouseActor, SalesActor, CashierActor, OpsActor = opsActor, Assignee = assignee },
                    cancellationToken: ct));
            }

            var cfg = Configuration(scratch, clock);
            // D.4 startup guard applies to the full existing APP-05 profile.
            // No D.4 call is performed and TestServer opens no network listener.
            cfg["App02D4:Nonce"] = scratch.Nonce;
            cfg["App02D4:PartnerKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            cfg["App02D4:Origin"] = "http://127.0.0.1:51889";
            cfg["urls"] = "http://127.0.0.1:51889";
            var connections = new TenantConnections(cfg, new TestEnvironment());
            var commands = new App01a2CommandService(connections);
            var c1 = new App02c1Service(connections);
            var settlement = new App01dCashierUnloadService(connections);
            var wh = Principal(tenant, WarehouseActor, "warehouse");
            var sales = Principal(tenant, SalesActor, "sales");
            var checker = Principal(tenant, Checker, App03CommercialRules.CheckerRole);
            await using var db = new SqlConnection(cs);
            await db.OpenAsync(ct);
            (warehouse, sku) = await NewPair(wh, sales, c1);
            Guid peerWarehouse, peerSku;
            (peerWarehouse, peerSku) = await NewPair(Principal(peer, WarehouseActor, "warehouse"),
                Principal(peer, SalesActor, "sales"), c1);
            Assert.NotEqual(warehouse, peerWarehouse);
            Assert.NotEqual(sku, peerSku);
            otherSku = Applied(await c1.CreateSku(sales, new(Guid.NewGuid(), "B01B-SUCC-ALT", "Successor alternate SKU", "EA"), ct));
            otherWarehouse = Applied(await c1.SaveWarehouse(wh, new(Guid.NewGuid(), null, null, "B01B-SUCC-ALT"), ct));
            string version = (await c1.Warehouses(wh, ct)).Single(w => w.Id == otherWarehouse).Version;
            Guid ready = Applied(await c1.PrepareReceipt(wh, new(Guid.NewGuid(), otherWarehouse, version, otherSku, "EA", "1", true), ct));
            Assert.Equal("APPLIED", (await c1.PostReceipt(wh, new(Guid.NewGuid(), otherWarehouse, "SUCC-ALT-EARLY", null, true,
                [new(otherSku, "4", "EARLY", "2026-11-28", "12000")]), ct)).Code);
            Assert.Equal("APPLIED", (await c1.PostReceipt(wh, new(Guid.NewGuid(), otherWarehouse, "SUCC-ALT-LATE", null, true,
                [new(otherSku, "6", "LATE", "2026-11-30", "12000")]), ct)).Code);
            Applied(await c1.PromoteSalesStock(wh, new(Guid.NewGuid(), ready, otherWarehouse, otherSku, version, "10", "120000", true), ct));

            var (origin, _) = await PrepareTrip(db, tenant, "B01B-SUCC-ORIGIN", new DateTime(2026, 11, 23));
            var (otherOrigin, _) = await PrepareTrip(db, tenant, "B01B-SUCC-ALT-ORIGIN", new DateTime(2026, 11, 23));
            (mixedTrip, mixedVehicle) = await PrepareTrip(db, tenant, "B01B-SUCC-MIX", new DateTime(2026, 11, 24));
            (pendingTrip, _) = await PrepareTrip(db, tenant, "B01B-SUCC-PENDING", new DateTime(2026, 11, 24));
            var (defensiveTrip, _) = await PrepareTrip(db, tenant, "B01B-SUCC-DEF", new DateTime(2026, 11, 24));

            foreach (var (id, dbCs) in new[] { (tenant, cs), (peer, peerCs) })
            {
                await using var owned = new SqlConnection(dbCs);
                // Fixture-only bootstrap markers required by the real host's
                // nonce-owned profile admission; no order, stock, closure or binding seeded.
                await owned.ExecuteAsync(new CommandDefinition("""
                    CREATE TABLE dbo.LocalApp03Bootstrap(Slot int PRIMARY KEY CHECK(Slot=1), Version varchar(40) NOT NULL);
                    INSERT dbo.LocalApp03Bootstrap VALUES(1,@DayVersion);
                    CREATE TABLE dbo.LocalApp05Bootstrap(Slot int PRIMARY KEY CHECK(Slot=1), Version varchar(40) NOT NULL);
                    INSERT dbo.LocalApp05Bootstrap VALUES(1,@CloseVersion);
                    CREATE TABLE dbo.LocalApp05TripBootstrap(TripId uniqueidentifier PRIMARY KEY REFERENCES dbo.Trip(Id));
                    INSERT dbo.LocalApp05TripBootstrap SELECT Id FROM dbo.Trip WHERE TenantId=@Tenant AND BusinessDate IS NOT NULL;
                    INSERT dbo.App05TripOperator(TenantId,TripId,ActorId,IsActive)
                    SELECT @Tenant,t.Id,a.ActorId,1 FROM dbo.Trip t
                    CROSS JOIN (VALUES(@OpsActor),(@Assignee)) a(ActorId)
                    WHERE t.TenantId=@Tenant AND t.BusinessDate IS NOT NULL;
                    """, new { Tenant = id, DayVersion = App03A1Profile.DayBootstrapVersion,
                        CloseVersion = App03A1Profile.CloseReadinessBootstrapVersion, OpsActor = opsActor, Assignee = assignee },
                    cancellationToken: ct));
            }
            peerBefore = await Digest(peerCs);
            var peerCounts = await Counts(peerCs);
            Guid customer = Applied(await c1.SaveCustomer(sales, new(Guid.NewGuid(), null, null, "B01B-SUCC-C", "Successor customer"), ct));
            var from = DateTimeOffset.Parse(ClockStart);
            Guid proposal = Applied(await c1.ProposeCommercial(sales, new(Guid.NewGuid(), customer, 0, from,
                from.AddDays(7), "EXCLUSIVE", "0", 7, "1000000", [new(sku, "20000", "0"), new(otherSku, "20000", "0")], true), ct));
            string hash = (await c1.CommercialCatalog(checker, ct)).Proposals.Single(x => x.Id == proposal).Hash;
            Applied(await c1.ApproveCommercial(checker, new(Guid.NewGuid(), proposal, hash, true), ct));
            var first = await MakeOrigin(origin, warehouse, sku);
            var alternate = await MakeOrigin(otherOrigin, otherWarehouse, otherSku);

            using var baseFactory = scratch.CreateFactory();
            using var factory = baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, config) => config.AddConfiguration(cfg)));
            using var ops = SqlScratchFixture.WithTenant(factory.CreateClient(), tenant, opsActor, ["tenant_ops"]);
            using var kho = SqlScratchFixture.WithTenant(factory.CreateClient(), tenant, WarehouseActor, ["warehouse"]);
            using var wrongTenant = SqlScratchFixture.WithTenant(factory.CreateClient(), peer, opsActor, ["tenant_ops"]);
            var firstFollow = await CloseOrigin(origin, first.Line);
            var altFollow = await CloseOrigin(otherOrigin, alternate.Line);
            string firstSnapshot = await Snapshot(origin);
            string altSnapshot = await Snapshot(otherOrigin);
            await File.WriteAllTextAsync(clock, "2026-11-24T01:00:00.0000000Z", ct);
            string firstPath = $"{root}/{origin}/a-remainders/{first.Line}";
            string altPath = $"{root}/{otherOrigin}/a-remainders/{alternate.Line}";

            using (var denied = await wrongTenant.GetAsync(firstPath + "/successors", ct))
            {
                steps.Add(new { stage = "signed-cross-tenant", httpStatus = (int)denied.StatusCode });
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }
            await Check("origin-held", [10,120000,null,null,10,2,8,2,0,0,0,0,0,0,0,0,0,0,0], 0);
            var quota = NewQuota(mixedTrip, warehouse, sku, 3);
            Guid bSource = Applied(await commands.GrantB01BQuota(wh, quota, ct));
            Guid bRight = await Right(bSource, "B");
            steps.Add(new { stage = "B-anchor", quota.CommandId, bSource, bRight });
            await Check("B-anchored", [10,120000,null,null,10,5,5,2,3,2,1,0,0,0,0,0,0,0,0], 0);

            Guid wrongBinding = await Bind(altPath, mixedTrip, alternate.Confirm, altFollow, 2);
            var transferWrong = new App05CloseReadiness.SuccessorInput(Guid.NewGuid(), mixedTrip,
                alternate.Confirm, 1, wrongBinding, alternate.Right, altFollow,
                (await Get(ops, altPath + "/successors")).GetProperty("revision").GetString());
            var before = await Counts(cs);
            var wrongTransferReceipt = await Post(ops, altPath + "/transfer-held", transferWrong, HttpStatusCode.Conflict);
            Assert.Equal("B01B_TRIP_WAREHOUSE_MISMATCH", wrongTransferReceipt.GetProperty("code").GetString());
            var replay = await Post(ops, altPath + "/transfer-held", transferWrong, HttpStatusCode.Conflict);
            Assert.Equal(wrongTransferReceipt.GetProperty("code").GetString(), replay.GetProperty("code").GetString());
            await NoChange("wrong-transfer", before);
            var reserveWrong = new App05CloseReadiness.SuccessorReserveInput(Guid.NewGuid(), mixedTrip,
                alternate.Confirm, 1, wrongBinding, otherWarehouse, altFollow,
                (await Get(kho, altPath + "/reserve-options")).GetProperty("revision").GetString());
            before = await Counts(cs);
            var wrongReserveReceipt = await Post(kho, altPath + "/reserve-unheld", reserveWrong, HttpStatusCode.Conflict);
            Assert.Equal("B01B_TRIP_WAREHOUSE_MISMATCH", wrongReserveReceipt.GetProperty("code").GetString());
            await NoChange("wrong-reserve", before);

            // Reverse order: a real unmaterialized successor HELD transfer
            // from the alternate warehouse exists before the B quota request.
            Guid pendingBinding = await Bind(altPath, pendingTrip, alternate.Confirm, altFollow, 2);
            Guid pendingRight = await Transfer(altPath, pendingTrip, alternate.Confirm, pendingBinding, alternate.Right, altFollow, 2);
            var pendingQuota = NewQuota(pendingTrip, warehouse, sku, 1);
            before = await Counts(cs);
            var pendingDenied = await commands.GrantB01BQuota(wh, pendingQuota, ct);
            Rejected(pendingDenied, "B01B_TRIP_WAREHOUSE_OR_EXIT_SCOPE_INVALID");
            Assert.Null(pendingDenied.SourceId);
            steps.Add(new { stage = "pending-held-rejects-B", pendingQuota.CommandId, pendingRight, pendingDenied.ReasonCode });
            await NoChange("pending-B", before);

            // Compatible A successor operations on the warehouse already
            // anchored by the B lot quota, then real C.3 materialization.
            Guid binding = await Bind(firstPath, mixedTrip, first.Confirm, firstFollow, 3);
            Guid transferredRight = await Transfer(firstPath, mixedTrip, first.Confirm, binding, first.Right, firstFollow, 2);
            var reserve = new App05CloseReadiness.SuccessorReserveInput(Guid.NewGuid(), mixedTrip,
                first.Confirm, 1, binding, warehouse, firstFollow,
                (await Get(kho, firstPath + "/reserve-options")).GetProperty("revision").GetString());
            var reserved = await Post(kho, firstPath + "/reserve-unheld", reserve, HttpStatusCode.OK);
            Assert.Equal("APPLIED", reserved.GetProperty("outcome").GetString());
            Guid reservedRight = reserved.GetProperty("rightId").GetGuid();
            var reserveReplay = await Post(kho, firstPath + "/reserve-unheld", reserve, HttpStatusCode.OK);
            Assert.Equal(reservedRight, reserveReplay.GetProperty("rightId").GetGuid());
            var conflict = await Post(kho, firstPath + "/reserve-unheld", reserve with { Quantity = 2 }, HttpStatusCode.Conflict);
            Assert.Equal("COMMAND_PAYLOAD_CONFLICT", conflict.GetProperty("code").GetString());
            await Check("successor-reserved", [10,120000,null,null,10,6,4,3,3,2,1,0,0,0,0,0,0,0,0], 0);
            var opening = new C3OpenAVehicleInput(Guid.NewGuid(), mixedTrip, reservedRight, true);
            var opened = await Post(kho, "/api/synthetic/app02c3/open-a-vehicle", opening, HttpStatusCode.OK);
            Assert.Equal("APPLIED", opened.GetProperty("status").GetString());
            var aLoad = new C3LoadInput(Guid.NewGuid(), mixedTrip, [new(transferredRight, 2, 2), new(reservedRight, 1, 1)]);
            var aLoaded = await Post(kho, "/api/synthetic/app02c3/load", aLoad, HttpStatusCode.OK);
            Assert.Equal("APPLIED", aLoaded.GetProperty("status").GetString());
            Guid aLoadSource = aLoaded.GetProperty("sourceId").GetGuid();
            var bLoad = new C3LoadInput(Guid.NewGuid(), mixedTrip, [new(bRight, 3, 2)]);
            Guid bLoadSource = Applied(await commands.LoadB01B(wh, bLoad, ct));
            steps.Add(new { stage = "mixed-load", aLoad.CommandId, aLoadSource, bLoadCommandId = bLoad.CommandId,
                bLoadSource, transferredRight, reservedRight, binding });
            await Check("mixed-loaded", [5,60000,5,60000,5,1,4,3,3,2,1,2,0,0,0,0,0,0,0], 1);

            var unload = NewUnload(mixedTrip);
            Guid unloadSource = Applied(await settlement.UnloadD3Async(wh, unload, ct));
            Assert.Equal(unloadSource, (await settlement.UnloadD3Async(wh, unload, ct)).SourceId);
            steps.Add(new { stage = "mixed-D3", unload.CommandId, unloadSource });
            await Check("mixed-returned", [10,120000,0,0,10,3,7,3,3,2,1,2,0,2,0,3,1,0,0], 1);
            var evidence = await db.QuerySingleAsync<(int Execution, int Pending, int Reserve, decimal OriginReleased,
                decimal AHeldEarly, decimal AHeldLate, decimal AReturned)>(new CommandDefinition("""
                SELECT
                    (SELECT COUNT(*) FROM dbo.App05AHeldExecution WHERE TenantId=@Tenant AND RightId=@Transferred
                        AND BindingId=@Binding AND OrderLineId=@Line AND OriginalRightId=@OriginRight AND OriginTripId=@Origin
                        AND DestinationTripId=@Destination AND WarehouseId=@Warehouse AND SkuId=@Sku),
                    (SELECT COUNT(*) FROM dbo.App05AHeldTransfer h WHERE h.TenantId=@Tenant AND h.SuccessorRightId=@Pending
                        AND h.WarehouseId=@OtherWarehouse AND NOT EXISTS(SELECT 1 FROM dbo.App05AHeldExecution e
                            WHERE e.TenantId=h.TenantId AND e.RightId=h.SuccessorRightId)),
                    (SELECT COUNT(*) FROM dbo.App05ASuccessorReserve WHERE TenantId=@Tenant AND RightId=@Reserved
                        AND BindingId=@Binding AND OrderLineId=@Line AND DestinationTripId=@Destination AND WarehouseId=@Warehouse AND SkuId=@Sku),
                    (SELECT ReleasedBaseQuantity FROM dbo.StockRight WHERE TenantId=@Tenant AND Id=@OriginRight),
                    COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotHold h JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                        WHERE h.TenantId=@Tenant AND h.StockRightId=@Transferred AND l.Code='EARLY'),0),
                    COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotHold h JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                        WHERE h.TenantId=@Tenant AND h.StockRightId=@Reserved AND l.Code='LATE'),0),
                    COALESCE((SELECT SUM(u.Quantity) FROM dbo.App03LotUnload u JOIN dbo.TripManifestLine l
                        ON l.TenantId=u.TenantId AND l.Id=u.ManifestLineId
                        WHERE u.TenantId=@Tenant AND l.TripId=@Destination AND l.RightKind='A' AND l.SkuId=@Sku),0);
                """, new { Tenant = tenant, Transferred = transferredRight, Binding = binding, Line = first.Line,
                    OriginRight = first.Right, Origin = origin, Destination = mixedTrip, Warehouse = warehouse, Sku = sku,
                    Pending = pendingRight, OtherWarehouse = otherWarehouse, Reserved = reservedRight }, cancellationToken: ct));
            Add("provenance", "heldExecution", 1, evidence.Execution);
            Add("provenance", "pendingUnmaterialized", 1, evidence.Pending);
            Add("provenance", "unheldReserve", 1, evidence.Reserve);
            Add("provenance", "originReleased", 2, evidence.OriginReleased);
            Add("provenance", "transferredEarly", 2, evidence.AHeldEarly);
            Add("provenance", "reservedLate", 1, evidence.AHeldLate);
            Add("provenance", "AExactReturn", 3, evidence.AReturned);
            Assert.Equal(firstSnapshot, await Snapshot(origin));
            Assert.Equal(altSnapshot, await Snapshot(otherOrigin));
            steps.Add(new { stage = "immutable-closures", origin, otherOrigin,
                firstSnapshotSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(firstSnapshot))),
                alternateSnapshotSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(altSnapshot))) });
            // Both ordinary command orders have already been denied above.
            // Now use a real pending alternate HELD binding and a separate
            // legitimate B quota on a prepared trip. Inject only the binding
            // destination in a nonce-owned DB, with its immutable trigger
            // re-enabled before any signed runtime request can execute.
            var defensiveQuota = NewQuota(defensiveTrip, warehouse, sku, 1);
            Guid defensiveSource = Applied(await commands.GrantB01BQuota(wh, defensiveQuota, ct));
            Guid defensiveBRight = await Right(defensiveSource, "B");
            string cleanEffects = await DefensiveEffectDigest(cs);
            await InjectScratchDrift(db, scratch, tenant, ScratchDrift.SuccessorDestination,
                pendingBinding, pendingTrip, defensiveTrip, restore: false);
            try
            {
                string route = $"/api/synthetic/app02c3/trips/{defensiveTrip}";
                var candidates = await Get(kho, route + "/rights");
                var candidate = Assert.Single(candidates.EnumerateArray(), x => x.GetProperty("id").GetGuid() == pendingRight);
                Assert.Equal(otherWarehouse, candidate.GetProperty("warehouseId").GetGuid());
                var loadInput = new C3LoadInput(Guid.NewGuid(), defensiveTrip, [new(pendingRight, 2, 2)]);
                string outcomeRoute = route + $"/commands/{loadInput.CommandId}";
                string effects = await DefensiveEffectDigest(cs);
                before = await Counts(cs);
                var deniedLoad = await Post(kho, "/api/synthetic/app02c3/load", loadInput, HttpStatusCode.UnprocessableEntity);
                Assert.Equal("B01B_TRIP_WAREHOUSE_MISMATCH", deniedLoad.GetProperty("reasonCode").GetString());
                Assert.Equal(JsonValueKind.Null, deniedLoad.GetProperty("sourceId").ValueKind);
                var deniedReplay = await Post(kho, "/api/synthetic/app02c3/load", loadInput, HttpStatusCode.UnprocessableEntity);
                Assert.True(deniedReplay.GetProperty("replayed").GetBoolean());
                Assert.Equal("B01B_TRIP_WAREHOUSE_MISMATCH", deniedReplay.GetProperty("reasonCode").GetString());
                var stored = await Get(kho, outcomeRoute);
                Assert.Equal("REJECTED", stored.GetProperty("status").GetString());
                Assert.Equal("B01B_TRIP_WAREHOUSE_MISMATCH", stored.GetProperty("reasonCode").GetString());
                Assert.Equal(JsonValueKind.Null, stored.GetProperty("sourceId").ValueKind);
                steps.Add(new { stage = "defensive-outcome", outcomeRoute, stored });
                await Post(kho, "/api/synthetic/app02c3/load", loadInput with { Lines = [new(pendingRight, 2, 1)] }, HttpStatusCode.Conflict);

                using var peerWarehouseClient = SqlScratchFixture.WithTenant(factory.CreateClient(), peer, WarehouseActor, ["warehouse"]);
                using (var response = await peerWarehouseClient.PostAsJsonAsync("/api/synthetic/app02c3/load", loadInput, ct))
                {
                    steps.Add(new { stage = "defensive-cross-tenant-write", actualStatus = (int)response.StatusCode, loadInput.CommandId });
                    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                }
                using (var response = await peerWarehouseClient.GetAsync(outcomeRoute, ct))
                {
                    steps.Add(new { stage = "defensive-cross-tenant-lookup", actualStatus = (int)response.StatusCode, loadInput.CommandId });
                    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                }

                var revokedInput = loadInput with { CommandId = Guid.NewGuid() };
                Assert.Equal(1, await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.App02ActorRoleGrant SET IsActive=0
                    WHERE TenantId=@Tenant AND ActorId=@WarehouseActor AND RoleCode='warehouse' AND IsActive=1
                    """, new { Tenant = tenant, WarehouseActor }, cancellationToken: ct)));
                try
                {
                    foreach (var input in new[] { loadInput, revokedInput })
                    {
                        using var response = await kho.PostAsJsonAsync("/api/synthetic/app02c3/load", input, ct);
                        steps.Add(new { stage = "defensive-revoked-write", actualStatus = (int)response.StatusCode, input.CommandId });
                        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                    }
                    using var lookup = await kho.GetAsync(outcomeRoute, ct);
                    steps.Add(new { stage = "defensive-revoked-lookup", actualStatus = (int)lookup.StatusCode, loadInput.CommandId });
                    Assert.Equal(HttpStatusCode.Forbidden, lookup.StatusCode);
                }
                finally
                {
                    Assert.Equal(1, await db.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.App02ActorRoleGrant SET IsActive=1
                        WHERE TenantId=@Tenant AND ActorId=@WarehouseActor AND RoleCode='warehouse' AND IsActive=0
                        """, new { Tenant = tenant, WarehouseActor }, cancellationToken: CancellationToken.None)));
                }
                var afterRestoreLookup = await Get(kho, outcomeRoute);
                Assert.Equal("B01B_TRIP_WAREHOUSE_MISMATCH", afterRestoreLookup.GetProperty("reasonCode").GetString());
                string after = await DefensiveEffectDigest(cs);
                Assert.Equal(effects, after);
                steps.Add(new { stage = "defensive-materialization-denials", pendingBinding, pendingRight, defensiveTrip,
                    defensiveSource, defensiveBRight, loadInput, revokedInput, beforeDigest = effects, afterDigest = after,
                    afterRestoreLookup });
                await NoChange("defensive-materialization-denials", before);

                var facts = (IDictionary<string, object>)await db.QuerySingleAsync(new CommandDefinition("""
                    SELECT
                        (SELECT COUNT(*) FROM dbo.App05ASuccessor WHERE TenantId=@Tenant AND BindingId=@Binding
                            AND DestinationTripId=@Trip) AS pendingAtAnchor,
                        (SELECT SUM(NeverLoaded+Returned) FROM dbo.App05AHeldTransfer WHERE TenantId=@Tenant
                            AND SuccessorRightId=@Pending AND WarehouseId=@OtherWarehouse) AS pendingHeld,
                        (SELECT GrantedBaseQuantity FROM dbo.StockRight WHERE TenantId=@Tenant AND Id=@BRight
                            AND TripId=@Trip AND StockLocationId=@Warehouse AND RightKind='B') AS anchorBGranted,
                        (SELECT SUM(Quantity) FROM dbo.F03LotHold WHERE TenantId=@Tenant AND StockRightId=@BRight) AS anchorBLotHeld,
                        (SELECT ReleasedBaseQuantity FROM dbo.StockRight WHERE TenantId=@Tenant AND Id=@Original) AS originalAReleased,
                        (SELECT COUNT(*) FROM dbo.StockRight WHERE TenantId=@Tenant AND Id=@Pending) AS childStockRight,
                        (SELECT COUNT(*) FROM dbo.App05AHeldExecution WHERE TenantId=@Tenant AND RightId=@Pending) AS childExecution,
                        (SELECT COUNT(*) FROM dbo.TripManifest WHERE TenantId=@Tenant AND TripId=@Trip) AS anchorManifestCount,
                        (SELECT COUNT(*) FROM dbo.BusinessCommand WHERE TenantId=@Tenant AND ActorId=@Actor
                            AND CommandId=@Command AND Status='REJECTED' AND ReasonCode='B01B_TRIP_WAREHOUSE_MISMATCH') AS rejectedReceiptCount,
                        (SELECT COUNT(*) FROM dbo.BusinessCommand WHERE TenantId=@Tenant AND ActorId=@Actor
                            AND CommandId=@RevokedCommand) AS revokedReceiptCount
                    """, new { Tenant = tenant, Binding = pendingBinding, Trip = defensiveTrip,
                        Pending = pendingRight, OtherWarehouse = otherWarehouse, BRight = defensiveBRight,
                        Warehouse = warehouse, Original = alternate.Right, Actor = WarehouseActor,
                        Command = loadInput.CommandId.ToString("N"), RevokedCommand = revokedInput.CommandId.ToString("N") },
                    cancellationToken: ct));
                string[] metrics = ["pendingAtAnchor","pendingHeld","anchorBGranted","anchorBLotHeld","originalAReleased",
                    "childStockRight","childExecution","anchorManifestCount","rejectedReceiptCount","revokedReceiptCount"];
                decimal[] expected = [1,2,1,1,0,0,0,0,1,0];
                for (int i = 0; i < metrics.Length; i++)
                    Add("defensive-materialization-sql", metrics[i], expected[i], Convert.ToDecimal(facts[metrics[i]]));
            }
            finally
            {
                await InjectScratchDrift(db, scratch, tenant, ScratchDrift.SuccessorDestination,
                    pendingBinding, pendingTrip, defensiveTrip, restore: true);
            }
            Assert.Equal(cleanEffects, await DefensiveEffectDigest(cs));
            Assert.Equal(firstSnapshot, await Snapshot(origin));
            Assert.Equal(altSnapshot, await Snapshot(otherOrigin));
            peerAfter = await Digest(peerCs);
            Assert.Equal(peerBefore, peerAfter);
            var peerAfterCounts = await Counts(peerCs);
            for (int i = 0; i < peerCounts.Length; i++)
                Add("peer-stable", CountNames[i], 0, peerAfterCounts[i] - peerCounts[i]);
            completed = true;

            async Task<(Guid Line, Guid Confirm, Guid Right)> MakeOrigin(Guid trip, Guid location, Guid product)
            {
                Guid selection = Applied(await c1.SelectAddress(sales, new(Guid.NewGuid(), customer, null, null, null,
                    new C1Address("VN", "HN", "DEV", "01 B01B successor", "Receiver")), ct));
                Guid order = Applied(await commands.DraftC2(sales, new(Guid.NewGuid(), customer, trip, selection, [new(product, 4)]), ct));
                Guid confirm = Applied(await commands.ConfirmC2(sales, new(Guid.NewGuid(), order), ct));
                Guid line = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                    "SELECT Id FROM dbo.AOrderLine WHERE TenantId=@Tenant AND AOrderId=@Order",
                    new { Tenant = tenant, Order = order }, cancellationToken: ct));
                Guid source = Applied(await commands.ReserveC2(wh, new(Guid.NewGuid(), order, line, location, 2, confirm), ct));
                Guid right = await Right(source, "A");
                Guid handoff = Applied(await settlement.UnloadD3Async(wh, NewUnload(trip), ct));
                steps.Add(new { stage = "origin-source", trip, order, line, confirm, source, right, handoff });
                return (line, confirm, right);
            }

            Task<Guid> Right(Guid source, string kind) => db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT r.Id FROM dbo.StockRight r JOIN dbo.BusinessSourceLine l
                    ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind=@Kind;
                """, new { Tenant = tenant, Source = source, Kind = kind }, cancellationToken: ct));

            async Task<Guid> CloseOrigin(Guid trip, Guid line)
            {
                string route = $"{root}/{trip}";
                var preview = await Get(ops, route);
                var assign = new App05CloseReadiness.AssignInput(Guid.NewGuid(), "A_REMAINDER", line, assignee,
                    "2026-11-25T01:00:00Z", "Assign successor trip", "B01B synthetic successor", preview.GetProperty("revision").GetString());
                var assigned = await Post(ops, route + "/follow-ups", assign, HttpStatusCode.OK);
                Guid follow = assigned.GetProperty("followUpId").GetGuid();
                preview = await Get(ops, route);
                Assert.True(preview.GetProperty("canClose").GetBoolean());
                var close = new App05CloseReadiness.CloseInput(Guid.NewGuid(), preview.GetProperty("revision").GetString());
                var receipt = await Post(ops, route + "/close", close, HttpStatusCode.OK);
                Assert.Equal("CLOSED_WITH_OPEN_CASES", receipt.GetProperty("status").GetString());
                steps.Add(new { stage = "closed-origin", trip, line, follow, receipt });
                return follow;
            }

            async Task<Guid> Bind(string route, Guid destination, Guid confirm, Guid follow, decimal quantity)
            {
                var state = await Get(ops, route + "/successors");
                var input = new App05CloseReadiness.SuccessorInput(Guid.NewGuid(), destination, confirm, quantity, null, null, follow,
                    state.GetProperty("revision").GetString());
                var result = await Post(ops, route + "/assign-successor", input, HttpStatusCode.OK);
                Assert.Equal("APPLIED", result.GetProperty("outcome").GetString());
                return result.GetProperty("bindingId").GetGuid();
            }

            async Task<Guid> Transfer(string route, Guid destination, Guid confirm, Guid binding, Guid original, Guid follow, decimal quantity)
            {
                var state = await Get(ops, route + "/successors");
                var input = new App05CloseReadiness.SuccessorInput(Guid.NewGuid(), destination, confirm, quantity, binding, original, follow,
                    state.GetProperty("revision").GetString());
                var result = await Post(ops, route + "/transfer-held", input, HttpStatusCode.OK);
                Assert.Equal("APPLIED", result.GetProperty("outcome").GetString());
                return result.GetProperty("successorRightId").GetGuid();
            }

            async Task<JsonElement> Get(HttpClient client, string route)
            {
                using var response = await client.GetAsync(route, ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            }

            async Task<JsonElement> Post<T>(HttpClient client, string route, T input, HttpStatusCode expected)
            {
                using var response = await client.PostAsJsonAsync(route, input, ct);
                var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                steps.Add(new { route, input, expectedStatus = (int)expected, actualStatus = (int)response.StatusCode, result });
                Assert.Equal(expected, response.StatusCode);
                return result;
            }

            Task<string> Snapshot(Guid trip) => db.QuerySingleAsync<string>(new CommandDefinition(
                "SELECT Snapshot FROM dbo.App05TripClosure WHERE TenantId=@Tenant AND TripId=@Trip",
                new { Tenant = tenant, Trip = trip }, cancellationToken: ct));

            async Task Check(string stage, decimal?[] expected, int transferEffects)
            {
                var actual = await ReadOracle(cs, tenant, warehouse, sku, mixedTrip, mixedVehicle);
                Assert.Equal(19, expected.Length);
                for (int i = 0; i < expected.Length; i++)
                    Add(stage, Columns[i], expected[i], actual[i]);
                // The historical no-transfer oracle's final column intentionally
                // counts every non-base-right effect. Separate transfer-out here.
                int transferCount = await db.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND LedgerKind='RIGHT_A_TRANSFER_OUT'",
                    new { Tenant = tenant }, cancellationToken: ct));
                Add(stage, "A-transfer-out-effects", transferEffects, transferCount);
                Add(stage, "financial-effects", 0, actual[19] - transferCount);
            }

            async Task NoChange(string stage, int[] previous)
            {
                int[] current = await Counts(cs);
                steps.Add(new { stage, previous, current });
                for (int i = 0; i < previous.Length; i++)
                    Add(stage, CountNames[i], 0, current[i] - previous[i]);
            }

            void Add(string stage, string metric, decimal? expected, decimal? actual)
            {
                comparisons.Add(new(stage, metric, expected, actual,
                    expected.HasValue && actual.HasValue ? actual.Value - expected.Value : null));
                Assert.Equal(expected, actual);
            }
        }
        finally
        {
            await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory, $"b01b-{tenant}-successor",
                new
                {
                    schema = "DEV_B01B_SUCCESSOR_SQL_V1", scope = "SIGNED_TESTSERVER_APP05_C3_INTERNAL_B_SQL_ONLY",
                    tenant, fixtureNonce = scratch.Nonce, sourceHeadSha = FailureDiagnostics.Sha(
                        Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"), warehouse, sku, otherWarehouse, otherSku,
                    mixedTrip, mixedVehicle, pendingTrip, peerBefore, peerAfter, completed, comparisons, steps
                }, CancellationToken.None);
            File.Delete(clock);
            Directory.Delete(directory);
        }
    }

    private static readonly string[] CountNames =
    [
        "BusinessSource", "LedgerEffect", "StockRight", "F03LotHold", "PhysicalStockMovement",
        "App05AHeldTransfer", "App05ASuccessorReserve", "App05AHeldExecution", "TripManifest",
        "App05ASuccessor", "App05TripClosure", "App05FollowUpAssignment"
    ];

    private async Task<int[]> Counts(string connectionString)
    {
        await using var db = new SqlConnection(connectionString);
        var values = new List<int>();
        // Fixed names only; no user input or dynamic target database.
        foreach (string table in CountNames)
            values.Add(await db.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) FROM dbo.[{table}]", cancellationToken: ct)));
        return values.ToArray();
    }
}
