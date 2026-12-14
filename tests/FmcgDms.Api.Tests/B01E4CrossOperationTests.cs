using System.Security.Claims;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    // Separate continuation after the original 160-cell competition and replay
    // oracle. Real ordinary service commands, controlled transaction-owned SQL
    // gate, independent DMV observer and fixed SQL before/after cells.
    private async Task VerifyE4CrossOperations(App01a2CommandService commands, App02c1Service c1,
        App01dCashierUnloadService settlement, SqlConnection db, string tenant, string cs, string peer,
        ClaimsPrincipal sales, ClaimsPrincipal wh, Guid customer, Guid warehouse, Guid sku,
        Guid originalTrip, Guid originalVehicle, Guid originalRight, Guid originalASource,
        B01E4HeldRow originalA, string peerBefore, List<object> rows, List<GateObservation> waits)
    {
        const string reserveActor="e4-cross-allocator", receiptActor="e4-cross-receiver";
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy)
            VALUES(@Tenant,@ReserveActor,'warehouse',1,'B01E4-scratch'),
                  (@Tenant,@ReceiptActor,'warehouse',1,'B01E4-scratch')
            """,new {Tenant=tenant,ReserveActor=reserveActor,ReceiptActor=receiptActor},cancellationToken:ct));
        var allocator=Principal(tenant,reserveActor,"warehouse");
        var receiver=Principal(tenant,receiptActor,"warehouse");
        var day=new DateTime(2026,11,23);
        var (raceTrip,raceVehicle)=await PrepareTrip(db,tenant,"E4-CROSS-ALLOC",day);
        Guid selection=Applied(await c1.SelectAddress(sales,new(Guid.NewGuid(),customer,null,null,null,
            new C1Address("VN","HN","DEV","03 E4 cross","Receiver")),ct));
        Guid order=Applied(await commands.DraftC2(sales,new(Guid.NewGuid(),customer,raceTrip,selection,[new(sku,2)]),ct));
        Guid confirm=Applied(await commands.ConfirmC2(sales,new(Guid.NewGuid(),order),ct));
        Guid line=await db.QuerySingleAsync<Guid>(new CommandDefinition(
            "SELECT Id FROM dbo.AOrderLine WHERE TenantId=@Tenant AND AOrderId=@Order",
            new {Tenant=tenant,Order=order},cancellationToken:ct));
        var reserve=new C2ReserveInput(Guid.NewGuid(),order,line,warehouse,2,confirm);
        var quota=new B01OwnerQuotaInput(Guid.NewGuid(),raceTrip,warehouse,sku,2);
        decimal?[] newBefore=[10,120000,null,null,10,8,2,3,0,0,0,0,0,0,0,0,0,0,0,0];
        var before=await ReadOracle(cs,tenant,warehouse,sku,raceTrip,raceVehicle);
        Assert.Equal(newBefore,before);
        Task<BusinessCommandOutcome>? aTask=null,bTask=null;
        await AtGate("E4-A-reserve-vs-B-quota",cs,tenant,waits,
            [()=>aTask=commands.ReserveC2(allocator,reserve,ct),
             ()=>bTask=commands.GrantOwnerB01Quota(wh,quota,ct)],[1,2]);
        var aResult=await aTask!;
        var bResult=await bTask!;
        Assert.Single(new[]{aResult,bResult},x=>x.Status=="APPLIED");
        bool aWins=aResult.Status=="APPLIED";
        var rejected=aWins?bResult:aResult;
        Rejected(rejected);
        Assert.Null(rejected.SourceId);
        Guid winningSource=Applied(aWins?aResult:bResult);
        var after=await ReadOracle(cs,tenant,warehouse,sku,raceTrip,raceVehicle);
        decimal?[] expected=aWins
            ? [10,120000,null,null,10,10,0,5,0,0,0,0,0,0,0,0,0,0,0,0]
            : [10,120000,null,null,10,10,0,3,2,0,2,0,0,0,0,0,0,0,0,0];
        var sourceCounts=await SourceCounts(reserve.CommandId,quota.CommandId);
        var holds=(await db.QueryAsync<B01E4HeldRow>(new CommandDefinition("""
            SELECT r.Id AS RightId,h.LotId,l.Code,h.Quantity FROM dbo.StockRight r
            JOIN dbo.BusinessSourceLine s ON s.TenantId=r.TenantId AND s.Id=r.BusinessSourceLineId
            JOIN dbo.F03LotHold h ON h.TenantId=r.TenantId AND h.StockRightId=r.Id
            JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
            WHERE r.TenantId=@Tenant AND s.BusinessSourceId=@Source
            """,new {Tenant=tenant,Source=winningSource},cancellationToken:ct))).ToArray();
        rows.Add(new {stage="reserve-vs-quota",raceTrip,raceVehicle,warehouse,sku,quantity=2,
            reserveCommandId=reserve.CommandId,quotaCommandId=quota.CommandId,aResult,bResult,winningSource,
            before,after,sourceCounts,holds});
        Assert.Equal(expected,after);
        Assert.Equal(aWins?new[]{1,0}:new[]{0,1},sourceCounts);
        var newHold=Assert.Single(holds);
        Assert.Equal("LATE",newHold.Code);
        Assert.Equal(2m,newHold.Quantity);

        var originalBefore=await ReadOracle(cs,tenant,warehouse,sku,originalTrip,originalVehicle);
        Assert.Equal(new decimal?[]{10,120000,null,null,10,10,0,aWins?5:3,5,1,4,0,0,0,0,0,0,0,0,0},originalBefore);
        var open=new B01BOpenVehicleInput(Guid.NewGuid(),originalTrip,originalRight,true);
        Assert.Equal("B_VEHICLE_OPENED",(await commands.OpenB01BVehicle(wh,open,ct,owner:true)).OutcomeCode);
        var loadBefore=await ReadOracle(cs,tenant,warehouse,sku,originalTrip,originalVehicle);
        Assert.Equal(new decimal?[]{10,120000,0,0,10,10,0,aWins?5:3,5,1,4,0,0,0,0,0,0,0,0,0},loadBefore);
        var load=new C3LoadInput(Guid.NewGuid(),originalTrip,[new(originalRight,5,2)]);
        var receipt=Inbound(warehouse,sku,"E4-CROSS-RECEIPT");
        Task<BusinessCommandOutcome>? loadTask=null;
        Task<App03ReceiptOutcome>? receiptTask=null;
        await AtGate("E4-B-load-vs-receipt",cs,tenant,waits,
            [()=>loadTask=commands.LoadB01B(wh,load,ct,owner:true),
             ()=>receiptTask=c1.PostReceipt(receiver,receipt,ct)],[1,2]);
        var loadResult=await loadTask!;
        var receiptResult=await receiptTask!;
        Guid loadSource=Applied(loadResult);
        Assert.Equal("APPLIED",receiptResult.Code);
        var loadAfter=await ReadOracle(cs,tenant,warehouse,sku,originalTrip,originalVehicle);
        var receiptFacts=await db.QuerySingleAsync<(decimal Quantity,decimal Cost)>(new CommandDefinition("""
            SELECT SUM(x.Quantity), SUM(x.CostAmount)
            FROM dbo.App03GoodsReceiptLine x
            JOIN dbo.F03Lot l ON l.TenantId=x.TenantId AND l.Id=x.LotId
            WHERE x.TenantId=@Tenant AND x.SkuId=@Sku AND x.LocationId=@Warehouse AND l.Code='THIRD'
            """,new {Tenant=tenant,Sku=sku,Warehouse=warehouse},cancellationToken:ct));
        rows.Add(new {stage="load-vs-receipt",trip=originalTrip,vehicle=originalVehicle,right=originalRight,
            loadCommandId=load.CommandId,receiptCommandId=receipt.CommandId,loadSource,receiptSource=receiptResult.Id,
            loadResult,receiptCode=receiptResult.Code,before=loadBefore,after=loadAfter,
            receiptQuantity=receiptFacts.Quantity,receiptCost=receiptFacts.Cost});
        Assert.Equal(new decimal?[]{10,120000,2,24000,10,8,2,aWins?5:3,5,1,4,1,1,0,0,0,0,0,0,0},loadAfter);
        Assert.Equal(2m,receiptFacts.Quantity);
        Assert.Equal(24000m,receiptFacts.Cost);

        // Two serializations of load vs D3 with the same writer. The first
        // holds its role key and waits on the shared application gate; the
        // second waits on that key. Free THIRD capacity is exactly restored.
        foreach (bool loadFirst in new[]{true,false})
        {
            string direction=loadFirst?"load-first":"D3-first";
            var (exitTrip,exitVehicle)=await PrepareTrip(db,tenant,loadFirst?"E4-EXIT-L":"E4-EXIT-D",day);
            var grant=new B01OwnerQuotaInput(Guid.NewGuid(),exitTrip,warehouse,sku,2);
            Guid grantSource=Applied(await commands.GrantOwnerB01Quota(wh,grant,ct));
            Guid exitRight=await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT r.Id FROM dbo.StockRight r JOIN dbo.BusinessSourceLine s
                    ON s.TenantId=r.TenantId AND s.Id=r.BusinessSourceLineId
                WHERE r.TenantId=@Tenant AND s.BusinessSourceId=@Source AND r.RightKind='B'
                """,new {Tenant=tenant,Source=grantSource},cancellationToken:ct));
            Assert.Equal("APPLIED",(await commands.OpenB01BVehicle(wh,
                new(Guid.NewGuid(),exitTrip,exitRight,true),ct,owner:true)).Status);
            var exitBefore=await ReadOracle(cs,tenant,warehouse,sku,exitTrip,exitVehicle);
            Assert.Equal(new decimal?[]{10,120000,0,0,10,10,0,aWins?5:3,2,0,0,0,0,0,0,0,0,0,0,0},exitBefore);
            var exitLoad=new C3LoadInput(Guid.NewGuid(),exitTrip,[new(exitRight,2,2)]);
            var unload=NewUnload(exitTrip);
            Task<BusinessCommandOutcome>? exitLoadTask=null,unloadTask=null;
            Func<Task> startLoad=()=>exitLoadTask=commands.LoadB01B(wh,exitLoad,ct,owner:true);
            Func<Task> startUnload=()=>unloadTask=settlement.UnloadD3Async(wh,unload,ct);
            await AtGate("E4-"+direction+"-B-load-vs-D3",cs,tenant,waits,
                loadFirst?[startLoad,startUnload]:[startUnload,startLoad],[1,1]);
            var exitLoadResult=await exitLoadTask!;
            var unloadResult=await unloadTask!;
            Guid returnSource=Applied(unloadResult);
            var exitAfter=await ReadOracle(cs,tenant,warehouse,sku,exitTrip,exitVehicle);
            var lotFacts=await db.QuerySingleAsync<(decimal Held,decimal Loaded,decimal Returned)>(new CommandDefinition("""
                SELECT
                    COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotHold h JOIN dbo.F03Lot l
                        ON l.TenantId=h.TenantId AND l.Id=h.LotId
                        WHERE h.TenantId=@Tenant AND h.StockRightId=@Right AND l.Code='THIRD'),0),
                    COALESCE((SELECT SUM(h.Quantity) FROM dbo.F03LotLoad h JOIN dbo.TripManifestLine m
                        ON m.TenantId=h.TenantId AND m.Id=h.ManifestLineId JOIN dbo.F03Lot l
                        ON l.TenantId=h.TenantId AND l.Id=h.LotId
                        WHERE m.TenantId=@Tenant AND m.StockRightId=@Right AND l.Code='THIRD'),0),
                    COALESCE((SELECT SUM(h.Quantity) FROM dbo.App03LotUnload h JOIN dbo.TripManifestLine m
                        ON m.TenantId=h.TenantId AND m.Id=h.ManifestLineId JOIN dbo.F03Lot l
                        ON l.TenantId=h.TenantId AND l.Id=h.LotId
                        WHERE m.TenantId=@Tenant AND m.StockRightId=@Right AND l.Code='THIRD'),0)
                """,new {Tenant=tenant,Right=exitRight},cancellationToken:ct));
            string beforeReplay=await Digest(cs);
            var replay=await settlement.UnloadD3Async(wh,unload,ct);
            string afterReplay=await Digest(cs);
            rows.Add(new {stage=direction,exitTrip,exitVehicle,exitRight,grantSource,returnSource,
                grantCommandId=grant.CommandId,loadCommandId=exitLoad.CommandId,unloadCommandId=unload.CommandId,
                exitLoadResult,unloadResult,before=exitBefore,after=exitAfter,
                lotFacts=new {lotFacts.Held,lotFacts.Loaded,lotFacts.Returned},
                replaySource=replay.SourceId,replay.Replayed,beforeReplay,afterReplay});
            if(loadFirst) Assert.Equal("APPLIED",exitLoadResult.Status);
            else { Rejected(exitLoadResult,"TRIP_NOT_PREPARED"); Assert.Null(exitLoadResult.SourceId); }
            Assert.Equal(new decimal?[]{10,120000,0,0,10,8,2,aWins?5:3,2,0,0,0,0,0,0,2,loadFirst?0:2,0,0,0},exitAfter);
            Assert.Equal((2m,loadFirst?2m:0m,loadFirst?2m:0m),lotFacts);
            Assert.True(replay.Replayed);
            Assert.Equal(returnSource,replay.SourceId);
            Assert.Equal(beforeReplay,afterReplay);
        }
        var aAfter=await db.QuerySingleAsync<B01E4HeldRow>(new CommandDefinition("""
            SELECT r.Id AS RightId,h.LotId,l.Code,h.Quantity FROM dbo.StockRight r
            JOIN dbo.BusinessSourceLine s ON s.TenantId=r.TenantId AND s.Id=r.BusinessSourceLineId
            JOIN dbo.F03LotHold h ON h.TenantId=r.TenantId AND h.StockRightId=r.Id
            JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
            WHERE r.TenantId=@Tenant AND s.BusinessSourceId=@Source AND r.RightKind='A'
            """,new {Tenant=tenant,Source=originalASource},cancellationToken:ct));
        string peerAfter=await B01DSaleDigest(peer);
        rows.Add(new {stage="preservation",aBefore=originalA,aAfter,peerBefore,peerAfter});
        Assert.Equal(originalA,aAfter);
        Assert.Equal(peerBefore,peerAfter);

        async Task<int[]> SourceCounts(params Guid[] ids)
        {
            var values=new List<int>();
            foreach(Guid id in ids)
                values.Add(await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT COUNT(*) FROM dbo.BusinessSource s JOIN dbo.BusinessCommand c
                        ON c.TenantId=s.TenantId AND c.Id=s.BusinessCommandId
                    WHERE c.TenantId=@Tenant AND c.CommandId=@Command
                    """,new {Tenant=tenant,Command=id.ToString("N")},cancellationToken:ct)));
            return values.ToArray();
        }
    }
}
