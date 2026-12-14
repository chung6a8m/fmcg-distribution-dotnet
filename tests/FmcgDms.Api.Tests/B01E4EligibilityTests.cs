using System.Security.Claims;
using System.Security.Cryptography;
using Dapper;
using FmcgDms.Api.Persistence;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    // Reuse real business setup on nonce-owned scratch. The ordinary service
    // qualification flag is never used as an operator or product admission.
    private static App01a2CommandService E4OrdinaryCommands(SqlScratchFixture scratch,string clock)
    {
        var cfg=Configuration(scratch,clock);
        cfg["App03:B01BVerifier"]="false";
        cfg["App03:B01DVerifier"]="false";
        cfg[B01OwnerWarehouseAdmission.Key]=scratch.Nonce;
        cfg["App02D4:Nonce"]=scratch.Nonce;
        cfg["App02D4:PartnerKey"]=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        cfg["App02D4:Origin"]="http://127.0.0.1:51889";
        var connections=new TenantConnections(cfg,new TestEnvironment());
        Assert.True(connections.UsesOwnerB01Warehouse);
        Assert.False(connections.UsesB01BVerifier);
        Assert.False(connections.UsesB01DVerifier);
        return new App01a2CommandService(connections);
    }

    private async Task E4EligibilityDenied(App01a2CommandService commands,SqlConnection db,
        string tenant,string cs,string peer,ClaimsPrincipal wh,string stage,Guid trip,Guid warehouse,Guid sku,
        decimal quantity,Func<Task<decimal?[]>> read,decimal?[] expected,List<object> proofs)
    {
        var before=await read();
        Assert.Equal(expected,before);
        string beforeDigest=await DefensiveEffectDigest(cs),peerBefore=await B01DSaleDigest(peer);
        var input=new B01OwnerQuotaInput(Guid.NewGuid(),trip,warehouse,sku,quantity);
        var result=await commands.GrantOwnerB01Quota(wh,input,ct);
        var after=await read();
        string afterDigest=await DefensiveEffectDigest(cs),peerAfter=await B01DSaleDigest(peer);
        int sourceCount=await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM dbo.BusinessSource s JOIN dbo.BusinessCommand c
                ON c.TenantId=s.TenantId AND c.Id=s.BusinessCommandId
            WHERE c.TenantId=@Tenant AND c.CommandId=@Command
            """,new {Tenant=tenant,Command=input.CommandId.ToString("N")},cancellationToken:ct));
        proofs.Add(new {stage,tenant,input.CommandId,input.TripId,input.WarehouseId,input.SkuId,input.Quantity,
            result.Status,result.ReasonCode,result.SourceId,sourceCount,before,after,beforeDigest,afterDigest,peerBefore,peerAfter});
        Rejected(result,"B01B_QUOTA_NOT_ELIGIBLE");
        Assert.Null(result.SourceId);
        Assert.Equal(0,sourceCount);
        Assert.Equal(expected,after);
        Assert.Equal(beforeDigest,afterDigest);
        Assert.Equal(peerBefore,peerAfter);
    }

    private async Task VerifyE4PairNegatives(App01a2CommandService commands,App02c1Service c1,SqlConnection db,
        string tenant,string cs,string peer,ClaimsPrincipal sales,ClaimsPrincipal wh,Guid purchaseSku,List<object> proofs)
    {
        var (trip,_)=await PrepareTrip(db,tenant,"E4-PAIR-NEG",new DateTime(2026,11,23));
        Guid sku=Applied(await c1.CreateSku(sales,new(Guid.NewGuid(),"E4-PAIR-SKU","E4 eligibility pair","EA"),ct));
        Guid warehouse=Applied(await c1.SaveWarehouse(wh,new(Guid.NewGuid(),null,null,"E4-PAIR-MAIN"),ct));
        Task<decimal?[]> Facts()=>E4PairFacts(db,tenant,warehouse,sku);
        await E4EligibilityDenied(commands,db,tenant,cs,peer,wh,"unapproved-pair",trip,warehouse,sku,1,
            Facts,[0,0,0,0,null,null,null,null,0,0],proofs);
        string version=(await c1.Warehouses(wh,ct)).Single(w=>w.Id==warehouse).Version;
        Guid ready=Applied(await c1.PrepareReceipt(wh,new(Guid.NewGuid(),warehouse,version,sku,"EA","1",true),ct));
        Assert.Equal("APPLIED",(await c1.PostReceipt(wh,new(Guid.NewGuid(),warehouse,"E4-PAIR-RECEIPT",null,true,
            [new(sku,"2","E4-PAIR","2026-11-30","12000")]),ct)).Code);
        await E4EligibilityDenied(commands,db,tenant,cs,peer,wh,"receive-only",trip,warehouse,sku,1,
            Facts,[1,0,0,2,2,24000,null,null,0,0],proofs);
        Applied(await c1.PromoteSalesStock(wh,new(Guid.NewGuid(),ready,warehouse,sku,version,"2","24000",true),ct));
        // Only program metadata/zero-stock QA location is a fixture. Stock
        // and readiness came from real catalog/receipt/promotion commands.
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT dbo.StockLocation(Id,TenantId,Code,Kind) VALUES(@Qa,@Tenant,'E4-GIFT-QA','QUARANTINE');
            INSERT dbo.F07Program(TenantId,Id,PurchaseSkuId,GiftSkuId,GiftLocationId,QuarantineLocationId,
                PurchaseThreshold,GiftsPerThreshold)
            VALUES(@Tenant,@Program,@PurchaseSku,@Sku,@Warehouse,@Qa,10,1);
            """,new {Tenant=tenant,Program=Guid.NewGuid(),PurchaseSku=purchaseSku,Sku=sku,Warehouse=warehouse,Qa=Guid.NewGuid()},
            cancellationToken:ct));
        await E4EligibilityDenied(commands,db,tenant,cs,peer,wh,"gift",trip,warehouse,sku,1,
            Facts,[1,1,1,2,2,24000,2,0,1,0],proofs);
    }

    private async Task<decimal?[]> E4PairFacts(SqlConnection db,string tenant,Guid warehouse,Guid sku)
    {
        string[] keys=["readiness","promotion","appliedPromotion","receiptQ","physicalQ","physicalV","poolQ","allocated","giftPrograms","rights"];
        var row=(IDictionary<string,object>)await db.QuerySingleAsync(new CommandDefinition("""
            SELECT
                (SELECT COUNT(*) FROM dbo.App03ReceiptReadiness WHERE TenantId=@Tenant AND LocationId=@Warehouse AND SkuId=@Sku) readiness,
                (SELECT COUNT(*) FROM dbo.App03SalesStockReady WHERE TenantId=@Tenant AND LocationId=@Warehouse AND SkuId=@Sku) promotion,
                (SELECT COUNT(*) FROM dbo.App03SalesStockReady sr JOIN dbo.C1Command c
                    ON c.TenantId=sr.TenantId AND c.ActorId=sr.ActorId AND c.CommandId=sr.CommandId
                    WHERE sr.TenantId=@Tenant AND sr.LocationId=@Warehouse AND sr.SkuId=@Sku
                    AND c.Kind='GR_A_STOCK_READY' AND c.Code='APPLIED' AND c.HttpStatus=200 AND c.ResultId=sr.Id) appliedPromotion,
                (SELECT COALESCE(SUM(Quantity),0) FROM dbo.App03GoodsReceiptLine WHERE TenantId=@Tenant AND LocationId=@Warehouse AND SkuId=@Sku) receiptQ,
                (SELECT OnHandBaseQuantity FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku) physicalQ,
                (SELECT OnHandCostAmount FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku) physicalV,
                (SELECT OnHandBaseQuantity FROM dbo.StockPool WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku) poolQ,
                (SELECT AllocatedBaseQuantity FROM dbo.StockPool WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku) allocated,
                (SELECT COUNT(*) FROM dbo.F07Program WHERE TenantId=@Tenant AND GiftSkuId=@Sku) giftPrograms,
                (SELECT COUNT(*) FROM dbo.StockRight WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku) rights
            """,new {Tenant=tenant,Warehouse=warehouse,Sku=sku},cancellationToken:ct));
        return keys.Select(k=>row[k] is null or DBNull?(decimal?)null:Convert.ToDecimal(row[k])).ToArray();
    }

    private async Task<decimal?[]> E4QaFacts(SqlConnection db,string tenant,Guid warehouse,Guid sku,Guid qa,Guid returnCase)
    {
        string[] keys=["mainQ","mainV","poolQ","allocated","qaQ","qaV","receipts","approvals","releases"];
        var row=(IDictionary<string,object>)await db.QuerySingleAsync(new CommandDefinition("""
            SELECT b.OnHandBaseQuantity mainQ,b.OnHandCostAmount mainV,p.OnHandBaseQuantity poolQ,p.AllocatedBaseQuantity allocated,
                q.OnHandBaseQuantity qaQ,q.OnHandCostAmount qaV,
                (SELECT COUNT(*) FROM dbo.F05ReturnStage WHERE TenantId=@Tenant AND CaseId=@Case AND Stage='RECEIVE') receipts,
                (SELECT COUNT(*) FROM dbo.F05ReturnStage WHERE TenantId=@Tenant AND CaseId=@Case AND Stage='APPROVE') approvals,
                (SELECT COUNT(*) FROM dbo.F05ReturnStage WHERE TenantId=@Tenant AND CaseId=@Case AND Stage='RELEASE') releases
            FROM dbo.PhysicalStockBalance b JOIN dbo.StockPool p ON p.TenantId=b.TenantId AND p.StockLocationId=b.StockLocationId AND p.SkuId=b.SkuId
            JOIN dbo.PhysicalStockBalance q ON q.TenantId=b.TenantId AND q.SkuId=b.SkuId AND q.StockLocationId=@Qa
            WHERE b.TenantId=@Tenant AND b.StockLocationId=@Warehouse AND b.SkuId=@Sku
            """,new {Tenant=tenant,Warehouse=warehouse,Sku=sku,Qa=qa,Case=returnCase},cancellationToken:ct));
        return keys.Select(k=>row[k] is null or DBNull?(decimal?)null:Convert.ToDecimal(row[k])).ToArray();
    }

    // Independent free-lot arithmetic for the existing no-sale / no-QA expiry fixture.
    private async Task<decimal?[]> E4ExpiryFacts(SqlConnection db,string tenant,Guid warehouse,Guid sku,DateTime day)
    {
        string[] keys=["mainQ","mainV","poolQ","allocated","free","eligible","expired"];
        var row=(IDictionary<string,object>)await db.QuerySingleAsync(new CommandDefinition("""
            WITH Lots AS (
                SELECT l.ExpiresOn,receipt.Q-held.Q+released.Q AS Free
                FROM dbo.F03Lot l
                CROSS APPLY(SELECT COALESCE(SUM(x.Quantity),0) Q FROM dbo.App03GoodsReceiptLine x
                    WHERE x.TenantId=l.TenantId AND x.LotId=l.Id AND x.LocationId=@Warehouse) receipt
                CROSS APPLY(SELECT COALESCE(SUM(h.Quantity),0) Q FROM dbo.F03LotHold h
                    JOIN dbo.StockRight r ON r.TenantId=h.TenantId AND r.Id=h.StockRightId
                    WHERE h.TenantId=l.TenantId AND h.LotId=l.Id AND r.StockLocationId=@Warehouse) held
                CROSS APPLY(SELECT COALESCE(SUM(h.Quantity),0) Q FROM dbo.F03LotHold h
                    JOIN dbo.StockRight r ON r.TenantId=h.TenantId AND r.Id=h.StockRightId
                    JOIN dbo.D3BQuotaRelease q ON q.TenantId=r.TenantId AND q.StockRightId=r.Id
                    WHERE h.TenantId=l.TenantId AND h.LotId=l.Id AND r.StockLocationId=@Warehouse AND r.RightKind='B'
                    AND r.ConsumedBaseQuantity=0 AND r.ReleasedBaseQuantity=r.GrantedBaseQuantity AND q.ReleasedBaseQuantity=r.GrantedBaseQuantity) released
                WHERE l.TenantId=@Tenant AND l.SkuId=@Sku
            )
            SELECT b.OnHandBaseQuantity mainQ,b.OnHandCostAmount mainV,p.OnHandBaseQuantity poolQ,p.AllocatedBaseQuantity allocated,
                p.OnHandBaseQuantity-p.AllocatedBaseQuantity free,
                (SELECT SUM(CASE WHEN ExpiresOn>=@Day THEN Free ELSE 0 END) FROM Lots) eligible,
                (SELECT SUM(CASE WHEN ExpiresOn<@Day THEN Free ELSE 0 END) FROM Lots) expired
            FROM dbo.PhysicalStockBalance b JOIN dbo.StockPool p ON p.TenantId=b.TenantId AND p.StockLocationId=b.StockLocationId AND p.SkuId=b.SkuId
            WHERE b.TenantId=@Tenant AND b.StockLocationId=@Warehouse AND b.SkuId=@Sku
            """,new {Tenant=tenant,Warehouse=warehouse,Sku=sku,Day=day},cancellationToken:ct));
        return keys.Select(k=>row[k] is null or DBNull?(decimal?)null:Convert.ToDecimal(row[k])).ToArray();
    }

    private static Task WriteE4Eligibility(SqlScratchFixture scratch,string tenant,string fixture,bool complete,List<object> proofs)=>
        FailureDiagnostics.WriteAsync(AppContext.BaseDirectory,"b01e4-owner-eligibility-"+fixture+"-"+tenant,
            new {schema="B01E4_ORDINARY_EXISTING_FIXTURE_NEGATIVES_V1",scope="SERVICE_SQL_QUALIFICATION_ONLY",
                tenant,fixture,fixtureNonce=scratch.Nonce,sourceHeadSha=FailureDiagnostics.Sha(
                    Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA")??"LOCAL")??"INVALID",
                workflowSha=FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA")??"LOCAL")??"INVALID",
                runId=Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),attempt=Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                complete,proofs},CancellationToken.None);
}
