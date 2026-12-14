using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using FmcgDms.Api.Persistence;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace FmcgDms.Api.Tests;

[Collection("SqlScratch")]
public sealed partial class B01BCommandJourneyTests
{
    private const string WarehouseActor = "b01b-warehouse";
    private const string SalesActor = "b01b-sales";
    private const string CashierActor = "b01b-cashier";
    private const string Checker = App03CommercialRules.CheckerActor;
    private const string ClockStart = "2026-11-23T01:00:00.0000000Z";
    private const string ClockExpired = "2026-11-25T01:00:00.0000000Z";
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    // Only trip/authority/ownership are fixture setup. Masters, receipt,
    // promotion, commercial approval, order, reservation, quota, load and
    // return all go through their actual command services and SQL transactions.
    // B01B does NOT expose a public route; this test is internal-service proof,
    // not signed HTTP/browser/physical acceptance or OS-restart evidence.
    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public async Task Committed_B_lot_no_sale_journey_and_quota_only_exit(string tenant)
    {
        await using var scratch = new SqlScratchFixture();
        await scratch.InitializeAsync();
        string directory = Path.Combine(Path.GetTempPath(), scratch.Nonce);
        Directory.CreateDirectory(directory);
        string clock = Path.Combine(directory, "clock.utc");
        var comparisons = new List<Comparison>();
        var steps = new List<object>();
        var e4ExpiryProofs = new List<object>();
        string? peerBefore = null, peerAfter = null;
        Guid sku = Guid.Empty, warehouse = Guid.Empty, trip = Guid.Empty, vehicle = Guid.Empty;
        Guid quotaSource = Guid.Empty, loadSource = Guid.Empty, unloadSource = Guid.Empty;
        bool completed = false;
        try
        {
            await File.WriteAllTextAsync(clock, ClockStart, ct);
            foreach (var (id, cs) in new[] {
                ("tenant-a", scratch.TenantAConnectionString), ("tenant-b", scratch.TenantBConnectionString) })
            {
                await using var owned = new SqlConnection(cs);
                await owned.ExecuteAsync(new CommandDefinition("""
                    CREATE TABLE dbo.LocalDemoOwner(RunId char(32) NOT NULL PRIMARY KEY);
                    INSERT dbo.LocalDemoOwner VALUES(@Nonce);
                    """, new { scratch.Nonce }, cancellationToken: ct));
                ScratchMigrator.MigrateApp03A1(cs, id, scratch.Nonce, field: true, settlement: true,
                    finance: true, closeReadiness: true, tripClosure: true, successor: true);
            }
            string connectionString = tenant == "tenant-a" ? scratch.TenantAConnectionString : scratch.TenantBConnectionString;
            string peerConnection = tenant == "tenant-a" ? scratch.TenantBConnectionString : scratch.TenantAConnectionString;
            await using var db = new SqlConnection(connectionString);
            await db.OpenAsync(ct);
            peerBefore = await Digest(peerConnection);
            var cfg = Configuration(scratch, clock);
            var connections = new TenantConnections(cfg, new TestEnvironment());
            var commands = new App01a2CommandService(connections);
            var c1 = new App02c1Service(connections);
            var settlement = new App01dCashierUnloadService(connections);
            var wh = Principal(tenant, WarehouseActor, "warehouse");
            var sales = Principal(tenant, SalesActor, "sales");
            var checker = Principal(tenant, Checker, App03CommercialRules.CheckerRole);

            await db.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy) VALUES
                    (@Tenant,@WarehouseActor,'warehouse',1,'B01B-fixture'),
                    (@Tenant,@SalesActor,'sales',1,'B01B-fixture'),
                    (@Tenant,@CashierActor,'cashier',1,'B01B-fixture');
                """, new { Tenant = tenant, WarehouseActor, SalesActor, CashierActor }, cancellationToken: ct));
            (trip, vehicle) = await PrepareTrip(db, tenant, "B01B-T1", new DateTime(2026, 11, 23));
            var (quotaOnlyTrip, quotaOnlyVehicle) = await PrepareTrip(db, tenant, "B01B-T2", new DateTime(2026, 11, 23));
            var (unassignedTrip, _) = await PrepareTrip(db, tenant, "B01B-T3", new DateTime(2026, 11, 23), assign: false);
            sku = Applied(await c1.CreateSku(sales, new(Guid.NewGuid(), "B01B-SKU", "B01B lot SKU", "EA"), ct));
            warehouse = Applied(await c1.SaveWarehouse(wh, new(Guid.NewGuid(), null, null, "B01B-MAIN"), ct));
            string version = (await c1.Warehouses(wh, ct)).Single(w => w.Id == warehouse).Version;
            Guid ready = Applied(await c1.PrepareReceipt(wh, new(Guid.NewGuid(), warehouse, version, sku, "EA", "1", true), ct));
            var early = new App03ReceiptInput(Guid.NewGuid(), warehouse, "B01B-EARLY", null, true,
                [new(sku, "4", "EARLY", "2026-11-24", "12000")]);
            var late = new App03ReceiptInput(Guid.NewGuid(), warehouse, "B01B-LATE", null, true,
                [new(sku, "6", "LATE", "2026-11-30", "12000")]);
            var receipt1 = await c1.PostReceipt(wh, early, ct);
            var receipt2 = await c1.PostReceipt(wh, late, ct);
            Assert.Equal("APPLIED", receipt1.Code);
            Assert.Equal("APPLIED", receipt2.Code);
            Guid transition = Applied(await c1.PromoteSalesStock(wh,
                new(Guid.NewGuid(), ready, warehouse, sku, version, "10", "120000", true), ct));
            steps.Add(new { receipt1 = receipt1.Id, receipt2 = receipt2.Id, ready, transition });

            // Real A order/confirm/reserve; no fake AReservation or injected stock.
            Guid customer = Applied(await c1.SaveCustomer(sales, new(Guid.NewGuid(), null, null, "B01B-C", "B01B customer"), ct));
            var from = DateTimeOffset.Parse(ClockStart);
            var proposal = new App03CommercialProposalInput(Guid.NewGuid(), customer, 0, from,
                from.AddDays(7), "EXCLUSIVE", "0", 7, "1000000", [new(sku, "20000", "0")], true);
            Guid proposalId = Applied(await c1.ProposeCommercial(sales, proposal, ct));
            string hash = (await c1.CommercialCatalog(checker, ct)).Proposals.Single(x => x.Id == proposalId).Hash;
            Applied(await c1.ApproveCommercial(checker, new(Guid.NewGuid(), proposalId, hash, true), ct));
            Guid selection = Applied(await c1.SelectAddress(sales, new(Guid.NewGuid(), customer, null, null, null,
                new C1Address("VN", "HN", "DEV", "01 B01B", "Receiver")), ct));
            Guid order = Applied(await commands.DraftC2(sales, new(Guid.NewGuid(), customer, trip, selection, [new(sku, 3)]), ct));
            Guid confirm = Applied(await commands.ConfirmC2(sales, new(Guid.NewGuid(), order), ct));
            Guid line = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM dbo.AOrderLine WHERE TenantId=@Tenant AND AOrderId=@Order",
                new { Tenant = tenant, Order = order }, cancellationToken: ct));
            var reserve = new C2ReserveInput(Guid.NewGuid(), order, line, warehouse, 3, confirm);
            Guid aSource = Applied(await commands.ReserveC2(wh, reserve, ct));
            steps.Add(new { aSource, order, confirm, line });

            // Expected values are constants, never calculated from a service
            // response. Physical stock, right/lot rows and financial effects
            // are read independently on a new SQL connection.
            await Checkpoint("A-held", trip, vehicle, 10, 120000, null, null, 3, 3, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            var quota = NewQuota(trip, warehouse, sku, 5);
            var disabled = Configuration(scratch, clock);
            disabled["App03:B01BVerifier"] = "false";
            var disabledCommands = new App01a2CommandService(new TenantConnections(disabled, new TestEnvironment()));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => disabledCommands.GrantB01BQuota(wh, quota, ct));
            Rejected(await commands.GrantD1Quota(wh, NewQuota(trip, warehouse, sku, 5), ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                commands.GrantB01BQuota(Principal(tenant, SalesActor, "sales"), quota, ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                commands.GrantB01BQuota(wh, NewQuota(unassignedTrip, warehouse, sku, 5), ct));
            Rejected(await commands.GrantB01BQuota(wh, NewQuota(trip, warehouse, sku, 0.5m), ct));
            Rejected(await commands.GrantB01BQuota(wh, NewQuota(trip, warehouse, sku, 8), ct));
            // Independent concurrent requests must compete for the same
            // free seven units. Exactly one 5-unit grant can succeed.
            var otherQuota = NewQuota(trip, warehouse, sku, 5);
            var contenders = await Task.WhenAll(commands.GrantB01BQuota(wh, quota, ct),
                commands.GrantB01BQuota(wh, otherQuota, ct));
            int winner = Array.FindIndex(contenders, result => result.Status == "APPLIED");
            Assert.True(winner >= 0);
            Assert.Single(contenders, result => result.Status == "APPLIED");
            Rejected(contenders[1 - winner]);
            quota = winner == 0 ? quota : otherQuota;
            quotaSource = Applied(contenders[winner]);
            Guid right = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT r.Id FROM dbo.StockRight r JOIN dbo.BusinessSourceLine l
                  ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind='B';
                """, new { Tenant = tenant, Source = quotaSource }, cancellationToken: ct));
            steps.Add(new { quotaSource, right, quota.CommandId, competingStatuses = contenders.Select(x => x.Status).ToArray() });
            Assert.Equal(quotaSource, (await commands.D1GrantOutcome(wh, trip, quota.CommandId, ct))?.SourceId);
            var replay = await commands.GrantB01BQuota(wh, quota, ct);
            Assert.True(replay.Replayed);
            Assert.Equal(quotaSource, replay.SourceId);
            Assert.Equal("CONFLICT", (await commands.GrantB01BQuota(wh, quota with { BaseQuantity = 4 }, ct)).Status);
            Assert.Equal("CONFLICT", (await commands.GrantD1Quota(wh, quota, ct)).Status);
            await Checkpoint("B-quota", trip, vehicle, 10, 120000, null, null, 8, 3, 5, 1, 4, 0, 0, 0, 0, 0, 0);
            // A second legitimately promoted warehouse/SKU must not be
            // admitted to the trip with existing B lot rights (D3 has one anchor).
            Guid otherSku = Applied(await c1.CreateSku(sales,
                new(Guid.NewGuid(), "B01B-ALT-SKU", "Alternate SKU", "EA"), ct));
            Guid otherWarehouse = Applied(await c1.SaveWarehouse(wh,
                new(Guid.NewGuid(), null, null, "B01B-ALT-MAIN"), ct));
            string otherVersion = (await c1.Warehouses(wh, ct)).Single(w => w.Id == otherWarehouse).Version;
            Guid otherReady = Applied(await c1.PrepareReceipt(wh,
                new(Guid.NewGuid(), otherWarehouse, otherVersion, otherSku, "EA", "1", true), ct));
            Assert.Equal("APPLIED", (await c1.PostReceipt(wh, new(Guid.NewGuid(), otherWarehouse,
                "B01B-ALT-RECEIPT", null, true, [new(otherSku, "10", "ALT", "2026-11-30", "12000")]), ct)).Code);
            Applied(await c1.PromoteSalesStock(wh,
                new(Guid.NewGuid(), otherReady, otherWarehouse, otherSku, otherVersion, "10", "120000", true), ct));
            var otherWarehouseRejection = await commands.GrantB01BQuota(wh, NewQuota(trip, otherWarehouse, otherSku, 1), ct);
            Rejected(otherWarehouseRejection, "B01B_TRIP_WAREHOUSE_OR_EXIT_SCOPE_INVALID");
            // Directly witness the shared guard called by successor reserve,
            // transfer and materialization against the same real B right.
            await using (var checkTx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct))
            {
                Assert.False(await App01a2CommandService.B01BWarehouseCompatible(db, checkTx, tenant,
                    trip, otherWarehouse, ct, requireD3: false));
                Assert.True(await App01a2CommandService.B01BWarehouseCompatible(db, checkTx, tenant,
                    trip, warehouse, ct, requireD3: false));
                Assert.True(await App01a2CommandService.B01BWarehouseCompatible(db, checkTx, tenant,
                    quotaOnlyTrip, otherWarehouse, ct, requireD3: false));
                await checkTx.CommitAsync(ct);
            }
            steps.Add(new { otherWarehouse, otherSku, warehouseRejection = otherWarehouseRejection.ReasonCode });
            var load = new C3LoadInput(Guid.NewGuid(), trip, [new(right, 5, 4)]);
            Rejected(await commands.LoadB01B(wh, load with { CommandId = Guid.NewGuid() }, ct), "PHYSICAL_OPENING_REQUIRED");
            Rejected(await commands.LoadD1(wh, load with { CommandId = Guid.NewGuid() }, ct), "D1_QUOTA_NOT_ELIGIBLE");
            var opening = new B01BOpenVehicleInput(Guid.NewGuid(), trip, right, true);
            Rejected(await commands.OpenB01BVehicle(wh, opening with { CommandId = Guid.NewGuid(), Confirmed = false }, ct));
            var opened = await commands.OpenB01BVehicle(wh, opening, ct);
            Assert.Equal("APPLIED", opened.Status);
            Assert.Equal("B_VEHICLE_OPENED", opened.OutcomeCode);
            Assert.True((await commands.OpenB01BVehicle(wh, opening, ct)).Replayed);
            Rejected(await commands.OpenB01BVehicle(wh, opening with { CommandId = Guid.NewGuid() }, ct));
            Assert.Equal("B_VEHICLE_OPENED", (await commands.OutcomeD1Load(wh, trip, opening.CommandId, ct))?.OutcomeCode);
            await Checkpoint("B-opening", trip, vehicle, 10, 120000, 0, 0, 8, 3, 5, 1, 4, 0, 0, 0, 0, 0, 0);
            Rejected(await commands.LoadB01B(wh, load with { CommandId = Guid.NewGuid(), Lines = [new(right, 4, 4)] }, ct),
                "C3_STALE_WAREHOUSE_HELD");
            // SQL fault after the first real movement. The entire load,
            // command, manifest, pool, physical and lot effects must roll back.
            string beforeFault = await Digest(connectionString);
            await db.ExecuteAsync(new CommandDefinition($"""
                CREATE TRIGGER dbo.TR_B01B_TestLoadRollback ON dbo.PhysicalStockMovement AFTER INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.TripManifestLine l
                        ON l.TenantId=i.TenantId AND l.Id=i.TripManifestLineId
                        WHERE l.StockRightId='{right:D}')
                        THROW 51998,'B01B controlled load rollback.',1;
                END;
                """, cancellationToken: ct));
            try
            {
                var fault = await Assert.ThrowsAsync<SqlException>(() => commands.LoadB01B(wh, load, ct));
                Assert.Equal(51998, fault.Number);
                Assert.Null(await commands.OutcomeD1Load(wh, trip, load.CommandId, ct));
                Assert.Equal(beforeFault, await Digest(connectionString));
                steps.Add(new { rollbackSqlError = fault.Number, beforeFault, afterFault = await Digest(connectionString) });
            }
            finally { await db.ExecuteAsync(new CommandDefinition("DROP TRIGGER dbo.TR_B01B_TestLoadRollback;", cancellationToken: ct)); }

            loadSource = Applied(await commands.LoadB01B(wh, load, ct));
            // New service instance, same owned database and original identity:
            // prove durable lookup/replay, not a claim of a real lost HTTP ACK.
            commands = new App01a2CommandService(new TenantConnections(cfg, new TestEnvironment()));
            Assert.Equal(loadSource, (await commands.OutcomeD1Load(wh, trip, load.CommandId, ct))?.SourceId);
            Assert.True((await commands.LoadB01B(wh, load, ct)).Replayed);
            Assert.Equal("CONFLICT", (await commands.LoadB01B(wh, load with { Lines = [new(right, 5, 3)] }, ct)).Status);
            Assert.Empty(await commands.LoadRightsD1(wh, trip, ct)); // legacy lane does not expose B lot rights
            await Checkpoint("B-partial-load", trip, vehicle, 6, 72000, 4, 48000, 4, 3, 5, 1, 4, 1, 3, 0, 0, 0, 0);
            var active = (await commands.BReadinessC3(wh, warehouse, trip, ct))!;
            Assert.False(active.BWriteEnabled);
            Assert.Equal("PRESENT", Assert.Single(active.Pairs).VehicleOpening);
            Assert.Equal(2m, Assert.Single(active.Pairs).PoolFree);
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.App02ActorRoleGrant SET IsActive=0
                WHERE TenantId=@Tenant AND ActorId=@WarehouseActor AND RoleCode='warehouse';
                """, new { Tenant = tenant, WarehouseActor }, cancellationToken: ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => commands.OutcomeD1Load(wh, trip, load.CommandId, ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => commands.LoadB01B(wh, load, ct));
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.App02ActorRoleGrant SET IsActive=1
                WHERE TenantId=@Tenant AND ActorId=@WarehouseActor AND RoleCode='warehouse';
                """, new { Tenant = tenant, WarehouseActor }, cancellationToken: ct));

            // D3 unload returns only the loaded 4; it releases all B quota 5.
            var unload = NewUnload(trip);
            // Real D3 fault after returned-lot and physical-ledger rows, during
            // quota release. No source, lot, pool, right or command may survive.
            string beforeReturnFault = await Digest(connectionString);
            await db.ExecuteAsync(new CommandDefinition($"""
                CREATE TRIGGER dbo.TR_B01B_TestReturnRollback ON dbo.D3BQuotaRelease AFTER INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS(SELECT 1 FROM inserted WHERE StockRightId='{right:D}')
                        THROW 51997,'B01B controlled D3 release rollback.',1;
                END;
                """, cancellationToken: ct));
            try
            {
                var fault = await Assert.ThrowsAsync<SqlException>(() => settlement.UnloadD3Async(wh, unload, ct));
                Assert.Equal(51997, fault.Number);
                Assert.Null(await settlement.D3Outcome(wh, trip, unload.ProducerId, unload.CommandId, ct));
                string afterReturnFault = await Digest(connectionString);
                Assert.Equal(beforeReturnFault, afterReturnFault);
                steps.Add(new { rollbackSqlError = fault.Number, beforeReturnFault, afterReturnFault });
            }
            finally { await db.ExecuteAsync(new CommandDefinition("DROP TRIGGER dbo.TR_B01B_TestReturnRollback;", cancellationToken: ct)); }
            unloadSource = Applied(await settlement.UnloadD3Async(wh, unload, ct));
            Assert.Equal(unloadSource, (await settlement.D3Outcome(wh, trip, unload.ProducerId, unload.CommandId, ct))?.SourceId);
            Assert.True((await settlement.UnloadD3Async(wh, unload, ct)).Replayed);
            Rejected(await settlement.UnloadD3Async(wh, NewUnload(trip), ct));
            await Checkpoint("B-return-and-release", trip, vehicle, 10, 120000, 0, 0, 3, 3, 5, 1, 4, 1, 3, 1, 3, 5, 1);
            var report = await settlement.D3Report(wh, trip, ct);
            Assert.Equal(0m, report.BQuota);
            Assert.Equal(3m, report.AHold);
            Assert.Equal(0m, report.TripQty);
            Assert.Equal(0m, report.TripCost);
            Assert.Equal(0m, report.ArA + report.ArB + report.Cogs + report.Custody + report.Fund);
            // New trip can allocate the released lots again, without a
            // vehicle opening; then release quota-only in the D3 transaction.
            var restored = (await commands.BReadinessC3(wh, warehouse, quotaOnlyTrip, ct))!;
            var pair = Assert.Single(restored.Pairs);
            Assert.Equal(7m, pair.PoolFree);
            Assert.Equal(7m, pair.EligibleFree);
            Assert.Equal(1m, pair.Lots.Single(l => l.Code == "EARLY").FreeQuantity);
            Assert.Equal(6m, pair.Lots.Single(l => l.Code == "LATE").FreeQuantity);
            Assert.Equal("MISSING", pair.VehicleOpening);
            var only = NewQuota(quotaOnlyTrip, warehouse, sku, 5);
            Guid onlySource = Applied(await commands.GrantB01BQuota(wh, only, ct));
            var onlyUnload = NewUnload(quotaOnlyTrip);
            Guid onlyReturn = Applied(await settlement.UnloadD3Async(wh, onlyUnload, ct));
            await Checkpoint("B-quota-only-exit", quotaOnlyTrip, quotaOnlyVehicle, 10, 120000, null, null, 3, 3, 5, 1, 4, 0, 0, 0, 0, 5, 5);
            // Expired returned EARLY remains physical/free but ceases to be
            // eligible. The independent raw balances and lot IDs are retained.
            await File.WriteAllTextAsync(clock, ClockExpired, ct);
            var (newTrip, _) = await PrepareTrip(db, tenant, "B01B-T4", new DateTime(2026, 11, 25));
            var expiry = Assert.Single((await commands.BReadinessC3(wh, warehouse, newTrip, ct))!.Pairs);
            Assert.Equal(7m, expiry.PoolFree);
            Assert.Equal(6m, expiry.EligibleFree);
            Assert.Equal(0m, expiry.Lots.Single(l => l.Code == "EARLY").EligibleQuantity);
            Assert.Equal(1m, expiry.Lots.Single(l => l.Code == "EARLY").FreeQuantity);
            Rejected(await commands.GrantB01BQuota(wh, NewQuota(newTrip, warehouse, sku, 7), ct));
            var e4Commands=E4OrdinaryCommands(scratch,clock);
            await E4EligibilityDenied(e4Commands,db,tenant,connectionString,peerConnection,wh,"partial-expiry",
                newTrip,warehouse,sku,7,()=>E4ExpiryFacts(db,tenant,warehouse,sku,new DateTime(2026,11,25)),
                [10,120000,10,3,7,6,1],e4ExpiryProofs);
            Rejected(await commands.GrantB01BQuota(wh, NewQuota(quotaOnlyTrip, warehouse, sku, 1), ct));

            // Actual full-load D3 path after the very lot on the vehicle
            // expires. Preserve returned quantity and value, not sellability.
            Guid expiredTripVehicle = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT VehicleLocationId FROM dbo.Trip WHERE TenantId=@Tenant AND Id=@Trip",
                new { Tenant = tenant, Trip = newTrip }, cancellationToken: ct));
            var fullQuota = NewQuota(newTrip, warehouse, sku, 6);
            Guid fullQuotaSource = Applied(await commands.GrantB01BQuota(wh, fullQuota, ct));
            Guid fullRight = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT r.Id FROM dbo.StockRight r JOIN dbo.BusinessSourceLine l
                    ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind='B';
                """, new { Tenant = tenant, Source = fullQuotaSource }, cancellationToken: ct));
            Assert.Equal("APPLIED", (await commands.OpenB01BVehicle(wh, new(Guid.NewGuid(), newTrip, fullRight, true), ct)).Status);
            Guid fullLoadSource = Applied(await commands.LoadB01B(wh, new(Guid.NewGuid(), newTrip, [new(fullRight, 6, 6)]), ct));
            await Checkpoint("B-full-load", newTrip, expiredTripVehicle, 4, 48000, 6, 72000, 3, 3, 6, 0, 6, 0, 6, 0, 0, 0, 0);
            await File.WriteAllTextAsync(clock, "2026-12-01T01:00:00.0000000Z", ct);
            Guid expiredReturn = Applied(await settlement.UnloadD3Async(wh, NewUnload(newTrip), ct));
            await Checkpoint("B-full-expired-return", newTrip, expiredTripVehicle, 10, 120000, 0, 0, 3, 3, 6, 0, 6, 0, 6, 0, 6, 6, 0);
            var (afterExpiryTrip, _) = await PrepareTrip(db, tenant, "B01B-T5", new DateTime(2026, 12, 1));
            var expiredPair = Assert.Single((await commands.BReadinessC3(wh, warehouse, afterExpiryTrip, ct))!.Pairs);
            Assert.Equal(7m, expiredPair.PoolFree);
            Assert.Equal(0m, expiredPair.EligibleFree);
            Rejected(await commands.GrantB01BQuota(wh, NewQuota(afterExpiryTrip, warehouse, sku, 1), ct));
            await E4EligibilityDenied(e4Commands,db,tenant,connectionString,peerConnection,wh,"full-expiry",
                afterExpiryTrip,warehouse,sku,1,()=>E4ExpiryFacts(db,tenant,warehouse,sku,new DateTime(2026,12,1)),
                [10,120000,10,3,7,0,7],e4ExpiryProofs);
            steps.Add(new { fullQuotaSource, fullRight, fullLoadSource, expiredReturn,
                returnedAfterExpiryFree = expiredPair.PoolFree, returnedAfterExpiryEligible = expiredPair.EligibleFree });
            peerAfter = await Digest(peerConnection);
            Assert.Equal(peerBefore, peerAfter);
            steps.Add(new { onlySource, onlyReturn, loadSource, unloadSource, expiryFree = expiry.PoolFree,
                expiryEligible = expiry.EligibleFree, report.TripStatus, report.AHold, report.BQuota });
            completed = true;
            
            async Task Checkpoint(string stage, Guid stageTrip, Guid stageVehicle, decimal mainQ, decimal mainV,
                decimal? vehicleQ, decimal? vehicleV, decimal allocated, decimal aHeld, decimal bGranted,
                decimal heldEarly, decimal heldLate, decimal loadedEarly, decimal loadedLate,
                decimal returnEarly, decimal returnLate, decimal released, decimal neverLoaded)
            {
                var actual = await ReadOracle(connectionString, tenant, warehouse, sku, stageTrip, stageVehicle);
                decimal?[] expected = [mainQ, mainV, vehicleQ, vehicleV, mainQ, allocated, mainQ - allocated,
                    aHeld, bGranted, heldEarly, heldLate, loadedEarly, loadedLate, returnEarly, returnLate,
                    released, neverLoaded, 0, 0, 0];
                for (int i = 0; i < Columns.Length; i++)
                    comparisons.Add(new(stage, Columns[i], expected[i], actual[i],
                        actual[i].HasValue && expected[i].HasValue ? actual[i] - expected[i] : null));
                Assert.Equal(expected, actual);
            }
        }
        finally
        {
            // Retain partial actual comparisons even on a failed assertion.
            // Existing Full CI uploads TestResults recursively.
            await WriteE4Eligibility(scratch,tenant,"expiry",completed,e4ExpiryProofs);
            await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory, $"b01b-{tenant}-journey",
                new
                {
                    schema = "DEV_B01B_SQL_JOURNEY_V1", scope = "INTERNAL_SERVICE_SQL_ONLY",
                    tenant, fixtureNonce = scratch.Nonce, sourceHeadSha = FailureDiagnostics.Sha(
                        Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    sku, warehouse, trip, vehicle, quotaSource, loadSource, unloadSource,
                    peerBefore, peerAfter, completed, comparisons, steps
                }, CancellationToken.None);
            File.Delete(clock);
            Directory.Delete(directory);
        }
    }

    private sealed record Comparison(string Stage, string Metric, decimal? Expected, decimal? Actual, decimal? Difference);
    private static readonly string[] Columns =
    [
        "mainQ", "mainV", "vehicleQ", "vehicleV", "poolQ", "allocated", "free",
        "aRemainingAllTrips", "bGrantedTrip", "bHoldEarly", "bHoldLate", "bLoadEarly", "bLoadLate",
        "bReturnEarly", "bReturnLate", "released", "neverLoaded", "saleRows", "arRows", "financialEffects"
    ];

    private async Task<decimal?[]> ReadOracle(string cs, string tenant, Guid warehouse, Guid sku, Guid trip, Guid vehicle)
    {
        await using var db = new SqlConnection(cs);
        var row = (IDictionary<string, object>)await db.QuerySingleAsync(new CommandDefinition("""
            SELECT m.OnHandBaseQuantity AS mainQ,m.OnHandCostAmount AS mainV,
                v.OnHandBaseQuantity AS vehicleQ,v.OnHandCostAmount AS vehicleV,
                p.OnHandBaseQuantity AS poolQ,p.AllocatedBaseQuantity AS allocated,
                p.OnHandBaseQuantity-p.AllocatedBaseQuantity AS free,
                COALESCE((SELECT SUM(GrantedBaseQuantity-ConsumedBaseQuantity-ReleasedBaseQuantity)
                    FROM dbo.StockRight WHERE TenantId=@Tenant AND SkuId=@Sku AND RightKind='A'),0) AS aRemainingAllTrips,
                COALESCE((SELECT SUM(GrantedBaseQuantity) FROM dbo.StockRight
                    WHERE TenantId=@Tenant AND TripId=@Trip AND SkuId=@Sku AND RightKind='B'),0) AS bGrantedTrip,
                COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotHold h JOIN dbo.StockRight r
                    ON r.TenantId=h.TenantId AND r.Id=h.StockRightId
                    JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                    WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='EARLY'),0) AS bHoldEarly,
                COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotHold h JOIN dbo.StockRight r
                    ON r.TenantId=h.TenantId AND r.Id=h.StockRightId
                    JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                    WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='LATE'),0) AS bHoldLate,
                COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotLoad h JOIN dbo.TripManifestLine r
                    ON r.TenantId=h.TenantId AND r.Id=h.ManifestLineId
                    JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                    WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='EARLY'),0) AS bLoadEarly,
                COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotLoad h JOIN dbo.TripManifestLine r
                    ON r.TenantId=h.TenantId AND r.Id=h.ManifestLineId
                    JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                    WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='LATE'),0) AS bLoadLate,
                COALESCE((SELECT SUM(h.Quantity) FROM dbo.App03LotUnload h JOIN dbo.TripManifestLine r
                    ON r.TenantId=h.TenantId AND r.Id=h.ManifestLineId
                    JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                    WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='EARLY'),0) AS bReturnEarly,
                COALESCE((SELECT SUM(h.Quantity) FROM dbo.App03LotUnload h JOIN dbo.TripManifestLine r
                    ON r.TenantId=h.TenantId AND r.Id=h.ManifestLineId
                    JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                    WHERE r.TenantId=@Tenant AND r.TripId=@Trip AND r.SkuId=@Sku AND r.RightKind='B' AND l.Code='LATE'),0) AS bReturnLate,
                COALESCE((SELECT SUM(ReleasedBaseQuantity) FROM dbo.D3BQuotaRelease
                    WHERE TenantId=@Tenant AND TripId=@Trip AND SkuId=@Sku),0) AS released,
                COALESCE((SELECT SUM(NeverLoadedBaseQuantity) FROM dbo.D3BQuotaRelease
                    WHERE TenantId=@Tenant AND TripId=@Trip AND SkuId=@Sku),0) AS neverLoaded,
                (SELECT COUNT(*) FROM dbo.SaleDelivery WHERE TenantId=@Tenant) AS saleRows,
                (SELECT COUNT(*) FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant) AS arRows,
                (SELECT COUNT(*) FROM dbo.LedgerEffect WHERE TenantId=@Tenant
                    AND LedgerKind NOT IN ('PHYSICAL_STOCK','RIGHT_A','RIGHT_B','RIGHT_B_RELEASED')) AS financialEffects
            FROM dbo.PhysicalStockBalance m
            JOIN dbo.StockPool p ON p.TenantId=m.TenantId AND p.StockLocationId=m.StockLocationId AND p.SkuId=m.SkuId
            LEFT JOIN dbo.PhysicalStockBalance v ON v.TenantId=m.TenantId AND v.StockLocationId=@Vehicle AND v.SkuId=m.SkuId
            WHERE m.TenantId=@Tenant AND m.StockLocationId=@Warehouse AND m.SkuId=@Sku;
            """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku, Trip = trip, Vehicle = vehicle },
            cancellationToken: ct));
        return Columns.Select(name => row[name] is null or DBNull ? (decimal?)null : Convert.ToDecimal(row[name])).ToArray();
    }

    private async Task<(Guid Trip, Guid Vehicle)> PrepareTrip(SqlConnection db, string tenant, string code,
        DateTime day, bool assign = true)
    {
        var trip = Guid.NewGuid();
        var vehicle = Guid.NewGuid();
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.StockLocation(Id,TenantId,Code,Kind) VALUES(@Vehicle,@Tenant,@VehicleCode,'VEHICLE');
            INSERT dbo.Trip(Id,TenantId,Code,BusinessDate,VehicleLocationId)
                VALUES(@Trip,@Tenant,@Code,@Day,@Vehicle);
            IF @Assign=1
            BEGIN
                INSERT dbo.C3TripWriter(TenantId,TripId,ActorId) VALUES(@Tenant,@Trip,@WarehouseActor);
                INSERT dbo.C4DeliveryWriter(TenantId,TripId,ActorId) VALUES(@Tenant,@Trip,@SalesActor);
                INSERT dbo.D3CashierTrip(TenantId,TripId,ActorId) VALUES(@Tenant,@Trip,@CashierActor);
            END;
            """, new { Tenant = tenant, Trip = trip, Vehicle = vehicle, Code = code, Day = day,
            VehicleCode = code + "-V", Assign = assign, WarehouseActor, SalesActor, CashierActor },
            cancellationToken: ct));
        return (trip, vehicle);
    }

    private async Task<string> Digest(string cs)
    {
        await using var db = new SqlConnection(cs);
        var rows = new List<string>();
        // Fixed table set, independent SQL serialization; compare business
        // rows only, not operational metadata or the injected trigger itself.
        foreach (string table in new[] { "Customer", "Sku", "StockLocation", "Trip", "AOrder", "AOrderLine",
            "C1Command", "BusinessCommand", "BusinessSource", "BusinessSourceLine", "LedgerEffect",
            "StockPool", "StockRight", "AReservation", "BQuota", "PhysicalStockOpening", "PhysicalStockBalance",
            "PhysicalStockMovement", "TripManifest", "TripManifestLine", "F03Lot", "F03LotHold", "F03LotLoad",
            "App03GoodsReceipt", "App03GoodsReceiptLine", "App03LotUnload", "D3BQuotaRelease", "D3TripUnload",
            "D3TripUnloadLine", "SaleDelivery", "ReceivableOpenItem" })
        {
            string key = await db.QuerySingleAsync<string>(new CommandDefinition("""
                SELECT STRING_AGG(QUOTENAME(c.name),',') WITHIN GROUP(ORDER BY ic.key_ordinal)
                FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
                JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                WHERE i.object_id=OBJECT_ID(@Name) AND i.is_primary_key=1 AND ic.key_ordinal>0;
                """, new { Name = "dbo." + table }, cancellationToken: ct));
            string json = string.Concat(await db.QueryAsync<string>(new CommandDefinition(
                $"SELECT * FROM dbo.[{table}] ORDER BY {key} FOR JSON PATH, INCLUDE_NULL_VALUES",
                cancellationToken: ct)));
            rows.Add(table + ":" + json);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", rows))));
    }

    private static IConfigurationRoot Configuration(SqlScratchFixture scratch, string clock)
    {
        var values = new Dictionary<string, string?>
        {
            ["SyntheticAuth:Enabled"] = "true",
            ["App02C1:Nonce"] = scratch.Nonce,
            ["App02C2:DedicatedRuntime"] = "true",
            ["App02C6:ClockFile"] = clock,
            ["App03:Profile"] = App03A1Profile.SuccessorName,
            ["App03:DayBootstrap"] = App03A1Profile.DayBootstrapVersion,
            ["App03:Workspace"] = "true",
            ["App03:B01BVerifier"] = "true",
            ["App02D4:Profile"] = "D4-v0.1",
            ["TenantDatabases:tenant-a"] = scratch.TenantAConnectionString,
            ["TenantDatabases:tenant-b"] = scratch.TenantBConnectionString
        };
        foreach (int i in Enumerable.Range(1, 5)) values[$"App02C{i}:Enabled"] = "true";
        foreach (int i in Enumerable.Range(1, 4)) values[$"App02D{i}:Enabled"] = "true";
        foreach (int i in new[] { 1, 2, 3, 4, 5, 6, 7, 8 }) values[$"DevF{i:00}:Enabled"] = "true";
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static ClaimsPrincipal Principal(string tenant, string actor, string role) => new(new ClaimsIdentity(
        [new("tenant_id", tenant), new("actor_id", actor), new("sub", actor), new("producer_id", actor),
            new("synthetic_role", role)], "B01B-internal-test"));

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "IntegrationTest";
        public string ApplicationName { get; set; } = "B01B-verifier";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static GrantBQuotaCommand NewQuota(Guid trip, Guid warehouse, Guid sku, decimal quantity) =>
        new(WarehouseActor, Guid.NewGuid().ToString("N"), "B01B-Q-" + Guid.NewGuid().ToString("N"),
            trip, warehouse, sku, quantity);

    private static D3UnloadInput NewUnload(Guid trip) => new(WarehouseActor, Guid.NewGuid().ToString("N"),
        "B01B-U-" + Guid.NewGuid().ToString("N"), trip);

    private static Guid Applied(C1Outcome outcome)
    {
        Assert.Equal("APPLIED", outcome.Code);
        return Assert.IsType<Guid>(outcome.Id);
    }

    private static Guid Applied(BusinessCommandOutcome outcome)
    {
        Assert.Equal("APPLIED", outcome.Status);
        return Assert.IsType<Guid>(outcome.SourceId);
    }

    private static void Rejected(BusinessCommandOutcome outcome, string? reason = null)
    {
        Assert.Equal("REJECTED", outcome.Status);
        if (reason is not null) Assert.Equal(reason, outcome.ReasonCode);
    }
}
