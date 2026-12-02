using System.Data;
using System.Diagnostics;
using Dapper;
using FmcgDms.Api.Persistence;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    // The earlier no-sale theory is unchanged. This independent scene
    // uses real receipt, A and B services under the same SQL fence. The
    // fixture controls only the initial applock, never a result or DB row.
    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public async Task B01B_directed_shared_gate_mixed_manifests_and_reallocation(string tenant)
    {
        await using var scratch = new SqlScratchFixture();
        await scratch.InitializeAsync();
        string directory = Path.Combine(Path.GetTempPath(), scratch.Nonce);
        Directory.CreateDirectory(directory);
        string clock = Path.Combine(directory, "clock.utc");
        string peer = tenant == "tenant-a" ? "tenant-b" : "tenant-a";
        string cs = tenant == "tenant-a" ? scratch.TenantAConnectionString : scratch.TenantBConnectionString;
        string peerCs = tenant == "tenant-a" ? scratch.TenantBConnectionString : scratch.TenantAConnectionString;
        var comparisons = new List<Comparison>();
        var waits = new List<GateObservation>();
        var steps = new List<object>();
        Guid warehouse = Guid.Empty, sku = Guid.Empty, trip = Guid.Empty, vehicle = Guid.Empty;
        Guid peerWarehouse = Guid.Empty, peerSku = Guid.Empty;
        string? peerBefore = null, peerAfterIntentionalReceipt = null, peerAfter = null;
        const string receiptActor = "b01b-receipt";
        const string reserveActor = "b01b-reserve";
        bool completed = false;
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
                        (@Tenant,@WarehouseActor,'warehouse',1,'B01B-mixed-fixture'),
                        (@Tenant,@ReceiptActor,'warehouse',1,'B01B-mixed-fixture'),
                        (@Tenant,@ReserveActor,'warehouse',1,'B01B-mixed-fixture'),
                        (@Tenant,@SalesActor,'sales',1,'B01B-mixed-fixture'),
                        (@Tenant,@CashierActor,'cashier',1,'B01B-mixed-fixture');
                    """, new { Tenant = id, WarehouseActor, SalesActor, CashierActor,
                        ReceiptActor = receiptActor, ReserveActor = reserveActor }, cancellationToken: ct));
            }
            var connections = new TenantConnections(Configuration(scratch, clock), new TestEnvironment());
            var commands = new App01a2CommandService(connections);
            var c1 = new App02c1Service(connections);
            var settlement = new App01dCashierUnloadService(connections);
            var wh = Principal(tenant, WarehouseActor, "warehouse");
            var receiver = Principal(tenant, receiptActor, "warehouse");
            var allocator = Principal(tenant, reserveActor, "warehouse");
            var sales = Principal(tenant, SalesActor, "sales");
            var checker = Principal(tenant, Checker, App03CommercialRules.CheckerRole);
            var peerWh = Principal(peer, WarehouseActor, "warehouse");
            var peerSales = Principal(peer, SalesActor, "sales");
            await using var db = new SqlConnection(cs);
            await db.OpenAsync(ct);

            (warehouse, sku) = await NewPair(wh, sales, c1);
            (peerWarehouse, peerSku) = await NewPair(peerWh, peerSales, c1);
            Assert.NotEqual(warehouse, peerWarehouse);
            Assert.NotEqual(sku, peerSku);
            peerBefore = await Digest(peerCs);
            (trip, vehicle) = await PrepareTrip(db, tenant, "B01B-MIX-T1", new DateTime(2026, 11, 23));
            Guid customer = Applied(await c1.SaveCustomer(sales,
                new(Guid.NewGuid(), null, null, "B01B-MIX-C", "Mixed customer"), ct));
            var from = DateTimeOffset.Parse(ClockStart);
            Guid proposal = Applied(await c1.ProposeCommercial(sales,
                new(Guid.NewGuid(), customer, 0, from, from.AddDays(7), "EXCLUSIVE", "0", 7,
                    "1000000", [new(sku, "20000", "0")], true), ct));
            string hash = (await c1.CommercialCatalog(checker, ct)).Proposals.Single(x => x.Id == proposal).Hash;
            Applied(await c1.ApproveCommercial(checker, new(Guid.NewGuid(), proposal, hash, true), ct));
            var reserve = await NewAReserve(trip, 3);
            Task<BusinessCommandOutcome>? initialReserve = null;
            await AtGate("A-reserve-stock-allocation-lock", cs, tenant, waits,
                [() => initialReserve = commands.ReserveC2(wh, reserve, ct)], [1],
                resource: $"APP01A:STOCK-ALLOC:{tenant}:{warehouse:N}:{sku:N}");
            Guid aSource = Applied(await initialReserve!);
            Guid aRight = await Right(aSource, "A");

            // Fixed expected values. Fields are the existing B oracle (20)
            // followed by 15 independent SQL A/lot/manifest/source facts.
            await Check("mixed-A-held", trip, vehicle,
                [10,120000,null,null,10,3,7,3,0,0,0,0,0,0,0,0,0,0,0,0],
                [3,0,0,0,0,0,0,0,0,0,0,0,10,120000,0]);

            var quota = NewQuota(trip, warehouse, sku, 5);
            var receipt1 = Inbound(warehouse, sku, "MIX-R1");
            var peerReceipt = Inbound(peerWarehouse, peerSku, "MIX-PEER-R1");
            Task<BusinessCommandOutcome>? grantTask = null;
            Task<App03ReceiptOutcome>? receiptTask = null;
            Task<App03ReceiptOutcome>? peerTask = null;
            await AtGate("B-grant-vs-receipt", cs, tenant, waits,
                [() => grantTask = commands.GrantB01BQuota(wh, quota, ct),
                 () => receiptTask = c1.PostReceipt(receiver, receipt1, ct)],
                [1, 2], () => peerTask = c1.PostReceipt(peerWh, peerReceipt, ct));
            Guid bSource = Applied(await grantTask!);
            Guid bRight = await Right(bSource, "B");
            var inbound1 = await receiptTask!;
            var inboundPeer = await peerTask!;
            Assert.Equal("APPLIED", inbound1.Code);
            Assert.Equal("APPLIED", inboundPeer.Code);
            peerAfterIntentionalReceipt = await Digest(peerCs);
            Assert.NotEqual(peerBefore, peerAfterIntentionalReceipt);
            steps.Add(new { stage = "grant-receipt", aSource, aRight, bSource, bRight, quotaCommandId = quota.CommandId,
                receiptCommandId = receipt1.CommandId, receiptSource = inbound1.Id,
                peerReceiptCommandId = peerReceipt.CommandId, peerReceiptSource = inboundPeer.Id });
            await Check("mixed-quota-receipt", trip, vehicle,
                [12,144000,null,null,12,8,4,3,5,1,4,0,0,0,0,0,0,0,0,0],
                [3,0,0,0,0,0,0,0,0,0,0,0,12,144000,0]);

            // A owns the opening. B must reuse exactly that row (no B
            // opening or reset); then both actual loads contend for custody.
            var opening = new C3OpenAVehicleInput(Guid.NewGuid(), trip, aRight, true);
            var opened = await commands.OpenAVehicleC3(wh, opening, ct);
            Assert.Equal("APPLIED", opened.Status);
            Assert.Equal("A_VEHICLE_OPENED", opened.OutcomeCode);
            var openingFacts = await db.QuerySingleAsync<(string Code, byte[] Version)>(new CommandDefinition("""
                SELECT SnapshotCode,RowVersion FROM dbo.PhysicalStockOpening
                WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku;
                """, new { Tenant = tenant, Vehicle = vehicle, Sku = sku }, cancellationToken: ct));
            Assert.StartsWith("APP03-A-VEHICLE-", openingFacts.Code, StringComparison.Ordinal);
            Rejected(await commands.OpenB01BVehicle(wh, new(Guid.NewGuid(), trip, bRight, true), ct),
                "B01B_VEHICLE_OPENING_NOT_ELIGIBLE");
            await Check("mixed-A-opening", trip, vehicle,
                [12,144000,0,0,12,8,4,3,5,1,4,0,0,0,0,0,0,0,0,0],
                [3,0,0,0,0,0,0,0,0,0,0,0,12,144000,1]);

            var aLoad = new C3LoadInput(Guid.NewGuid(), trip, [new(aRight, 3, 3)]);
            var bLoad1 = new C3LoadInput(Guid.NewGuid(), trip, [new(bRight, 5, 2)]);
            Task<BusinessCommandOutcome>? aLoadTask = null, bLoadTask = null;
            await AtGate("A-load-vs-B-load", cs, tenant, waits,
                [() => aLoadTask = commands.LoadC3(wh, aLoad, ct),
                 () => bLoadTask = commands.LoadB01B(wh, bLoad1, ct)], [1, 1]);
            Guid aLoadSource = Applied(await aLoadTask!);
            Guid bLoadSource1 = Applied(await bLoadTask!);
            steps.Add(new { stage = "A-B-load", aLoad.CommandId, aLoadSource,
                bLoadCommandId = bLoad1.CommandId, bLoadSource1 });
            await Check("mixed-first-loads", trip, vehicle,
                [7,84000,5,60000,7,3,4,3,5,1,4,1,1,0,0,0,0,0,0,0],
                [3,0,0,3,0,0,0,0,0,1,1,0,12,144000,1]);

            // Same B right, identical expected-held 3 on two independent
            // command IDs: one wins, the other must be stale, not over-load.
            // A same-cost receipt on a later lot cannot alter the oracle
            // regardless of which valid transaction acquires the gate first.
            var bLoad2 = new C3LoadInput(Guid.NewGuid(), trip, [new(bRight, 3, 2)]);
            var competitor = bLoad2 with { CommandId = Guid.NewGuid() };
            var receipt2 = Inbound(warehouse, sku, "MIX-R2");
            Task<BusinessCommandOutcome>? first = null, second = null;
            Task<App03ReceiptOutcome>? receipt2Task = null;
            await AtGate("B-load-vs-B-load-vs-receipt", cs, tenant, waits,
                [() => first = commands.LoadB01B(wh, bLoad2, ct),
                 () => second = commands.LoadB01B(wh, competitor, ct),
                 () => receipt2Task = c1.PostReceipt(receiver, receipt2, ct)], [1, 1, 2]);
            var loadResults = new[] { await first!, await second! };
            int winner = Array.FindIndex(loadResults, x => x.Status == "APPLIED");
            Assert.True(winner >= 0);
            Assert.Single(loadResults, x => x.Status == "APPLIED");
            Rejected(loadResults[1 - winner], "C3_STALE_WAREHOUSE_HELD");
            Guid bLoadSource2 = Applied(loadResults[winner]);
            var winningLoad = winner == 0 ? bLoad2 : competitor;
            var inbound2 = await receipt2Task!;
            Assert.Equal("APPLIED", inbound2.Code);
            Assert.True((await commands.LoadB01B(wh, winningLoad, ct)).Replayed);
            steps.Add(new { stage = "B-load-contest-receipt", bLoadSource2,
                commandIds = new[] { bLoad2.CommandId, competitor.CommandId },
                statuses = loadResults.Select(x => x.Status).ToArray(),
                rejection = loadResults[1 - winner].ReasonCode, receiptSource = inbound2.Id,
                receiptCommandId = receipt2.CommandId });
            await Check("mixed-second-load-receipt", trip, vehicle,
                [7,84000,7,84000,7,1,6,3,5,1,4,1,3,0,0,0,0,0,0,0],
                [3,0,0,3,0,0,0,0,0,1,2,0,14,168000,1]);

            // Real D3 and an inbound receipt enqueue on the same gate.
            // The return preserves the original A hold and frees B5 (B4
            // from two manifests plus one never-loaded unit).
            var unload = NewUnload(trip);
            var receipt3 = Inbound(warehouse, sku, "MIX-R3");
            Task<BusinessCommandOutcome>? unloadTask = null;
            Task<App03ReceiptOutcome>? receipt3Task = null;
            await AtGate("D3-return-vs-receipt", cs, tenant, waits,
                [() => unloadTask = settlement.UnloadD3Async(wh, unload, ct),
                 () => receipt3Task = c1.PostReceipt(receiver, receipt3, ct)], [1, 2]);
            Guid unloadSource = Applied(await unloadTask!);
            var inbound3 = await receipt3Task!;
            Assert.Equal("APPLIED", inbound3.Code);
            Assert.True((await settlement.UnloadD3Async(wh, unload, ct)).Replayed);
            Rejected(await settlement.UnloadD3Async(wh, NewUnload(trip), ct));
            Rejected(await commands.LoadB01B(wh, new(Guid.NewGuid(), trip, [new(bRight, 1, 1)]), ct));
            var openingAfter = await db.QuerySingleAsync<(string Code, byte[] Version)>(new CommandDefinition("""
                SELECT SnapshotCode,RowVersion FROM dbo.PhysicalStockOpening
                WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku;
                """, new { Tenant = tenant, Vehicle = vehicle, Sku = sku }, cancellationToken: ct));
            Assert.Equal(openingFacts.Code, openingAfter.Code);
            Assert.Equal(openingFacts.Version, openingAfter.Version);
            var report = await settlement.D3Report(wh, trip, ct);
            Assert.Equal("RECONCILING", report.TripStatus);
            Assert.Equal(3m, report.AHold);
            Assert.Equal(0m, report.BQuota);
            Assert.Equal(0m, report.ArA + report.ArB + report.Cogs + report.Custody + report.Fund);
            // Independently read exact return rows by original manifest and
            // lot, not just sum by B right. A3, B1+1, B2 are distinct loads.
            var returned = (await db.QueryAsync<ManifestLot>(new CommandDefinition("""
                SELECT m.LoadBusinessSourceId AS LoadSource,m.Id AS ManifestLineId,
                    d.TripUnloadId AS ReturnSource,m.StockRightId AS RightId,m.RightKind AS Kind,l.Id AS LotId,
                    l.Code AS LotCode,p.Quantity AS Loaded,u.Quantity AS Returned,d.CostAmount AS LineReturnCost
                FROM dbo.TripManifestLine m JOIN dbo.F03LotLoad p ON p.TenantId=m.TenantId AND p.ManifestLineId=m.Id
                JOIN dbo.F03Lot l ON l.TenantId=p.TenantId AND l.Id=p.LotId
                JOIN dbo.D3TripUnloadLine d ON d.TenantId=m.TenantId AND d.TripManifestLineId=m.Id
                JOIN dbo.App03LotUnload u ON u.TenantId=p.TenantId AND u.ManifestLineId=p.ManifestLineId AND u.LotId=p.LotId
                WHERE m.TenantId=@Tenant AND m.TripId=@Trip AND m.SkuId=@Sku
                ORDER BY m.RightKind,l.Code,m.LoadBusinessSourceId;
                """, new { Tenant = tenant, Trip = trip, Sku = sku }, cancellationToken: ct))).ToArray();
            steps.Add(new { stage = "mixed-return", unloadSource, unload.CommandId, receiptSource = inbound3.Id,
                receiptCommandId = receipt3.CommandId, openingFacts.Code,
                openingVersionBefore = Convert.ToHexString(openingFacts.Version),
                openingVersionAfter = Convert.ToHexString(openingAfter.Version), returned });
            Assert.Equal(4, returned.Length);
            Assert.All(returned, row => { Assert.Equal(unloadSource, row.ReturnSource); Assert.Equal(row.Loaded, row.Returned); });
            Assert.Equal(3, returned.Select(x => x.ManifestLineId).Distinct().Count());
            Assert.Equal(3m, Assert.Single(returned, x => x.LoadSource == aLoadSource && x.Kind == "A" &&
                x.RightId == aRight && x.LotCode == "EARLY").Returned);
            Assert.Equal(1m, Assert.Single(returned, x => x.LoadSource == bLoadSource1 && x.Kind == "B" &&
                x.RightId == bRight && x.LotCode == "EARLY").Returned);
            Assert.Equal(1m, Assert.Single(returned, x => x.LoadSource == bLoadSource1 && x.Kind == "B" &&
                x.RightId == bRight && x.LotCode == "LATE").Returned);
            Assert.Equal(2m, Assert.Single(returned, x => x.LoadSource == bLoadSource2 && x.Kind == "B" &&
                x.RightId == bRight && x.LotCode == "LATE").Returned);
            Assert.Equal(84000m, returned.DistinctBy(x => x.ManifestLineId).Sum(x => x.LineReturnCost));
            await Check("mixed-return-receipt", trip, vehicle,
                [16,192000,0,0,16,3,13,3,5,1,4,1,3,1,3,5,1,0,0,0],
                [3,0,0,3,0,0,3,0,0,1,2,1,16,192000,1]);

            // Newly reserved A stock must actually use B's released EARLY
            // and LATE capacity (not just a positive precheck).
            var (reuseTrip, reuseVehicle) = await PrepareTrip(db, tenant, "B01B-MIX-T2", new DateTime(2026, 11, 23));
            var reuse = await NewAReserve(reuseTrip, 4);
            Task<BusinessCommandOutcome>? reuseTask = null;
            await AtGate("A-reuse-lot-lock", cs, tenant, waits,
                [() => reuseTask = commands.ReserveC2(wh, reuse, ct)], [1],
                resource: $"DEVF03:RESERVE:{sku:N}:{warehouse:N}");
            Guid reuseSource = Applied(await reuseTask!);
            steps.Add(new { stage = "A-reuses-B-release", reuseSource, reuse.CommandId, reuseTrip });
            await Check("mixed-A-reuse", reuseTrip, reuseVehicle,
                [16,192000,null,null,16,7,9,7,0,0,0,0,0,0,0,0,0,0,0,0],
                [1,3,0,0,0,0,0,0,0,0,0,0,16,192000,0]);

            // Directed oversubscription: nine free, A6 and B6 compete.
            // Both possible serializations are frozen; winner is selected by
            // the actual durable command status, never by SQL quantities.
            var (raceTrip, raceVehicle) = await PrepareTrip(db, tenant, "B01B-MIX-T3", new DateTime(2026, 11, 23));
            var reserve6 = await NewAReserve(raceTrip, 6);
            var quota6 = NewQuota(raceTrip, warehouse, sku, 6);
            Task<BusinessCommandOutcome>? aRace = null, bRace = null;
            await AtGate("A-reserve-vs-B-quota", cs, tenant, waits,
                [() => aRace = commands.ReserveC2(allocator, reserve6, ct),
                 () => bRace = commands.GrantB01BQuota(wh, quota6, ct)], [1, 2]);
            var aResult = await aRace!;
            var bResult = await bRace!;
            Assert.Single(new[] { aResult, bResult }, x => x.Status == "APPLIED");
            bool aWins = aResult.Status == "APPLIED";
            Rejected(aWins ? bResult : aResult);
            Guid raceSource = Applied(aWins ? aResult : bResult);
            steps.Add(new { stage = "A-B-overbook", raceTrip, reserveCommandId = reserve6.CommandId,
                quotaCommandId = quota6.CommandId, aResult, bResult, raceSource });
            if (aWins)
                await Check("race-A-wins", raceTrip, raceVehicle,
                    [16,192000,null,null,16,13,3,13,0,0,0,0,0,0,0,0,0,0,0,0],
                    [0,3,3,0,0,0,0,0,0,0,0,0,16,192000,0]);
            else
                await Check("race-B-wins", raceTrip, raceVehicle,
                    [16,192000,null,null,16,13,3,7,6,0,3,0,0,0,0,0,0,0,0,0],
                    [0,0,0,0,0,0,0,0,0,0,0,0,16,192000,0]);
            var bThird = await db.ExecuteScalarAsync<decimal>(new CommandDefinition("""
                SELECT COALESCE(SUM(h.Quantity),0) FROM dbo.F03LotHold h
                JOIN dbo.StockRight r ON r.TenantId=h.TenantId AND r.Id=h.StockRightId
                JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku
                    AND r.RightKind='B' AND l.Code='THIRD';
                """, new { Tenant = tenant, Trip = raceTrip, Sku = sku }, cancellationToken: ct));
            Compare("race-third-lot", "bHoldThird", aWins ? 0 : 3, bThird);
            // Three free THIRD units remain regardless of the A/B winner.
            // Two real races cover both serializations on the assigned
            // writer's role-key -> receipt-gate chain. The first waiter owns
            // the warehouse role key, so it must finish before the second.
            // Each grant also proves the independent stock/lot applock path.
            foreach (bool loadFirst in new[] { true, false })
            {
                string direction = loadFirst ? "load-first" : "D3-first";
                var (exitTrip, exitVehicle) = await PrepareTrip(db, tenant,
                    loadFirst ? "B01B-MIX-T4" : "B01B-MIX-T5", new DateTime(2026, 11, 23));
                var exitQuota = NewQuota(exitTrip, warehouse, sku, 3);
                Task<BusinessCommandOutcome>? exitGrantTask = null;
                await AtGate(direction + "-B-grant-resource-lock", cs, tenant, waits,
                    [() => exitGrantTask = commands.GrantB01BQuota(wh, exitQuota, ct)], [1],
                    resource: loadFirst ? $"APP01A:STOCK-ALLOC:{tenant}:{warehouse:N}:{sku:N}"
                        : $"DEVF03:RESERVE:{sku:N}:{warehouse:N}");
                Guid exitQuotaSource = Applied(await exitGrantTask!);
                Guid exitRight = await Right(exitQuotaSource, "B");
                Assert.Equal("APPLIED", (await commands.OpenB01BVehicle(wh,
                    new(Guid.NewGuid(), exitTrip, exitRight, true), ct)).Status);
                var exitLoad = new C3LoadInput(Guid.NewGuid(), exitTrip, [new(exitRight, 3, 3)]);
                var exitUnload = NewUnload(exitTrip);
                Task<BusinessCommandOutcome>? exitLoadTask = null, exitUnloadTask = null;
                Func<Task> startLoad = () => exitLoadTask = commands.LoadB01B(wh, exitLoad, ct);
                Func<Task> startUnload = () => exitUnloadTask = settlement.UnloadD3Async(wh, exitUnload, ct);
                await AtGate(direction + "-B-load-vs-D3", cs, tenant, waits,
                    loadFirst ? [startLoad, startUnload] : [startUnload, startLoad], [1, 1]);
                var exitLoadResult = await exitLoadTask!;
                var exitUnloadResult = await exitUnloadTask!;
                Guid exitReturnSource = Applied(exitUnloadResult);
                if (loadFirst) Assert.Equal("APPLIED", exitLoadResult.Status);
                else Rejected(exitLoadResult, "TRIP_NOT_PREPARED");
                Assert.True((await settlement.UnloadD3Async(wh, exitUnload, ct)).Replayed);
                var lotFacts = await db.QuerySingleAsync<(decimal Held, decimal Loaded, decimal Returned)>(
                    new CommandDefinition("""
                        SELECT
                            COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotHold h
                                JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                                WHERE h.TenantId=@Tenant AND h.StockRightId=@Right AND l.Code='THIRD'),0) AS Held,
                            COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotLoad h
                                JOIN dbo.TripManifestLine m ON m.TenantId=h.TenantId AND m.Id=h.ManifestLineId
                                JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                                WHERE m.TenantId=@Tenant AND m.StockRightId=@Right AND l.Code='THIRD'),0) AS Loaded,
                            COALESCE((SELECT SUM(h.Quantity) FROM dbo.App03LotUnload h
                                JOIN dbo.TripManifestLine m ON m.TenantId=h.TenantId AND m.Id=h.ManifestLineId
                                JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                                WHERE m.TenantId=@Tenant AND m.StockRightId=@Right AND l.Code='THIRD'),0) AS Returned;
                        """, new { Tenant = tenant, Right = exitRight }, cancellationToken: ct));
                string stage = "race-" + direction;
                Compare(stage, "bHoldThird", 3, lotFacts.Held);
                Compare(stage, "bLoadThird", loadFirst ? 3 : 0, lotFacts.Loaded);
                Compare(stage, "bReturnThird", loadFirst ? 3 : 0, lotFacts.Returned);
                await Check(stage, exitTrip, exitVehicle,
                    [16,192000,0,0,16,13,3,aWins ? 13 : 7,3,0,0,0,0,0,0,3,loadFirst ? 0 : 3,0,0,0],
                    [0,0,0,0,0,0,0,0,0,0,loadFirst ? 1 : 0,1,16,192000,1]);
                steps.Add(new { stage, exitTrip, exitVehicle, exitRight, exitQuotaSource, exitReturnSource,
                    exitQuotaCommandId = exitQuota.CommandId, exitLoadCommandId = exitLoad.CommandId,
                    exitUnloadCommandId = exitUnload.CommandId, exitLoadResult, exitUnloadResult,
                    lotFacts = new { lotFacts.Held, lotFacts.Loaded, lotFacts.Returned } });
            }
            // Targeted F227-02 fault: introduce a deliberately invalid lot
            // distribution on a disposable scratch pair, after every clean
            // scenario. Keep the right/source/ledger/pool totals valid so a
            // mere aggregate proof cannot reject for the wrong reason.
            // Never disable an immutable trigger or mutate an existing hold.
            var (driftTrip, driftVehicle) = await PrepareTrip(db, tenant, "B01B-MIX-T6", new DateTime(2026, 11, 23));
            var driftReserve = await NewAReserve(driftTrip, 2);
            Guid earlyId = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT Id FROM dbo.F03Lot WHERE TenantId=@Tenant AND SkuId=@Sku AND Code='EARLY';
                """, new { Tenant = tenant, Sku = sku }, cancellationToken: ct));
            Guid thirdId = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT Id FROM dbo.F03Lot WHERE TenantId=@Tenant AND SkuId=@Sku AND Code='THIRD';
                """, new { Tenant = tenant, Sku = sku }, cancellationToken: ct));
            await db.ExecuteAsync(new CommandDefinition($"""
                CREATE TRIGGER dbo.TR_B01B_TestNegativeLot ON dbo.F03LotHold INSTEAD OF INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    IF (SELECT COUNT(*) FROM inserted)<>1 OR NOT EXISTS(
                        SELECT 1 FROM inserted i JOIN dbo.StockRight r
                            ON r.TenantId=i.TenantId AND r.Id=i.StockRightId
                        WHERE r.TripId='{driftTrip:D}' AND r.SkuId='{sku:D}'
                            AND r.StockLocationId='{warehouse:D}' AND r.RightKind='A'
                            AND i.LotId='{thirdId:D}' AND i.Quantity=2)
                        THROW 51996,'B01B negative-lot fixture scope mismatch.',1;
                    INSERT dbo.F03LotHold(TenantId,StockRightId,LotId,Quantity)
                        SELECT TenantId,StockRightId,'{earlyId:D}',Quantity FROM inserted;
                END;
                """, cancellationToken: ct));
            Guid driftSource;
            try
            {
                driftSource = Applied(await commands.ReserveC2(wh, driftReserve, ct));
            }
            finally { await db.ExecuteAsync(new CommandDefinition("DROP TRIGGER dbo.TR_B01B_TestNegativeLot;", cancellationToken: ct)); }
            await using (var proof = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct))
            {
                Assert.True(await F03LotLineage.ValidWarehousePair(db, proof, tenant, warehouse, sku, true, ct));
                Assert.True(await App01dCashierUnloadService.VerifyMainHeldPool(db, proof, tenant,
                    new(warehouse, sku), ct, successor: true));
                await proof.CommitAsync(ct);
            }
            // Independent raw calculation in this deliberately constrained
            // no-sale fixture (no QA, A transfers, or partial B release).
            var rawFree = (await db.QueryAsync<(string Code, decimal Free)>(new CommandDefinition("""
                SELECT l.Code,receipt.Q-held.Q+released.Q AS Free
                FROM dbo.F03Lot l
                CROSS APPLY(SELECT COALESCE(SUM(x.Quantity),0) Q FROM dbo.App03GoodsReceiptLine x
                    WHERE x.TenantId=l.TenantId AND x.LotId=l.Id AND x.LocationId=@Warehouse) receipt
                CROSS APPLY(SELECT COALESCE(SUM(h.Quantity),0) Q FROM dbo.F03LotHold h
                    JOIN dbo.StockRight r ON r.TenantId=h.TenantId AND r.Id=h.StockRightId
                    WHERE h.TenantId=l.TenantId AND h.LotId=l.Id AND r.StockLocationId=@Warehouse) held
                CROSS APPLY(SELECT COALESCE(SUM(h.Quantity),0) Q FROM dbo.F03LotHold h
                    JOIN dbo.StockRight r ON r.TenantId=h.TenantId AND r.Id=h.StockRightId
                    JOIN dbo.D3BQuotaRelease q ON q.TenantId=r.TenantId AND q.StockRightId=r.Id
                    WHERE h.TenantId=l.TenantId AND h.LotId=l.Id AND r.StockLocationId=@Warehouse
                        AND r.RightKind='B' AND r.ConsumedBaseQuantity=0
                        AND r.ReleasedBaseQuantity=r.GrantedBaseQuantity AND q.ReleasedBaseQuantity=r.GrantedBaseQuantity) released
                WHERE l.TenantId=@Tenant AND l.SkuId=@Sku ORDER BY l.Code;
                """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku }, cancellationToken: ct))).ToArray();
            Compare("negative-lot-fault", "rawFreeEarly", -2, rawFree.Single(x => x.Code == "EARLY").Free);
            Compare("negative-lot-fault", "rawFreeLate", 0, rawFree.Single(x => x.Code == "LATE").Free);
            Compare("negative-lot-fault", "rawFreeThird", 3, rawFree.Single(x => x.Code == "THIRD").Free);
            Compare("negative-lot-fault", "rawFreeTotal", 1, rawFree.Sum(x => x.Free));
            var blockedPair = Assert.Single((await commands.BReadinessC3(wh, warehouse, driftTrip, ct))!.Pairs);
            Assert.Equal("BLOCKED", blockedPair.Status);
            Assert.Contains("LOT_POOL_MISMATCH", blockedPair.Reasons);
            Assert.Equal(-2m, blockedPair.Lots.Single(l => l.Code == "EARLY").FreeQuantity);
            Assert.Equal(3m, blockedPair.Lots.Single(l => l.Code == "THIRD").FreeQuantity);
            var shouldRejectA = await NewAReserve(driftTrip, 1);
            var shouldRejectB = NewQuota(driftTrip, warehouse, sku, 1);
            await Check("negative-lot-before-denials", driftTrip, driftVehicle,
                [16,192000,null,null,16,15,1,aWins ? 15 : 9,0,0,0,0,0,0,0,0,0,0,0,0],
                [2,0,0,0,0,0,0,0,0,0,0,0,16,192000,0]);
            var beforeCounts = await EffectCounts();
            var deniedA = await commands.ReserveC2(wh, shouldRejectA, ct);
            var deniedB = await commands.GrantB01BQuota(wh, shouldRejectB, ct);
            Rejected(deniedA, "F03_LOT_STOCK_INSUFFICIENT");
            Rejected(deniedB, "B01B_QUOTA_NOT_ELIGIBLE");
            var afterCounts = await EffectCounts();
            Assert.Equal(beforeCounts, afterCounts);
            Assert.Null(deniedA.SourceId);
            Assert.Null(deniedB.SourceId);
            steps.Add(new { stage = "intentional-negative-lot-fixture", driftSource, driftTrip, earlyId, thirdId,
                injectedQuantity = 2, lineageProof = true, poolProof = true,
                rawFree = rawFree.Select(x => new { x.Code, x.Free }).ToArray(),
                reasons = blockedPair.Reasons, deniedA, deniedB,
                deniedACommandId = shouldRejectA.CommandId, deniedBCommandId = shouldRejectB.CommandId,
                beforeCounts, afterCounts });
            await Check("negative-lot-after-denials", driftTrip, driftVehicle,
                [16,192000,null,null,16,15,1,aWins ? 15 : 9,0,0,0,0,0,0,0,0,0,0,0,0],
                [2,0,0,0,0,0,0,0,0,0,0,0,16,192000,0]);
            peerAfter = await Digest(peerCs);
            Assert.Equal(peerAfterIntentionalReceipt, peerAfter);
            completed = true;

            Task<EffectCount> EffectCounts() => db.QuerySingleAsync<EffectCount>(new CommandDefinition("""
                SELECT (SELECT COUNT(*) FROM dbo.BusinessSource WHERE TenantId=@Tenant) AS Sources,
                    (SELECT COUNT(*) FROM dbo.LedgerEffect WHERE TenantId=@Tenant) AS Effects,
                    (SELECT COUNT(*) FROM dbo.StockRight WHERE TenantId=@Tenant) AS Rights,
                    (SELECT COUNT(*) FROM dbo.F03LotHold WHERE TenantId=@Tenant) AS Holds,
                    (SELECT COUNT(*) FROM dbo.PhysicalStockMovement WHERE TenantId=@Tenant) AS Movements;
                """, new { Tenant = tenant }, cancellationToken: ct));

            async Task<C2ReserveInput> NewAReserve(Guid targetTrip, decimal quantity)
            {
                Guid selection = Applied(await c1.SelectAddress(sales, new(Guid.NewGuid(), customer, null, null, null,
                    new C1Address("VN", "HN", "DEV", "01 B01B mixed", "Receiver")), ct));
                Guid order = Applied(await commands.DraftC2(sales,
                    new(Guid.NewGuid(), customer, targetTrip, selection, [new(sku, quantity)]), ct));
                Guid confirm = Applied(await commands.ConfirmC2(sales, new(Guid.NewGuid(), order), ct));
                Guid line = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                    "SELECT Id FROM dbo.AOrderLine WHERE TenantId=@Tenant AND AOrderId=@Order",
                    new { Tenant = tenant, Order = order }, cancellationToken: ct));
                return new(Guid.NewGuid(), order, line, warehouse, quantity, confirm);
            }

            Task<Guid> Right(Guid source, string kind) => db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT r.Id FROM dbo.StockRight r JOIN dbo.BusinessSourceLine l
                    ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind=@Kind;
                """, new { Tenant = tenant, Source = source, Kind = kind }, cancellationToken: ct));

            async Task Check(string stage, Guid checkTrip, Guid checkVehicle, decimal?[] expected, decimal?[] mixedExpected)
            {
                var actual = await ReadOracle(cs, tenant, warehouse, sku, checkTrip, checkVehicle);
                Assert.Equal(Columns.Length, expected.Length);
                for (int i = 0; i < Columns.Length; i++)
                    comparisons.Add(new(stage, Columns[i], expected[i], actual[i],
                        expected[i].HasValue && actual[i].HasValue ? actual[i] - expected[i] : null));
                Assert.Equal(expected, actual);
                var mixedActual = await ReadMixedOracle(cs, tenant, warehouse, sku, checkTrip, checkVehicle);
                Assert.Equal(MixedColumns.Length, mixedExpected.Length);
                for (int i = 0; i < MixedColumns.Length; i++)
                    comparisons.Add(new(stage, MixedColumns[i], mixedExpected[i], mixedActual[i],
                        mixedExpected[i].HasValue && mixedActual[i].HasValue ? mixedActual[i] - mixedExpected[i] : null));
                Assert.Equal(mixedExpected, mixedActual);
            }

            void Compare(string stage, string metric, decimal expected, decimal actual)
            {
                comparisons.Add(new(stage, metric, expected, actual, actual - expected));
                Assert.Equal(expected, actual);
            }
        }
        finally
        {
            await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory, $"b01b-{tenant}-directed-mixed",
                new
                {
                    schema = "DEV_B01B_DIRECTED_MIXED_SQL_V1", scope = "INTERNAL_SERVICE_SQL_ONLY",
                    tenant, peer, fixtureNonce = scratch.Nonce,
                    sourceHeadSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    warehouse, sku, trip, vehicle, peerWarehouse, peerSku,
                    peerBefore, peerAfterIntentionalReceipt, peerAfter, completed, waits, comparisons, steps
                }, CancellationToken.None);
            File.Delete(clock);
            Directory.Delete(directory);
        }
    }

    private async Task<(Guid Warehouse, Guid Sku)> NewPair(System.Security.Claims.ClaimsPrincipal wh,
        System.Security.Claims.ClaimsPrincipal sales, App02c1Service c1)
    {
        Guid sku = Applied(await c1.CreateSku(sales, new(Guid.NewGuid(), "B01B-MIX-SKU", "Mixed lot SKU", "EA"), ct));
        Guid warehouse = Applied(await c1.SaveWarehouse(wh, new(Guid.NewGuid(), null, null, "B01B-MIX-MAIN"), ct));
        string version = (await c1.Warehouses(wh, ct)).Single(w => w.Id == warehouse).Version;
        Guid ready = Applied(await c1.PrepareReceipt(wh, new(Guid.NewGuid(), warehouse, version, sku, "EA", "1", true), ct));
        Assert.Equal("APPLIED", (await c1.PostReceipt(wh, new(Guid.NewGuid(), warehouse, "MIX-EARLY", null,
            true, [new(sku, "4", "EARLY", "2026-11-24", "12000")]), ct)).Code);
        Assert.Equal("APPLIED", (await c1.PostReceipt(wh, new(Guid.NewGuid(), warehouse, "MIX-LATE", null,
            true, [new(sku, "6", "LATE", "2026-11-30", "12000")]), ct)).Code);
        Applied(await c1.PromoteSalesStock(wh, new(Guid.NewGuid(), ready, warehouse, sku, version, "10", "120000", true), ct));
        return (warehouse, sku);
    }

    private static App03ReceiptInput Inbound(Guid warehouse, Guid sku, string number) =>
        new(Guid.NewGuid(), warehouse, number, null, true, [new(sku, "2", "THIRD", "2026-12-15", "12000")]);

    private sealed record GateWaiter(int SessionId, string ResourceDescription, string RequestStatus,
        string Kind, string RequestMode, int BlockedBySpid);
    private sealed record GateObservation(string Stage, string Gate, int HolderSpid, GateWaiter[] Waiters,
        int ExpectedWaiters, int ExpectedDirectGateWaiters, bool PeerCompletedWhileHeld, string ReleasedBy);
    private sealed record ManifestLot(Guid LoadSource, Guid ManifestLineId, Guid ReturnSource, Guid RightId,
        string Kind, Guid LotId, string LotCode, decimal Loaded, decimal Returned, decimal LineReturnCost);
    private sealed record EffectCount(int Sources, int Effects, int Rights, int Holds, int Movements);

    // Use real DMV wait observation, never infer concurrency from elapsed time
    // or Task.WhenAll alone. Each invocation uses a new transaction-owned lock
    // holder and independent observer and service SQL connections.
    private async Task AtGate(string stage, string cs, string tenant, List<GateObservation> observations,
        Func<Task>[] start, int[] expectedGateCounts, Func<Task>? peerWork = null, string? resource = null)
    {
        await using var db = new SqlConnection(cs);
        await using var observer = new SqlConnection(cs);
        await db.OpenAsync(ct);
        await observer.OpenAsync(ct);
        await using var holder = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        string key = resource ?? "APP03:GR:WRITE:" + tenant; // independent literal; not runtime lock helper
        int owner = await db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT @@SPID",
            transaction: holder, cancellationToken: ct));
        int acquired = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            DECLARE @result int;
            EXEC @result=sys.sp_getapplock @Resource=@Key,@LockMode='Exclusive',
                @LockOwner='Transaction',@LockTimeout=10000;
            SELECT @result;
            """, new { Key = key }, holder, cancellationToken: ct));
        Assert.True(acquired >= 0);
        List<Task> work = [];
        GateWaiter[] waiting = [];
        bool peerCompleted = false;
        string releasedBy = "NOT_RELEASED";
        try
        {
            for (int i = 0; i < start.Length; i++)
            {
                work.Add(start[i]());
                var previous = waiting.Select(w => w.SessionId).ToArray();
                waiting = await Waiters(observer, owner, key, i + 1, expectedGateCounts[i]);
                Assert.All(previous, spid => Assert.Contains(waiting, w => w.SessionId == spid));
                Assert.All(work, task => Assert.False(task.IsCompleted));
            }
            if (peerWork is not null)
            {
                var task = peerWork();
                // Never leave an unobserved peer write running on failure.
                work.Add(task);
                await task.WaitAsync(TimeSpan.FromSeconds(3), ct);
                peerCompleted = true;
                Assert.All(work.Take(start.Length), operation => Assert.False(operation.IsCompleted));
                waiting = await Waiters(observer, owner, key, start.Length, expectedGateCounts[^1]);
            }
        }
        finally
        {
            await holder.RollbackAsync(CancellationToken.None);
            releasedBy = "ROLLBACK";
            observations.Add(new(stage, key, owner, waiting, start.Length, expectedGateCounts[^1],
                peerCompleted, releasedBy));
            try { await Task.WhenAll(work); }
            catch { /* drain before scratch cleanup; rethrow on success path below */ }
        }
        await Task.WhenAll(work);
    }

    private async Task<GateWaiter[]> Waiters(SqlConnection db, int owner, string key, int count, int directCount)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(3))
        {
            // Same-trip loads use the same required warehouse assignment.
            // RequireRole takes UPDLOCK/HOLDLOCK before the receipt gate, so
            // a second request from that writer must wait on that role key,
            // not pretend it has already reached the applock. Distinct
            // actors can directly enqueue on the applock.
            var rows = (await db.QueryAsync<GateWaiter>(new CommandDefinition("""
                WITH GateWaiters AS (
                    SELECT DISTINCT CONVERT(int,w.request_session_id) AS SessionId,
                        w.resource_description AS ResourceDescription,w.request_status AS RequestStatus,
                        CAST('APPLICATION_GATE' AS varchar(20)) AS Kind,w.request_mode AS RequestMode,
                        CONVERT(int,g.request_session_id) AS BlockedBySpid
                    FROM sys.dm_tran_locks w
                    JOIN sys.dm_tran_locks g ON g.resource_type=w.resource_type
                        AND g.resource_database_id=w.resource_database_id
                        AND g.resource_associated_entity_id=w.resource_associated_entity_id
                        AND g.resource_description=w.resource_description
                    WHERE g.request_session_id=@Owner AND w.request_session_id<>@Owner
                        AND w.resource_type=N'APPLICATION' AND w.resource_database_id=DB_ID()
                        -- SQL Server exposes only the first 32 clear-text
                        -- characters of a long application lock resource.
                        -- Equality with the exact granted resource above
                        -- additionally binds its opaque hash.
                        AND CHARINDEX(LEFT(@Key,32),w.resource_description)>0
                        AND w.request_owner_type=N'TRANSACTION' AND w.request_mode=N'X' AND w.request_status=N'WAIT'
                        AND g.request_owner_type=N'TRANSACTION' AND g.request_mode=N'X' AND g.request_status=N'GRANT'
                )
                SELECT SessionId,ResourceDescription,RequestStatus,Kind,RequestMode,BlockedBySpid FROM GateWaiters
                UNION ALL
                SELECT DISTINCT CONVERT(int,w.request_session_id),w.resource_description,w.request_status,
                    'WAREHOUSE_ROLE_KEY',w.request_mode,CONVERT(int,g.request_session_id)
                FROM sys.dm_tran_locks w
                JOIN sys.dm_tran_locks g ON g.resource_type=w.resource_type
                    AND g.resource_database_id=w.resource_database_id
                    AND g.resource_associated_entity_id=w.resource_associated_entity_id
                    AND g.resource_description=w.resource_description
                JOIN GateWaiters gate ON gate.SessionId=g.request_session_id
                JOIN sys.partitions p ON p.hobt_id=w.resource_associated_entity_id
                    AND p.object_id=OBJECT_ID(N'dbo.App02ActorRoleGrant')
                WHERE w.resource_type=N'KEY' AND w.resource_database_id=DB_ID()
                    AND w.request_session_id<>g.request_session_id
                    AND w.request_owner_type=N'TRANSACTION' AND w.request_status IN (N'WAIT',N'CONVERT')
                    AND w.request_mode IN (N'U',N'RangeS-U',N'X')
                    AND g.request_owner_type=N'TRANSACTION' AND g.request_status=N'GRANT'
                    AND g.request_mode IN (N'U',N'RangeS-U',N'X')
                ORDER BY SessionId;
                """, new { Owner = owner, Key = key }, commandTimeout: 2, cancellationToken: ct))).ToArray();
            if (rows.Length == count && rows.Select(x => x.SessionId).Distinct().Count() == count &&
                rows.Count(x => x.Kind == "APPLICATION_GATE") == directCount)
                return rows;
            await Task.Delay(50, ct);
        }
        throw new InvalidOperationException($"B01B expected {count} distinct real SQL waiters ({directCount} direct gate, remainder on role key)");
    }

    private static readonly string[] MixedColumns =
    [
        "aHoldEarly", "aHoldLate", "aHoldThird", "aLoadEarly", "aLoadLate", "aLoadThird",
        "aReturnEarly", "aReturnLate", "aReturnThird", "aManifestCount", "bManifestCount",
        "unloadSourceCount", "receiptQty", "receiptValue", "vehicleOpeningCount"
    ];

    private async Task<decimal?[]> ReadMixedOracle(string cs, string tenant, Guid warehouse, Guid sku, Guid trip, Guid vehicle)
    {
        await using var db = new SqlConnection(cs);
        var row = (IDictionary<string, object>)await db.QuerySingleAsync(new CommandDefinition("""
            WITH AHold AS (
                SELECT l.Code,SUM(h.Quantity) AS Q FROM dbo.F03LotHold h
                JOIN dbo.StockRight r ON r.TenantId=h.TenantId AND r.Id=h.StockRightId
                JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='A' GROUP BY l.Code
            ), ALoad AS (
                SELECT l.Code,SUM(h.Quantity) AS Q FROM dbo.F03LotLoad h
                JOIN dbo.TripManifestLine m ON m.TenantId=h.TenantId AND m.Id=h.ManifestLineId
                JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                WHERE m.TenantId=@Tenant AND m.TripId=@Trip AND m.SkuId=@Sku AND m.RightKind='A' GROUP BY l.Code
            ), AReturn AS (
                SELECT l.Code,SUM(h.Quantity) AS Q FROM dbo.App03LotUnload h
                JOIN dbo.TripManifestLine m ON m.TenantId=h.TenantId AND m.Id=h.ManifestLineId
                JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                WHERE m.TenantId=@Tenant AND m.TripId=@Trip AND m.SkuId=@Sku AND m.RightKind='A' GROUP BY l.Code
            )
            SELECT COALESCE((SELECT Q FROM AHold WHERE Code='EARLY'),0) AS aHoldEarly,
                COALESCE((SELECT Q FROM AHold WHERE Code='LATE'),0) AS aHoldLate,
                COALESCE((SELECT Q FROM AHold WHERE Code='THIRD'),0) AS aHoldThird,
                COALESCE((SELECT Q FROM ALoad WHERE Code='EARLY'),0) AS aLoadEarly,
                COALESCE((SELECT Q FROM ALoad WHERE Code='LATE'),0) AS aLoadLate,
                COALESCE((SELECT Q FROM ALoad WHERE Code='THIRD'),0) AS aLoadThird,
                COALESCE((SELECT Q FROM AReturn WHERE Code='EARLY'),0) AS aReturnEarly,
                COALESCE((SELECT Q FROM AReturn WHERE Code='LATE'),0) AS aReturnLate,
                COALESCE((SELECT Q FROM AReturn WHERE Code='THIRD'),0) AS aReturnThird,
                (SELECT COUNT(*) FROM dbo.TripManifestLine WHERE TenantId=@Tenant AND TripId=@Trip AND SkuId=@Sku AND RightKind='A') AS aManifestCount,
                (SELECT COUNT(*) FROM dbo.TripManifestLine WHERE TenantId=@Tenant AND TripId=@Trip AND SkuId=@Sku AND RightKind='B') AS bManifestCount,
                (SELECT COUNT(*) FROM dbo.D3TripUnload WHERE TenantId=@Tenant AND TripId=@Trip) AS unloadSourceCount,
                (SELECT SUM(Quantity) FROM dbo.App03GoodsReceiptLine WHERE TenantId=@Tenant AND LocationId=@Warehouse AND SkuId=@Sku) AS receiptQty,
                (SELECT SUM(Amount) FROM dbo.App03GoodsReceiptLine WHERE TenantId=@Tenant AND LocationId=@Warehouse AND SkuId=@Sku) AS receiptValue,
                (SELECT COUNT(*) FROM dbo.PhysicalStockOpening WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku) AS vehicleOpeningCount;
            """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku, Trip = trip, Vehicle = vehicle }, cancellationToken: ct));
        return MixedColumns.Select(name => row[name] is null or DBNull ? (decimal?)null : Convert.ToDecimal(row[name])).ToArray();
    }
}
