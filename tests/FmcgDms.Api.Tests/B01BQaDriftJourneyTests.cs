using System.Security.Cryptography;
using System.Text;
using Dapper;
using FmcgDms.Api.Persistence;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    // Real A delivery and DEV-F05 QA stages, then B quota/load/no-sale exit.
    // Only zero quarantine opening, open accounting period, trip and role
    // assignments are fixture setup. No fabricated return, delivery or B right.
    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public async Task B01B_qa_release_and_drift_are_fail_closed(string tenant)
    {
        const string financeActor = "b01b-qa-finance";
        const string qaActor = "b01b-qa-checker";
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
        var e4QaProofs = new List<object>();
        Guid warehouse = Guid.Empty, sku = Guid.Empty, trip = Guid.Empty, vehicle = Guid.Empty, qa = Guid.Empty;
        string? peerBefore = null, peerAfter = null;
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
                        (@Tenant,@WarehouseActor,'warehouse',1,'B01B-qa-fixture'),
                        (@Tenant,@SalesActor,'sales',1,'B01B-qa-fixture'),
                        (@Tenant,@CashierActor,'cashier',1,'B01B-qa-fixture'),
                        (@Tenant,@FinanceActor,'finance',1,'B01B-qa-fixture'),
                        (@Tenant,@QaActor,'case_checker',1,'B01B-qa-fixture');
                    """, new { Tenant = id, WarehouseActor, SalesActor, CashierActor,
                        FinanceActor = financeActor, QaActor = qaActor }, cancellationToken: ct));
            }

            var connections = new TenantConnections(Configuration(scratch, clock), new TestEnvironment());
            var e4Commands=E4OrdinaryCommands(scratch,clock);
            var commands = new App01a2CommandService(connections);
            var c1 = new App02c1Service(connections);
            var settlement = new App01dCashierUnloadService(connections);
            var wh = Principal(tenant, WarehouseActor, "warehouse");
            var sales = Principal(tenant, SalesActor, "sales");
            var finance = Principal(tenant, financeActor, "finance");
            var qaChecker = Principal(tenant, qaActor, "case_checker");
            var checker = Principal(tenant, Checker, App03CommercialRules.CheckerRole);
            await using var db = new SqlConnection(cs);
            await db.OpenAsync(ct);
            (warehouse, sku) = await NewPair(wh, sales, c1);
            var (peerWarehouse, peerSku) = await NewPair(Principal(peer, WarehouseActor, "warehouse"),
                Principal(peer, SalesActor, "sales"), c1);
            Assert.NotEqual(warehouse, peerWarehouse);
            Assert.NotEqual(sku, peerSku);
            peerBefore = await Digest(peerCs);
            qa = Guid.NewGuid();
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.StockLocation(Id,TenantId,Code,Kind) VALUES(@Qa,@Tenant,'F05-QA','QUARANTINE');
                INSERT dbo.PhysicalStockOpening(TenantId,StockLocationId,SkuId,SnapshotCode,BaseQuantity,CostAmount)
                    VALUES(@Tenant,@Qa,@Sku,'B01B-QA-ZERO',0,0);
                INSERT dbo.PhysicalStockBalance(TenantId,StockLocationId,SkuId,OnHandBaseQuantity,OnHandCostAmount)
                    VALUES(@Tenant,@Qa,@Sku,0,0);
                INSERT dbo.F05QaScope(TenantId,ActorId,WarehouseId) VALUES(@Tenant,@QaActor,@Warehouse);
                INSERT dbo.F06Period(TenantId,MonthStart,State) VALUES(@Tenant,'20261101','OPEN');
                """, new { Tenant = tenant, Qa = qa, Sku = sku, Warehouse = warehouse, QaActor = qaActor },
                cancellationToken: ct));
            var day = new DateTime(2026, 11, 23);
            var (origin, _) = await PrepareTrip(db, tenant, "B01B-QA-A", day);
            (trip, vehicle) = await PrepareTrip(db, tenant, "B01B-QA-B", day);
            var (badTrip, badVehicle) = await PrepareTrip(db, tenant, "B01B-QA-DRIFT", day);

            Guid customer = Applied(await c1.SaveCustomer(sales,
                new(Guid.NewGuid(), null, null, "B01B-QA-C", "QA return customer"), ct));
            var from = DateTimeOffset.Parse(ClockStart);
            Guid proposal = Applied(await c1.ProposeCommercial(sales, new(Guid.NewGuid(), customer, 0, from,
                from.AddDays(7), "EXCLUSIVE", "0", 7, "1000000", [new(sku, "20000", "0")], true), ct));
            string priceHash = (await c1.CommercialCatalog(checker, ct)).Proposals.Single(x => x.Id == proposal).Hash;
            Applied(await c1.ApproveCommercial(checker, new(Guid.NewGuid(), proposal, priceHash, true), ct));
            Guid selection = Applied(await c1.SelectAddress(sales, new(Guid.NewGuid(), customer, null, null, null,
                new C1Address("VN", "HN", "DEV", "01 B01B QA", "Receiver")), ct));
            Guid order = Applied(await commands.DraftC2(sales, new(Guid.NewGuid(), customer, origin, selection, [new(sku, 4)]), ct));
            Guid confirm = Applied(await commands.ConfirmC2(sales, new(Guid.NewGuid(), order), ct));
            Guid line = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM dbo.AOrderLine WHERE TenantId=@Tenant AND AOrderId=@Order",
                new { Tenant = tenant, Order = order }, cancellationToken: ct));
            Guid aSource = Applied(await commands.ReserveC2(wh, new(Guid.NewGuid(), order, line, warehouse, 4, confirm), ct));
            Guid aRight = await Right(aSource, "A");
            Assert.Equal("APPLIED", (await commands.OpenAVehicleC3(wh, new(Guid.NewGuid(), origin, aRight, true), ct)).Status);
            Guid aLoadSource = Applied(await commands.LoadC3(wh, new(Guid.NewGuid(), origin, [new(aRight, 4, 4)]), ct));
            Guid aManifest = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM dbo.TripManifestLine WHERE TenantId=@Tenant AND LoadBusinessSourceId=@Source AND StockRightId=@Right",
                new { Tenant = tenant, Source = aLoadSource, Right = aRight }, cancellationToken: ct));
            Guid deliverySource = Applied(await commands.DeliverC4(sales, new(Guid.NewGuid(), origin, aManifest, 1, 4), ct));
            var issued = await db.QuerySingleAsync<(Guid DeliveryId, Guid LotId, decimal Quantity, decimal Cost)>(new CommandDefinition("""
                SELECT d.Id,i.LotId,i.Quantity,d.CostAmount
                FROM dbo.SaleDelivery d JOIN dbo.F03LotIssue i ON i.TenantId=d.TenantId AND i.DeliveryId=d.Id
                JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId
                WHERE d.TenantId=@Tenant AND d.TripId=@Trip AND d.StockRightId=@Right
                    AND d.RightKind='A' AND l.Code='EARLY'
                """, new { Tenant = tenant, Trip = origin, Right = aRight }, cancellationToken: ct));
            Assert.Equal(4m, issued.Quantity);
            Assert.Equal(48000m, issued.Cost);
            steps.Add(new { stage = "A-delivery", origin, order, line, confirm, aSource, aRight,
                aLoadSource, aManifest, deliverySource, issued.DeliveryId, issued.LotId, issued.Quantity, issued.Cost });

            await Check("delivered",
                [6,72000,null,null,6,0,6,0,0,0,0,0,0,0,0,0,0,1,1],
                [0,0,80000,48000,0,0,0,0,null]);
            var request = new F05Command(Guid.NewGuid(), "REQUEST", null, issued.DeliveryId, issued.LotId, 2, "QA sample return", null);
            Guid returnCase = Applied(await commands.RecordReturn(sales, request, ct));
            steps.Add(new { stage = "QA-request", request.CommandId, returnCase });
            await Check("qa-requested",
                [6,72000,null,null,6,0,6,0,0,0,0,0,0,0,0,0,0,1,1],
                [0,0,80000,48000,1,0,0,0,null]);

            var receive = new F05Command(Guid.NewGuid(), "RECEIVE", returnCase, null, null, 2, "Physical count", "B01B-QA-RECEIVE");
            Guid receiveSource = Applied(await commands.RecordReturn(wh, receive, ct));
            steps.Add(new { stage = "QA-receive", receive.CommandId, receiveSource });
            await Check("qa-received",
                [6,72000,null,null,6,0,6,0,0,0,0,0,0,0,0,0,0,1,1],
                [2,0,80000,48000,1,1,0,0,null]);
            await Readiness("qa-received-read", trip, 6, 6, 0, 6);
            await DenyQuota("qa-received-denial", trip, warehouse, sku, 7);
            await E4EligibilityDenied(e4Commands,db,tenant,cs,peerCs,wh,"qa-received",trip,warehouse,sku,7,
                ()=>E4QaFacts(db,tenant,warehouse,sku,qa,returnCase),[6,72000,6,0,2,0,1,0,0],e4QaProofs);

            var approve = new F05Command(Guid.NewGuid(), "APPROVE", returnCase, null, null, null, "Finance review", "B01B-QA-APPROVE");
            Guid approveSource = Applied(await commands.RecordReturn(finance, approve, ct));
            steps.Add(new { stage = "QA-approve", approve.CommandId, approveSource });
            await Check("qa-approved",
                [6,72000,null,null,6,0,6,0,0,0,0,0,0,0,0,0,0,1,1],
                [2,0,80000,48000,1,1,1,0,null]);
            await Readiness("qa-approved-read", trip, 6, 6, 0, 6);
            await DenyQuota("qa-approved-denial", trip, warehouse, sku, 7);
            await E4EligibilityDenied(e4Commands,db,tenant,cs,peerCs,wh,"qa-approved",trip,warehouse,sku,7,
                ()=>E4QaFacts(db,tenant,warehouse,sku,qa,returnCase),[6,72000,6,0,2,0,1,1,0],e4QaProofs);

            var release = new F05Command(Guid.NewGuid(), "RELEASE", returnCase, null, null, null, "Independent QA release", "B01B-QA-RELEASE");
            Guid qaReleaseSource = Applied(await commands.RecordReturn(qaChecker, release, ct));
            var qaReplay = await commands.RecordReturn(qaChecker, release, ct);
            Assert.True(qaReplay.Replayed);
            Assert.Equal(qaReleaseSource, qaReplay.SourceId);
            steps.Add(new { stage = "QA-release", release.CommandId, qaReleaseSource, qaReplay });
            await Check("qa-released",
                [8,96000,null,null,8,0,8,0,0,0,0,0,0,0,0,0,0,1,1],
                [0,0,80000,24000,1,1,1,1,24000]);
            await Readiness("qa-released-read", trip, 8, 8, 2, 6);
            string financeBefore = await FinancialDigest();

            var quota = NewQuota(trip, warehouse, sku, 7);
            Guid bSource = Applied(await commands.GrantB01BQuota(wh, quota, ct));
            Guid bRight = await Right(bSource, "B");
            steps.Add(new { stage = "B-grant", quota.CommandId, bSource, bRight });
            await Check("b-granted",
                [8,96000,null,null,8,7,1,0,7,2,5,0,0,0,0,0,0,1,1],
                [0,0,80000,24000,1,1,1,1,24000]);
            var opening = new B01BOpenVehicleInput(Guid.NewGuid(), trip, bRight, true);
            var opened = await commands.OpenB01BVehicle(wh, opening, ct);
            Assert.Equal("APPLIED", opened.Status);
            Assert.Equal("B_VEHICLE_OPENED", opened.OutcomeCode);
            steps.Add(new { stage = "B-open", opening.CommandId, opened });
            await Check("b-opened",
                [8,96000,0,0,8,7,1,0,7,2,5,0,0,0,0,0,0,1,1],
                [0,0,80000,24000,1,1,1,1,24000]);
            var load = new C3LoadInput(Guid.NewGuid(), trip, [new(bRight, 7, 3)]);
            Guid bLoadSource = Applied(await commands.LoadB01B(wh, load, ct));
            Guid bManifest = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM dbo.TripManifestLine WHERE TenantId=@Tenant AND LoadBusinessSourceId=@Source AND StockRightId=@Right",
                new { Tenant = tenant, Source = bLoadSource, Right = bRight }, cancellationToken: ct));
            steps.Add(new { stage = "B-load", load.CommandId, bLoadSource, bManifest });
            await Check("b-loaded",
                [5,60000,3,36000,5,4,1,0,7,2,5,2,1,0,0,0,0,1,1],
                [0,0,80000,24000,1,1,1,1,24000]);

            // Semantic drift, not a generic injected THROW: preserve total 3
            // but change per-lot returned EARLY2/LATE1 into EARLY1/LATE2.
            // The existing verifier must reject the write before COMMIT.
            Guid late = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM dbo.F03Lot WHERE TenantId=@Tenant AND SkuId=@Sku AND Code='LATE'",
                new { Tenant = tenant, Sku = sku }, cancellationToken: ct));
            var unload = NewUnload(trip);
            string beforeRollback = await Digest(cs);
            await db.ExecuteAsync(new CommandDefinition($"""
                CREATE TRIGGER dbo.TR_B01B_TestWrongReturnLot ON dbo.App03LotUnload INSTEAD OF INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    IF (SELECT COUNT(*) FROM inserted)<>1 OR EXISTS(SELECT 1 FROM inserted
                        WHERE TenantId<>'{tenant}' OR ManifestLineId<>'{bManifest:D}' OR NOT (
                            (LotId='{issued.LotId:D}' AND Quantity=2) OR (LotId='{late:D}' AND Quantity=1)))
                        THROW 51996,'B01B QA wrong-return fixture scope mismatch.',1;
                    INSERT dbo.App03LotUnload(TenantId,ManifestLineId,LotId,Quantity)
                        SELECT TenantId,ManifestLineId,LotId,
                            CASE WHEN LotId='{issued.LotId:D}' THEN 1 ELSE 2 END FROM inserted;
                END;
                """, cancellationToken: ct));
            try
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => settlement.UnloadD3Async(wh, unload, ct));
                Assert.Equal("B01B lot return source does not reconcile.", failure.Message);
                steps.Add(new { stage = "wrong-lot-return-fault", unload.CommandId, bManifest,
                    early = issued.LotId, late, expectedEarly = 2, expectedLate = 1,
                    injectedEarly = 1, injectedLate = 2, failure.Message });
            }
            finally
            {
                await db.ExecuteAsync(new CommandDefinition("DROP TRIGGER dbo.TR_B01B_TestWrongReturnLot;", cancellationToken: CancellationToken.None));
            }
            string afterRollback = await Digest(cs);
            Assert.Equal(beforeRollback, afterRollback);
            Assert.Null(await settlement.D3Outcome(wh, trip, unload.ProducerId, unload.CommandId, ct));
            steps.Add(new { stage = "wrong-lot-rollback", unload.CommandId, beforeRollback, afterRollback, outcomeAbsent = true });
            await Check("wrong-lot-rolled-back",
                [5,60000,3,36000,5,4,1,0,7,2,5,2,1,0,0,0,0,1,1],
                [0,0,80000,24000,1,1,1,1,24000]);

            Guid unloadSource = Applied(await settlement.UnloadD3Async(wh, unload, ct));
            var unloadReplay = await settlement.UnloadD3Async(wh, unload, ct);
            Assert.True(unloadReplay.Replayed);
            Assert.Equal(unloadSource, unloadReplay.SourceId);
            steps.Add(new { stage = "B-return", unload.CommandId, unloadSource, unloadReplay });
            await Check("b-returned",
                [8,96000,0,0,8,0,8,0,7,2,5,2,1,2,1,7,4,1,1],
                [0,0,80000,24000,1,1,1,1,24000]);
            await Readiness("b-returned-read", badTrip, 8, 8, 2, 6);
            string financeAfter = await FinancialDigest();
            Assert.Equal(financeBefore, financeAfter);
            steps.Add(new { stage = "B-financial-invariance", financeBefore, financeAfter });

            // With a released B right the free-lot projection must fail closed
            // on a corrupt mutable pool, not trust positive other lots.
            Assert.Equal(1, await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.StockPool SET AllocatedBaseQuantity=1
                WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku AND AllocatedBaseQuantity=0
                """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku }, cancellationToken: ct)));
            try
            {
                var blocked = await Pair(warehouse, badTrip);
                Assert.Equal("BLOCKED", blocked.Status);
                Assert.Contains("LOT_FACTS_MISSING", blocked.Reasons);
                Add("pool-drift", "poolFree", 7, blocked.PoolFree);
                Add("pool-drift", "eligibleFree", null, blocked.EligibleFree);
                var rawPool = await RawFreeLots();
                Add("pool-drift-sql", "poolFree", 7, rawPool.Pool);
                Add("pool-drift-sql", "lotFree", 8, rawPool.Early + rawPool.Late);
                steps.Add(new { stage = "pool-drift-read", blocked, rawPool = new { rawPool.Pool, rawPool.Eligible, rawPool.Early, rawPool.Late } });
                await DenyQuota("pool-drift-denial", badTrip, warehouse, sku, 1);
            }
            finally
            {
                Assert.Equal(1, await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.StockPool SET AllocatedBaseQuantity=0
                    WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku AND AllocatedBaseQuantity=1
                    """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku }, cancellationToken: CancellationToken.None)));
            }

            // An actual receive-only pair has positive physical stock but no
            // committed promotion or sellable pool. Do not invent admission.
            Guid unreadySku = Applied(await c1.CreateSku(sales, new(Guid.NewGuid(), "B01B-QA-UNREADY", "Receive only", "EA"), ct));
            Guid unreadyWarehouse = Applied(await c1.SaveWarehouse(wh, new(Guid.NewGuid(), null, null, "B01B-QA-UNREADY"), ct));
            string version = (await c1.Warehouses(wh, ct)).Single(w => w.Id == unreadyWarehouse).Version;
            Guid ready = Applied(await c1.PrepareReceipt(wh, new(Guid.NewGuid(), unreadyWarehouse, version, unreadySku, "EA", "1", true), ct));
            var receipt = await c1.PostReceipt(wh, new(Guid.NewGuid(), unreadyWarehouse, "QA-UNREADY", null, true,
                [new(unreadySku, "2", "UNREADY", "2026-11-30", "12000")]), ct);
            Assert.Equal("APPLIED", receipt.Code);
            var unready = await Pair(unreadyWarehouse, badTrip);
            Assert.Equal("BLOCKED", unready.Status);
            Assert.Contains("COMMITTED_PAIR_REQUIRED", unready.Reasons);
            var unreadyFacts = await db.QuerySingleAsync<(decimal Quantity, decimal Cost, int Promotion, int Pool)>(new CommandDefinition("""
                SELECT b.OnHandBaseQuantity,b.OnHandCostAmount,
                    (SELECT COUNT(*) FROM dbo.App03SalesStockReady WHERE TenantId=@Tenant AND ReadinessId=@Ready),
                    (SELECT COUNT(*) FROM dbo.StockPool WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku)
                FROM dbo.PhysicalStockBalance b
                WHERE b.TenantId=@Tenant AND b.StockLocationId=@Warehouse AND b.SkuId=@Sku
                """, new { Tenant = tenant, Ready = ready, Warehouse = unreadyWarehouse, Sku = unreadySku }, cancellationToken: ct));
            Add("receive-only", "physicalQ", 2, unreadyFacts.Quantity);
            Add("receive-only", "physicalV", 24000, unreadyFacts.Cost);
            Add("receive-only", "promotionCount", 0, unreadyFacts.Promotion);
            Add("receive-only", "poolCount", 0, unreadyFacts.Pool);
            steps.Add(new { stage = "receive-only", ready, receipt, unreadyWarehouse, unreadySku, unready });
            await DenyQuota("receive-only-denial", badTrip, unreadyWarehouse, unreadySku, 1);

            // Terminal corrupt scratch scene: an immutable 0/0 opening that
            // has no authorized command provenance. A new quota cannot trust
            // it; the already-held right must not open/load/unload through it.
            var badQuota = NewQuota(badTrip, warehouse, sku, 1);
            Guid badSource = Applied(await commands.GrantB01BQuota(wh, badQuota, ct));
            Guid badRight = await Right(badSource, "B");
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.PhysicalStockOpening(TenantId,StockLocationId,SkuId,SnapshotCode,BaseQuantity,CostAmount)
                    VALUES(@Tenant,@Vehicle,@Sku,'B01B-QA-UNBOUND',0,0);
                INSERT dbo.PhysicalStockBalance(TenantId,StockLocationId,SkuId,OnHandBaseQuantity,OnHandCostAmount)
                    VALUES(@Tenant,@Vehicle,@Sku,0,0);
                """, new { Tenant = tenant, Vehicle = badVehicle, Sku = sku }, cancellationToken: ct));
            var badPair = await Pair(warehouse, badTrip);
            Assert.Equal("INCONSISTENT", badPair.VehicleOpening);
            Assert.Contains("VEHICLE_OPENING_INCONSISTENT", badPair.Reasons);
            var beforeBad = await DenialSnapshot();
            var badGrant = NewQuota(badTrip, warehouse, sku, 1);
            var badOpen = new B01BOpenVehicleInput(Guid.NewGuid(), badTrip, badRight, true);
            var badLoad = new C3LoadInput(Guid.NewGuid(), badTrip, [new(badRight, 1, 1)]);
            var badUnload = NewUnload(badTrip);
            var deniedGrant = await commands.GrantB01BQuota(wh, badGrant, ct);
            var deniedOpen = await commands.OpenB01BVehicle(wh, badOpen, ct);
            var deniedLoad = await commands.LoadB01B(wh, badLoad, ct);
            var deniedUnload = await settlement.UnloadD3Async(wh, badUnload, ct);
            Rejected(deniedGrant, "B01B_QUOTA_NOT_ELIGIBLE");
            Rejected(deniedOpen, "B01B_VEHICLE_OPENING_NOT_ELIGIBLE");
            Rejected(deniedLoad, "PHYSICAL_OPENING_REQUIRED");
            Rejected(deniedUnload, "B01B_LOT_SOURCE_DRIFT");
            Assert.All(new[] { deniedGrant, deniedOpen, deniedLoad, deniedUnload }, outcome => Assert.Null(outcome.SourceId));
            await NoEffects("forged-opening-denials", beforeBad);
            var badFacts = await db.QuerySingleAsync<(decimal Quantity, decimal Cost, decimal Granted, int Loads)>(new CommandDefinition("""
                SELECT o.BaseQuantity,o.CostAmount,r.GrantedBaseQuantity,
                    (SELECT COUNT(*) FROM dbo.TripManifestLine WHERE TenantId=@Tenant AND StockRightId=@Right)
                FROM dbo.PhysicalStockOpening o CROSS JOIN dbo.StockRight r
                WHERE o.TenantId=@Tenant AND o.StockLocationId=@Vehicle AND o.SkuId=@Sku
                    AND r.TenantId=@Tenant AND r.Id=@Right AND o.SnapshotCode='B01B-QA-UNBOUND'
                """, new { Tenant = tenant, Vehicle = badVehicle, Sku = sku, Right = badRight }, cancellationToken: ct));
            Add("forged-opening", "openingQ", 0, badFacts.Quantity);
            Add("forged-opening", "openingV", 0, badFacts.Cost);
            Add("forged-opening", "rightGrant", 1, badFacts.Granted);
            Add("forged-opening", "manifestCount", 0, badFacts.Loads);
            steps.Add(new { stage = "forged-opening", badTrip, badVehicle, badRight, badSource, badPair,
                badGrant, badOpen, badLoad, badUnload, deniedGrant, deniedOpen, deniedLoad, deniedUnload });
            // Historical return drift and active hold drift are separate
            // persisted fault arms, not failed writes inside the D3 transaction.
            // Real held rights and one real opening predate the fault.
            var (heldTrip, heldVehicle) = await PrepareTrip(db, tenant, "B01B-QA-DEF-LOAD", day);
            var (unopenedTrip, _) = await PrepareTrip(db, tenant, "B01B-QA-DEF-OPEN", day);
            var heldQuota = NewQuota(heldTrip, warehouse, sku, 1);
            Guid heldRight = await Right(Applied(await commands.GrantB01BQuota(wh, heldQuota, ct)), "B");
            var unopenedQuota = NewQuota(unopenedTrip, warehouse, sku, 1);
            Guid unopenedRight = await Right(Applied(await commands.GrantB01BQuota(wh, unopenedQuota, ct)), "B");
            var existingOpen = new B01BOpenVehicleInput(Guid.NewGuid(), heldTrip, heldRight, true);
            Assert.Equal("APPLIED", (await commands.OpenB01BVehicle(wh, existingOpen, ct)).Status);
            var cleanPair = await Pair(warehouse, heldTrip);
            Assert.Equal("PRECHECK_PASSED", cleanPair.Status);
            Assert.Equal(5m, cleanPair.EligibleFree);
            Guid selection2 = Applied(await c1.SelectAddress(sales, new(Guid.NewGuid(), customer, null, null, null,
                new C1Address("VN", "HN", "DEV", "02 B01B drift", "Receiver")), ct));
            Guid order2 = Applied(await commands.DraftC2(sales, new(Guid.NewGuid(), customer, unopenedTrip, selection2, [new(sku, 1)]), ct));
            Guid confirm2 = Applied(await commands.ConfirmC2(sales, new(Guid.NewGuid(), order2), ct));
            Guid line2 = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM dbo.AOrderLine WHERE TenantId=@Tenant AND AOrderId=@Order",
                new { Tenant = tenant, Order = order2 }, cancellationToken: ct));
            Guid activeLot = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT LotId FROM dbo.F03LotHold WHERE TenantId=@Tenant AND StockRightId=@Right AND Quantity=1
                """, new { Tenant = tenant, Right = unopenedRight }, cancellationToken: ct));
            string cleanDigest = await DefensiveEffectDigest(cs);

            foreach (var fault in new[] { ScratchDrift.HistoricalReturn, ScratchDrift.ActiveHold })
            {
                bool isReturn = fault == ScratchDrift.HistoricalReturn;
                string stage = isReturn ? "persisted-return-drift" : "persisted-hold-drift";
                Guid key = isReturn ? bManifest : unopenedRight;
                Guid first = isReturn ? issued.LotId : activeLot;
                Guid second = isReturn ? late : Guid.Empty;
                var grantInput = NewQuota(unopenedTrip, warehouse, sku, 1);
                var reserveInput = new C2ReserveInput(Guid.NewGuid(), order2, line2, warehouse, 1, confirm2);
                var openInput = new B01BOpenVehicleInput(Guid.NewGuid(), unopenedTrip, unopenedRight, true);
                var loadInput = new C3LoadInput(Guid.NewGuid(), heldTrip, [new(heldRight, 1, 1)]);
                var exitInput = NewUnload(unopenedTrip);
                string expectedLoadDenial = "B01B_LOT_SOURCE_DRIFT";
                await InjectScratchDrift(db, scratch, tenant, fault, key, first, second, restore: false);
                try
                {
                    var facts = (IDictionary<string, object>)await db.QuerySingleAsync(new CommandDefinition("""
                        SELECT m.OnHandBaseQuantity AS mainQ,m.OnHandCostAmount AS mainV,
                            p.AllocatedBaseQuantity AS allocated,p.OnHandBaseQuantity-p.AllocatedBaseQuantity AS free,
                            (SELECT Quantity FROM dbo.App03LotUnload WHERE TenantId=@Tenant AND ManifestLineId=@Manifest AND LotId=@Early) AS oldReturnEarly,
                            (SELECT Quantity FROM dbo.App03LotUnload WHERE TenantId=@Tenant AND ManifestLineId=@Manifest AND LotId=@Late) AS oldReturnLate,
                            (SELECT SUM(Quantity) FROM dbo.App03LotUnload WHERE TenantId=@Tenant AND ManifestLineId=@Manifest) AS oldReturnTotal,
                            (SELECT SUM(Quantity) FROM dbo.F03LotHold WHERE TenantId=@Tenant AND StockRightId=@Unopened) AS activeHeld,
                            (SELECT COUNT(*) FROM dbo.TripManifest WHERE TenantId=@Tenant AND TripId=@HeldTrip) AS activeManifestCount,
                            (SELECT BaseQuantity FROM dbo.PhysicalStockOpening WHERE TenantId=@Tenant AND StockLocationId=@HeldVehicle AND SkuId=@Sku) AS activeOpeningQ
                        FROM dbo.PhysicalStockBalance m JOIN dbo.StockPool p
                            ON p.TenantId=m.TenantId AND p.StockLocationId=m.StockLocationId AND p.SkuId=m.SkuId
                        WHERE m.TenantId=@Tenant AND m.StockLocationId=@Warehouse AND m.SkuId=@Sku
                        """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku, Manifest = bManifest,
                            Early = issued.LotId, Late = late, Unopened = unopenedRight, HeldTrip = heldTrip, HeldVehicle = heldVehicle },
                        cancellationToken: ct));
                    string[] metrics = ["mainQ","mainV","allocated","free","oldReturnEarly","oldReturnLate",
                        "oldReturnTotal","activeHeld","activeManifestCount","activeOpeningQ"];
                    decimal[] expected = [8,96000,3,5,isReturn ? 1 : 2,isReturn ? 2 : 1,3,isReturn ? 1 : 2,0,0];
                    for (int i = 0; i < metrics.Length; i++)
                        Add(stage + "-sql", metrics[i], expected[i], Convert.ToDecimal(facts[metrics[i]]));

                    var blocked = await Pair(warehouse, heldTrip);
                    Assert.Equal("BLOCKED", blocked.Status);
                    Assert.Contains("LOT_FACTS_MISSING", blocked.Reasons);
                    if (!isReturn) Assert.Contains("LOT_RIGHT_SOURCE_INVALID", blocked.Reasons);
                    Add(stage + "-read", "poolFree", 5, blocked.PoolFree);
                    Add(stage + "-read", "eligibleFree", null, blocked.EligibleFree);
                    var beforeFaultDenials = await DenialSnapshot();
                    string beforeEffects = await DefensiveEffectDigest(cs);
                    var grantDenied = await commands.GrantB01BQuota(wh, grantInput, ct);
                    var reserveDenied = await commands.ReserveC2(wh, reserveInput, ct);
                    var openDenied = await commands.OpenB01BVehicle(wh, openInput, ct);
                    var loadDenied = await commands.LoadB01B(wh, loadInput, ct);
                    var exitDenied = await settlement.UnloadD3Async(wh, exitInput, ct);
                    Rejected(grantDenied, "B01B_QUOTA_NOT_ELIGIBLE");
                    Rejected(reserveDenied, "F03_LOT_STOCK_INSUFFICIENT");
                    Rejected(openDenied, "D1_QUOTA_NOT_ELIGIBLE");
                    Rejected(loadDenied, expectedLoadDenial);
                    Rejected(exitDenied, "B01B_LOT_REMAINDER_SOURCE_DRIFT");
                    Assert.All(new[] { grantDenied, reserveDenied, openDenied, loadDenied, exitDenied }, x => Assert.Null(x.SourceId));
                    await NoEffects(stage + "-denials", beforeFaultDenials);
                    string afterEffects = await DefensiveEffectDigest(cs);
                    Assert.Equal(beforeEffects, afterEffects);
                    steps.Add(new { stage, key, first, second, heldTrip, unopenedTrip, heldRight, unopenedRight,
                        blocked, grantInput, reserveInput, openInput, loadInput, exitInput,
                        grantDenied, reserveDenied, openDenied, loadDenied, exitDenied, beforeEffects, afterEffects });
                }
                finally
                {
                    // Restore only the injected test evidence; this is not a
                    // supported repair mechanism for an application database.
                    await InjectScratchDrift(db, scratch, tenant, fault, key, first, second, restore: true);
                }
                Assert.Equal(cleanDigest, await DefensiveEffectDigest(cs));
                var rejectedReplay = await commands.LoadB01B(wh, loadInput, ct);
                Rejected(rejectedReplay, expectedLoadDenial);
                Assert.True(rejectedReplay.Replayed);
                steps.Add(new { stage = stage + "-restored-replay", loadInput.CommandId, rejectedReplay });
            }
            // Restored fixture admits fresh identities, not a previously
            // rejected command. Verify real no-sale exits for both held rights.
            Guid recoveredLoad = Applied(await commands.LoadB01B(wh, new(Guid.NewGuid(), heldTrip, [new(heldRight, 1, 1)]), ct));
            Guid recoveredExit = Applied(await settlement.UnloadD3Async(wh, NewUnload(heldTrip), ct));
            var recoveredOpening = await commands.OpenB01BVehicle(wh, new(Guid.NewGuid(), unopenedTrip, unopenedRight, true), ct);
            Assert.Equal("APPLIED", recoveredOpening.Status);
            Guid recoveredQuotaOnly = Applied(await settlement.UnloadD3Async(wh, NewUnload(unopenedTrip), ct));
            steps.Add(new { stage = "defensive-recovered", heldTrip, unopenedTrip, recoveredLoad, recoveredExit,
                recoveredOpening, recoveredQuotaOnly });
            await Check("defensive-recovered",
                [8,96000,0,0,8,1,7,0,7,2,5,2,1,2,1,7,4,1,1],
                [0,0,80000,24000,1,1,1,1,24000]);
            Assert.Equal(financeBefore, await FinancialDigest());
            peerAfter = await Digest(peerCs);
            Assert.Equal(peerBefore, peerAfter);
            completed = true;

            Task<Guid> Right(Guid source, string kind) => db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT r.Id FROM dbo.StockRight r JOIN dbo.BusinessSourceLine l
                    ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind=@Kind;
                """, new { Tenant = tenant, Source = source, Kind = kind }, cancellationToken: ct));

            async Task<App03BReadinessItem> Pair(Guid location, Guid targetTrip)
            {
                var catalog = await commands.BReadinessC3(wh, location, targetTrip, ct);
                Assert.NotNull(catalog);
                Assert.False(catalog.BWriteEnabled);
                return Assert.Single(catalog.Pairs);
            }

            async Task Readiness(string stage, Guid targetTrip, decimal poolFree, decimal eligible, decimal early, decimal late)
            {
                var pair = await Pair(warehouse, targetTrip);
                steps.Add(new { stage, pair });
                Add(stage, "poolFree", poolFree, pair.PoolFree);
                Add(stage, "eligibleFree", eligible, pair.EligibleFree);
                Add(stage, "earlyFree", early, pair.Lots.Single(l => l.Code == "EARLY").FreeQuantity);
                Add(stage, "lateFree", late, pair.Lots.Single(l => l.Code == "LATE").FreeQuantity);
                var raw = await RawFreeLots();
                Add(stage + "-sql", "poolFree", poolFree, raw.Pool);
                Add(stage + "-sql", "eligibleFree", eligible, raw.Eligible);
                Add(stage + "-sql", "earlyFree", early, raw.Early);
                Add(stage + "-sql", "lateFree", late, raw.Late);
            }

            // Independent equation for this fixed scene: one receipt basis,
            // one A issue with F05 QA stages, no APP05 transfers or closures,
            // and only full no-sale B release. Do not call the runtime lot
            // helper to construct actual SQL facts.
            Task<(decimal Pool, decimal Eligible, decimal Early, decimal Late)> RawFreeLots() =>
                db.QuerySingleAsync<(decimal, decimal, decimal, decimal)>(new CommandDefinition("""
                    WITH FreeLots AS (
                        SELECT l.Code,l.ExpiresOn,receipt.Q-hold.Q+qaRelease.Q+bRelease.Q AS Free
                        FROM dbo.F03Lot l
                        CROSS APPLY(SELECT COALESCE(SUM(x.Quantity),0) Q FROM dbo.App03GoodsReceiptLine x
                            WHERE x.TenantId=l.TenantId AND x.LotId=l.Id AND x.LocationId=@Warehouse) receipt
                        CROSS APPLY(SELECT COALESCE(SUM(h.Quantity),0) Q FROM dbo.F03LotHold h
                            JOIN dbo.StockRight r ON r.TenantId=h.TenantId AND r.Id=h.StockRightId
                            WHERE h.TenantId=l.TenantId AND h.LotId=l.Id AND r.StockLocationId=@Warehouse) hold
                        CROSS APPLY(SELECT COALESCE(SUM(x.Quantity),0) Q FROM dbo.F05ReturnCase x
                            JOIN dbo.F05ReturnStage st ON st.TenantId=x.TenantId AND st.CaseId=x.Id AND st.Stage='RELEASE'
                            WHERE x.TenantId=l.TenantId AND x.LotId=l.Id AND st.DestinationId=@Warehouse) qaRelease
                        CROSS APPLY(SELECT COALESCE(SUM(h.Quantity),0) Q FROM dbo.F03LotHold h
                            JOIN dbo.StockRight r ON r.TenantId=h.TenantId AND r.Id=h.StockRightId
                            JOIN dbo.D3BQuotaRelease q ON q.TenantId=r.TenantId AND q.StockRightId=r.Id
                            WHERE h.TenantId=l.TenantId AND h.LotId=l.Id AND r.StockLocationId=@Warehouse
                                AND r.RightKind='B' AND r.ConsumedBaseQuantity=0
                                AND r.ReleasedBaseQuantity=r.GrantedBaseQuantity AND q.ReleasedBaseQuantity=r.GrantedBaseQuantity) bRelease
                        WHERE l.TenantId=@Tenant AND l.SkuId=@Sku
                    )
                    SELECT (SELECT OnHandBaseQuantity-AllocatedBaseQuantity FROM dbo.StockPool
                                WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku),
                        SUM(CASE WHEN ExpiresOn>=@Day AND Free>0 THEN Free ELSE 0 END),
                        SUM(CASE WHEN Code='EARLY' THEN Free ELSE 0 END),
                        SUM(CASE WHEN Code='LATE' THEN Free ELSE 0 END)
                    FROM FreeLots;
                    """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku, Day = day }, cancellationToken: ct));

            async Task DenyQuota(string stage, Guid targetTrip, Guid location, Guid product, decimal quantity)
            {
                var before = await DenialSnapshot();
                var input = NewQuota(targetTrip, location, product, quantity);
                var outcome = await commands.GrantB01BQuota(wh, input, ct);
                Rejected(outcome, "B01B_QUOTA_NOT_ELIGIBLE");
                Assert.Null(outcome.SourceId);
                steps.Add(new { stage, input, outcome });
                await NoEffects(stage, before);
            }

            async Task NoEffects(string stage, (int[] Counts, string Hash) before)
            {
                var after = await DenialSnapshot();
                steps.Add(new { stage, before = before.Counts, after = after.Counts,
                    beforeDigest = before.Hash, afterDigest = after.Hash });
                Assert.Equal(before.Hash, after.Hash);
                for (int i = 0; i < before.Counts.Length; i++)
                    Add(stage, CountNames[i], 0, after.Counts[i] - before.Counts[i]);
            }

            async Task<(int[] Counts, string Hash)> DenialSnapshot()
            {
                // Rejected commands may have durable command outcomes. Exclude
                // those rows, but compare mutable balances, rights, trip, and
                // source-owned business evidence as actual ordered row images.
                string json = string.Concat(await db.QueryAsync<string>(new CommandDefinition("""
                    SELECT
                        (SELECT * FROM dbo.StockPool ORDER BY TenantId,StockLocationId,SkuId FOR JSON PATH, INCLUDE_NULL_VALUES) AS pools,
                        (SELECT * FROM dbo.PhysicalStockBalance ORDER BY TenantId,StockLocationId,SkuId FOR JSON PATH, INCLUDE_NULL_VALUES) AS balances,
                        (SELECT * FROM dbo.PhysicalStockOpening ORDER BY TenantId,StockLocationId,SkuId FOR JSON PATH, INCLUDE_NULL_VALUES) AS openings,
                        (SELECT * FROM dbo.StockRight ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES) AS rights,
                        (SELECT * FROM dbo.Trip ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES) AS trips,
                        (SELECT * FROM dbo.BusinessSource ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES) AS sources,
                        (SELECT * FROM dbo.LedgerEffect ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES) AS ledger,
                        (SELECT * FROM dbo.App03LotUnload ORDER BY TenantId,ManifestLineId,LotId FOR JSON PATH, INCLUDE_NULL_VALUES) AS returns,
                        (SELECT * FROM dbo.F05ReturnStage ORDER BY TenantId,CaseId,Stage FOR JSON PATH, INCLUDE_NULL_VALUES) AS qa
                    FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES;
                    """, cancellationToken: ct)));
                return (await Counts(cs), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))));
            }

            async Task<string> FinancialDigest()
            {
                string json = string.Concat(await db.QueryAsync<string>(new CommandDefinition("""
                    SELECT * FROM dbo.LedgerEffect WHERE TenantId=@Tenant
                    AND LedgerKind NOT IN ('PHYSICAL_STOCK','RIGHT_A','RIGHT_B','RIGHT_B_RELEASED','RIGHT_A_TRANSFER_OUT')
                    ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES
                    """, new { Tenant = tenant }, cancellationToken: ct)));
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            }

            async Task Check(string stage, decimal?[] stockExpected, decimal?[] qaExpected)
            {
                // Reuse the independent raw stock reader, but not its blanket
                // no-sale financial count: A delivery and QA correction are real.
                Assert.Equal(19, stockExpected.Length);
                var actual = await ReadOracle(cs, tenant, warehouse, sku, trip, vehicle);
                for (int i = 0; i < stockExpected.Length; i++)
                    Add(stage, Columns[i], stockExpected[i], actual[i]);

                string[] metrics = ["qaQ", "qaV", "ar", "cogs", "qaCases", "qaReceipts", "qaApprovals", "qaReleases", "qaReleaseCost"];
                var row = (IDictionary<string, object>)await db.QuerySingleAsync(new CommandDefinition("""
                    SELECT b.OnHandBaseQuantity AS qaQ,b.OnHandCostAmount AS qaV,
                        (SELECT COALESCE(SUM(OutstandingAmount),0) FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant) AS ar,
                        (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND LedgerKind='COGS') AS cogs,
                        (SELECT COUNT(*) FROM dbo.F05ReturnCase WHERE TenantId=@Tenant) AS qaCases,
                        (SELECT COUNT(*) FROM dbo.F05ReturnStage WHERE TenantId=@Tenant AND Stage='RECEIVE') AS qaReceipts,
                        (SELECT COUNT(*) FROM dbo.F05ReturnStage WHERE TenantId=@Tenant AND Stage='APPROVE') AS qaApprovals,
                        (SELECT COUNT(*) FROM dbo.F05ReturnStage WHERE TenantId=@Tenant AND Stage='RELEASE') AS qaReleases,
                        (SELECT SUM(AcceptedCost) FROM dbo.F05ReturnStage WHERE TenantId=@Tenant AND Stage='RELEASE') AS qaReleaseCost
                    FROM dbo.PhysicalStockBalance b WHERE b.TenantId=@Tenant AND b.StockLocationId=@Qa AND b.SkuId=@Sku
                    """, new { Tenant = tenant, Qa = qa, Sku = sku }, cancellationToken: ct));
                Assert.Equal(metrics.Length, qaExpected.Length);
                for (int i = 0; i < metrics.Length; i++)
                    Add(stage, metrics[i], qaExpected[i], row[metrics[i]] is null or DBNull ? null : Convert.ToDecimal(row[metrics[i]]));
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
            await WriteE4Eligibility(scratch,tenant,"qa",completed,e4QaProofs);
            await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory, $"b01b-{tenant}-qa-drift",
                new
                {
                    schema = "DEV_B01B_QA_DRIFT_SQL_V1", scope = "INTERNAL_SERVICE_SQL_ONLY",
                    tenant, peer, fixtureNonce = scratch.Nonce, sourceHeadSha = FailureDiagnostics.Sha(
                        Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"), warehouse, sku, trip, vehicle, qa,
                    peerBefore, peerAfter, completed, comparisons, steps
                }, CancellationToken.None);
            File.Delete(clock);
            Directory.Delete(directory);
        }
    }
}
