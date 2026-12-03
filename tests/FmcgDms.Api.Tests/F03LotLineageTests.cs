using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

[Collection("SqlScratch")]
public sealed class F03LotLineageTests
{
    [Fact]
    public async Task Typed_read_proof_rejects_wrong_A_trip_and_cross_right_B_load()
    {
        // An independent, nonce-owned LocalDB pair. These are deliberate
        // relational verifier fixtures, not public B-lot admission evidence.
        await using var scratch = new SqlScratchFixture();
        await scratch.InitializeAsync();
        var ct = TestContext.Current.CancellationToken;
        foreach (var (tenant, connectionString) in new[]
        {
            ("tenant-a", scratch.TenantAConnectionString),
            ("tenant-b", scratch.TenantBConnectionString)
        })
        {
            ScratchMigrator.MigrateDevF03(connectionString, tenant, scratch.Nonce);
            await using var db = new SqlConnection(connectionString);
            await db.OpenAsync(ct);
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
            var ids = new
            {
                Tenant = tenant, Customer = Guid.NewGuid(), Ship = Guid.NewGuid(),
                Sku = Guid.NewGuid(), Warehouse = Guid.NewGuid(), Vehicle = Guid.NewGuid(),
                OtherVehicle = Guid.NewGuid(), Trip = Guid.NewGuid(), OtherTrip = Guid.NewGuid(),
                OrderA = Guid.NewGuid(), OrderOther = Guid.NewGuid(),
                LineA = Guid.NewGuid(), LineOther = Guid.NewGuid(),
                RightA = Guid.NewGuid(), RightB = Guid.NewGuid(),
                CommandA = Guid.NewGuid(), CommandB = Guid.NewGuid(), CommandLoad = Guid.NewGuid(),
                SourceA = Guid.NewGuid(), SourceB = Guid.NewGuid(), SourceLoad = Guid.NewGuid(),
                SourceLineA = Guid.NewGuid(), SourceLineB = Guid.NewGuid(), SourceLineLoad = Guid.NewGuid(),
                LotA = Guid.NewGuid(), LotB = Guid.NewGuid(),
                Manifest = Guid.NewGuid(), ManifestLine = Guid.NewGuid()
            };
            Task<int> Exec(string sql) => db.ExecuteAsync(new CommandDefinition(sql, ids, tx, cancellationToken: ct));
            Task<bool> Valid() => F03LotLineage.ValidWarehousePair(db, tx, tenant, ids.Warehouse, ids.Sku,
                successor: false, ct: ct);
            await Exec("""
                INSERT dbo.Customer(Id,TenantId,Code,Name) VALUES(@Customer,@Tenant,'B01A-C','Lineage');
                INSERT dbo.ShipToSnapshot(Id,TenantId,CustomerId,DisplayName,Address)
                    VALUES(@Ship,@Tenant,@Customer,'Lineage','Lineage');
                INSERT dbo.Sku(Id,TenantId,Code,Name,BaseUom) VALUES(@Sku,@Tenant,'B01A-S','Lineage','EA');
                INSERT dbo.StockLocation(Id,TenantId,Code,Kind) VALUES
                    (@Warehouse,@Tenant,'B01A-W','WAREHOUSE'),
                    (@Vehicle,@Tenant,'B01A-V','VEHICLE'),
                    (@OtherVehicle,@Tenant,'B01A-V2','VEHICLE');
                INSERT dbo.Trip(Id,TenantId,Code,BusinessDate,VehicleLocationId) VALUES
                    (@Trip,@Tenant,'B01A-T',CONVERT(date,SYSUTCDATETIME()),@Vehicle),
                    (@OtherTrip,@Tenant,'B01A-T2',CONVERT(date,SYSUTCDATETIME()),@OtherVehicle);
                INSERT dbo.AOrder(Id,TenantId,OrderNumber,CustomerId,ShipToSnapshotId,TripId,BusinessDate) VALUES
                    (@OrderA,@Tenant,'B01A-O',@Customer,@Ship,@Trip,CONVERT(date,SYSUTCDATETIME())),
                    (@OrderOther,@Tenant,'B01A-O2',@Customer,@Ship,@OtherTrip,CONVERT(date,SYSUTCDATETIME()));
                INSERT dbo.AOrderLine(Id,TenantId,AOrderId,LineNumber,SkuId,BaseQuantity,UomCode,UomToBaseFactor,UnitPrice) VALUES
                    (@LineA,@Tenant,@OrderA,1,@Sku,3,'EA',1,15),
                    (@LineOther,@Tenant,@OrderOther,1,@Sku,3,'EA',1,15);
                INSERT dbo.BusinessCommand(Id,TenantId,ProducerId,CommandId,PayloadHashVersion,PayloadHash,ActorId,Status,OutcomeCode,CompletedAtUtc) VALUES
                    (@CommandA,@Tenant,'B01A-test',CONVERT(nvarchar(36),@CommandA),1,CONVERT(binary(32),0),'B01A-test','APPLIED','A_STOCK_RESERVED',SYSUTCDATETIME()),
                    (@CommandB,@Tenant,'B01A-test',CONVERT(nvarchar(36),@CommandB),1,CONVERT(binary(32),0),'B01A-test','APPLIED','B_QUOTA_GRANTED',SYSUTCDATETIME()),
                    (@CommandLoad,@Tenant,'B01A-test',CONVERT(nvarchar(36),@CommandLoad),1,CONVERT(binary(32),0),'B01A-test','APPLIED','MANIFEST_LOADED',SYSUTCDATETIME());
                INSERT dbo.C2CommandScope(TenantId,CommandRowId,RoleCode,D1GrantTripId,LoadTripId,IsD1Load) VALUES
                    (@Tenant,@CommandA,'warehouse',NULL,NULL,0),
                    (@Tenant,@CommandB,'warehouse',@Trip,NULL,0),
                    (@Tenant,@CommandLoad,'warehouse',NULL,@Trip,1);
                INSERT dbo.BusinessSource(Id,TenantId,BusinessCommandId,SourceKind,SourceNumber,ActorId,CustomerId,TripId,OccurredAtUtc) VALUES
                    (@SourceA,@Tenant,@CommandA,'STOCK_ALLOC','B01A-A','B01A-test',@Customer,@Trip,SYSUTCDATETIME()),
                    (@SourceB,@Tenant,@CommandB,'STOCK_ALLOC','B01A-B','B01A-test',NULL,@Trip,SYSUTCDATETIME()),
                    (@SourceLoad,@Tenant,@CommandLoad,'MANIFEST_LOAD','B01A-M','B01A-test',NULL,@Trip,SYSUTCDATETIME());
                INSERT dbo.BusinessSourceLine(Id,TenantId,BusinessSourceId,LineNumber,SkuId,BaseQuantity,Amount) VALUES
                    (@SourceLineA,@Tenant,@SourceA,1,@Sku,3,NULL),
                    (@SourceLineB,@Tenant,@SourceB,1,@Sku,3,NULL),
                    (@SourceLineLoad,@Tenant,@SourceLoad,1,@Sku,2,24000);
                INSERT dbo.StockRight(Id,TenantId,TripId,StockLocationId,SkuId,BusinessSourceLineId,RightKind,GrantedBaseQuantity) VALUES
                    (@RightA,@Tenant,@Trip,@Warehouse,@Sku,@SourceLineA,'A',3),
                    (@RightB,@Tenant,@Trip,@Warehouse,@Sku,@SourceLineB,'B',3);
                INSERT dbo.BQuota(Id,TenantId,StockRightId) VALUES(NEWID(),@Tenant,@RightB);
                INSERT dbo.LedgerEffect(Id,TenantId,BusinessSourceLineId,EffectKey,LedgerKind,CustomerId,SkuId,StockLocationId,QuantityDelta,AmountDelta) VALUES
                    (NEWID(),@Tenant,@SourceLineA,'RIGHT-ALLOCATED','RIGHT_A',@Customer,@Sku,@Warehouse,3,0),
                    (NEWID(),@Tenant,@SourceLineB,'RIGHT-ALLOCATED','RIGHT_B',NULL,@Sku,@Warehouse,3,0);
                INSERT dbo.F03Lot(TenantId,Id,SkuId,Code,ExpiresOn) VALUES
                    (@Tenant,@LotA,@Sku,'B01A-LA','2099-01-01'),
                    (@Tenant,@LotB,@Sku,'B01A-LB','2099-01-02');
                INSERT dbo.F03LotHold(TenantId,StockRightId,LotId,Quantity) VALUES
                    (@Tenant,@RightA,@LotA,3),(@Tenant,@RightB,@LotB,3);
                """);
            tx.Save("BeforeReservation");
            await Exec("""
                INSERT dbo.AReservation(Id,TenantId,StockRightId,AOrderLineId)
                VALUES(NEWID(),@Tenant,@RightA,@LineOther);
                """);
            Assert.False(await Valid()); // Same customer and SKU, wrong trip.
            tx.Rollback("BeforeReservation");
            await Exec("""
                INSERT dbo.AReservation(Id,TenantId,StockRightId,AOrderLineId)
                VALUES(NEWID(),@Tenant,@RightA,@LineA);
                """);
            Assert.True(await Valid()); // Positive A and B allocation, no manifests yet.
            await Exec("""
                INSERT dbo.TripManifest(Id,TenantId,ManifestNumber,TripId,WarehouseLocationId,VehicleLocationId,IsC3)
                    VALUES(@Manifest,@Tenant,'B01A-M',@Trip,@Warehouse,@Vehicle,1);
                INSERT dbo.TripManifestLine(Id,TenantId,TripManifestId,TripId,WarehouseLocationId,VehicleLocationId,
                    LineNumber,SkuId,StockRightId,RightKind,PlannedBaseQuantity,IsC3)
                    VALUES(@ManifestLine,@Tenant,@Manifest,@Trip,@Warehouse,@Vehicle,1,@Sku,@RightB,'B',2,1);
                UPDATE dbo.TripManifest SET Status='LOADED',LoadBusinessSourceId=@SourceLoad,LoadedAtUtc=SYSUTCDATETIME()
                    WHERE TenantId=@Tenant AND Id=@Manifest;
                UPDATE dbo.TripManifestLine SET LoadBusinessSourceId=@SourceLoad,LoadSourceLineId=@SourceLineLoad,
                    LoadedBaseQuantity=2,LoadedCostAmount=24000 WHERE TenantId=@Tenant AND Id=@ManifestLine;
                INSERT dbo.PhysicalStockMovement(Id,TenantId,TripManifestLineId,LoadSourceLineId,BaseQuantity,CostAmount)
                    VALUES(NEWID(),@Tenant,@ManifestLine,@SourceLineLoad,2,24000);
                INSERT dbo.LedgerEffect(Id,TenantId,BusinessSourceLineId,EffectKey,LedgerKind,SkuId,StockLocationId,QuantityDelta,AmountDelta) VALUES
                    (NEWID(),@Tenant,@SourceLineLoad,'PHYSICAL-OUT','PHYSICAL_STOCK',@Sku,@Warehouse,-2,-24000),
                    (NEWID(),@Tenant,@SourceLineLoad,'PHYSICAL-IN','PHYSICAL_STOCK',@Sku,@Vehicle,2,24000);
                """);
            Assert.False(await Valid()); // Missing B lot-load evidence.
            tx.Save("BeforeLotLoad");
            await Exec("""
                INSERT dbo.F03LotLoad(TenantId,ManifestLineId,LotId,Quantity)
                VALUES(@Tenant,@ManifestLine,@LotA,2);
                """);
            Assert.False(await Valid()); // A's held lot cannot prove B's load.
            tx.Rollback("BeforeLotLoad");
            await Exec("""
                INSERT dbo.F03LotLoad(TenantId,ManifestLineId,LotId,Quantity)
                VALUES(@Tenant,@ManifestLine,@LotB,2);
                """);
            Assert.True(await Valid()); // Exact B right/manifest/lot, movement and ledger.
            // B01B source-bound no-sale exit planner uses the same real
            // immutable right/load proof, but these remain relational fixtures.
            Assert.True(await B01BLotExit.IsTracked(db, tx, tenant, ids.RightB, ct));
            // The actual pre-Field migration profile must remain supported.
            // Positive consumption without its pricing schema cannot pass.
            Assert.Null(await db.ExecuteScalarAsync<int?>(new CommandDefinition(
                "SELECT OBJECT_ID(N'dbo.App03BSalePricing',N'U');", transaction: tx, cancellationToken: ct)));
            Assert.True(await B01BLotExit.ValidIssues(db, tx, tenant, ids.RightB, 0, ct));
            Assert.False(await B01BLotExit.ValidIssues(db, tx, tenant, ids.RightB, 1, ct));
            var exit = Assert.IsType<B01BLotExitItem[]>(await B01BLotExit.ReadPlan(
                db, tx, tenant, ids.Warehouse, ids.Sku, ids.RightB, 3, 2, false, ct));
            var lot = Assert.Single(exit);
            Assert.Equal(ids.LotB, lot.LotId);
            Assert.Equal(1m, lot.NeverLoaded);
            Assert.Equal(2m, lot.Returned);
            Assert.Null(await B01BLotExit.ReadPlan(db, tx, tenant, ids.Warehouse,
                ids.Sku, ids.RightA, 3, 2, false, ct));
            Assert.Null(await B01BLotExit.ReadPlan(db, tx, tenant, ids.Warehouse,
                ids.Sku, ids.RightB, 3, 1, false, ct));
            await tx.RollbackAsync(ct);
        }
    }
}
