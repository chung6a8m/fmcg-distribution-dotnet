using System.Security.Claims;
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
    private static readonly string[] E4SaleColumns =
    [
        "mainQty","mainValue","vehicleQty","vehicleValue","quotaGranted","quotaConsumed","quotaReleased",
        "saleRows","cashRows","cashReceived","cashApplied","arOutstanding","lotIssued","writerCount",
        "custody","fund","cogs","pricingRows"
    ];
    private static readonly decimal[] E4Loaded = [6,72000,4,48000,5,0,0,0,0,0,0,0,0,0,0,0,0,0];
    private static readonly decimal[] E4Sold = [6,72000,2,24000,5,2,0,1,1,40000,40000,0,2,1,40000,0,24000,1];
    private sealed record E4SaleJournal(string Status,string OutcomeCode,string? ReasonCode,Guid TripId,Guid? SourceId);

    // Fresh ordinary-service fixture only. No product admission or test-only public routes.
    // Keep W3A/W3C predecessor paths and receipts intact.
    private async Task VerifyE4SaleSafety(SqlScratchFixture scratch, TenantConnections connections,
        App02c1Service c1, App01c2BPostingService posting, SqlConnection db, string cs, string peer,
        string tenant, ClaimsPrincipal sales, ClaimsPrincipal checker, B01E3AtomicSaleInput original,
        App03CommercialProposalInput initial, App03CommercialProposalInput second,
        Guid warehouse, Guid vehicle, Guid right, Guid otherTrip, Guid otherShipTo, Guid otherSelection, string clock)
    {
        var negatives = new List<object>();
        var faults = new List<object>();
        var recoveryCheckpoints = new List<object>();
        object? scope = null, recovery = null;
        bool complete = false;
        string peerStart = await B01DSaleDigest(peer);
        B01E3AtomicSaleInput Fresh() => original with
        {
            CommandId=Guid.NewGuid().ToString("N"), SourceNumber="E4-S-"+Guid.NewGuid().ToString("N")
        };
        async Task<decimal[]> Facts()
        {
            var row=(IDictionary<string,object>)await db.QuerySingleAsync(new CommandDefinition("""
                SELECT
                    (SELECT OnHandBaseQuantity FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku) mainQty,
                    (SELECT OnHandCostAmount FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku) mainValue,
                    (SELECT OnHandBaseQuantity FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku) vehicleQty,
                    (SELECT OnHandCostAmount FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku) vehicleValue,
                    (SELECT GrantedBaseQuantity FROM dbo.StockRight WHERE TenantId=@Tenant AND Id=@Right) quotaGranted,
                    (SELECT ConsumedBaseQuantity FROM dbo.StockRight WHERE TenantId=@Tenant AND Id=@Right) quotaConsumed,
                    (SELECT ReleasedBaseQuantity FROM dbo.StockRight WHERE TenantId=@Tenant AND Id=@Right) quotaReleased,
                    (SELECT COUNT(*) FROM dbo.SaleDelivery WHERE TenantId=@Tenant) saleRows,
                    (SELECT COUNT(*) FROM dbo.CashReceipt WHERE TenantId=@Tenant) cashRows,
                    (SELECT COALESCE(SUM(ReceivedAmount),0) FROM dbo.CashReceipt WHERE TenantId=@Tenant) cashReceived,
                    (SELECT COALESCE(SUM(AppliedAmount),0) FROM dbo.ReceiptAllocation WHERE TenantId=@Tenant) cashApplied,
                    (SELECT COALESCE(SUM(OutstandingAmount),0) FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant) arOutstanding,
                    (SELECT COALESCE(SUM(Quantity),0) FROM dbo.F03LotIssue WHERE TenantId=@Tenant) lotIssued,
                    (SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WHERE TenantId=@Tenant AND EvidenceRef LIKE 'B01E3-W3A-%') writerCount,
                    (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND LedgerKind='CUSTODY') custody,
                    (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND LedgerKind='FUND') fund,
                    (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND LedgerKind='COGS') cogs,
                    (SELECT COUNT(*) FROM dbo.App03BSalePricing WHERE TenantId=@Tenant) pricingRows
                """, new {Tenant=tenant,Warehouse=warehouse,Vehicle=vehicle,Right=right,Sku=original.SkuId},cancellationToken:ct));
            return E4SaleColumns.Select(k=>row[k] is null or DBNull
                ? throw new InvalidOperationException("Missing independent SQL cell: "+k) : Convert.ToDecimal(row[k])).ToArray();
        }
        Task<E4SaleJournal?> Journal(B01E3AtomicSaleInput input) =>
            db.QuerySingleOrDefaultAsync<E4SaleJournal>(new CommandDefinition("""
                SELECT c.Status,c.OutcomeCode,c.ReasonCode,d.TripId,s.Id AS SourceId
                FROM dbo.BusinessCommand c JOIN dbo.D2SaleCommandScope d
                    ON d.TenantId=c.TenantId AND d.CommandRowId=c.Id
                LEFT JOIN dbo.BusinessSource s ON s.TenantId=c.TenantId AND s.BusinessCommandId=c.Id
                WHERE c.TenantId=@Tenant AND c.ProducerId=@ProducerId AND c.CommandId=@CommandId
                """,new {Tenant=tenant,input.ProducerId,input.CommandId},cancellationToken:ct));
        async Task<int[]> Counts()
        {
            var v=await db.QuerySingleAsync<(int Commands,int Scopes)>(new CommandDefinition("""
                SELECT (SELECT COUNT(*) FROM dbo.BusinessCommand WHERE TenantId=@Tenant),
                    (SELECT COUNT(*) FROM dbo.D2SaleCommandScope WHERE TenantId=@Tenant)
                """,new {Tenant=tenant},cancellationToken:ct));
            return [v.Commands,v.Scopes];
        }
        // Allow only the named durable rejection journal/scope to change. Compare
        // complete protected business rows, not merely totals.
        string[] tables = ["BusinessSource","BusinessSourceLine","LedgerEffect","StockPool","StockRight","BQuota",
            "PhysicalStockOpening","PhysicalStockBalance","PhysicalStockMovement","TripManifest","TripManifestLine",
            "F03Lot","F03LotHold","F03LotLoad","F03LotIssue","SaleDelivery","DeliveryStockIssue","ReceivableOpenItem",
            "CashReceipt","ReceiptAllocation","VerifiedCashEvidence","App03BSalePricing","BLocalSalePayment",
            "F04PricePlan","F04PlanQuote","C2CommercialPolicy","App03CommercialProposal","App03CommercialApproval",
            "C1Command","ShipToSnapshot","D2ShipToBinding","C1ShipToSelection"];
        async Task<string> Effects()
        {
            var keys=(await db.QueryAsync<(string TableName,string Keys)>(new CommandDefinition("""
                SELECT t.name AS TableName, STRING_AGG(QUOTENAME(c.name),',') WITHIN GROUP (ORDER BY ic.key_ordinal) AS Keys
                FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
                JOIN sys.indexes i ON i.object_id=t.object_id AND i.is_primary_key=1
                JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0
                JOIN sys.columns c ON c.object_id=t.object_id AND c.column_id=ic.column_id
                WHERE s.name='dbo' AND t.name IN @Tables GROUP BY t.name
                """,new {Tables=tables},cancellationToken:ct))).ToDictionary(x=>x.TableName,x=>x.Keys);
            Assert.Equal(tables.Length,keys.Count);
            string batch=string.Join(" UNION ALL ",tables.Select(t=>
                $"SELECT N'{t}' AS TableName,(SELECT * FROM dbo.[{t}] ORDER BY {keys[t]} FOR JSON PATH, INCLUDE_NULL_VALUES) AS Payload"));
            var rows=await db.QueryAsync<(string TableName,string Payload)>(new CommandDefinition(batch,cancellationToken:ct));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                string.Join("\n",rows.OrderBy(x=>x.TableName,StringComparer.Ordinal).Select(x=>x.TableName+":"+x.Payload)))));
        }
        async Task<int[]> PriceFacts(B01E3AtomicSaleInput input, DateTime at)
        {
            var p=await db.QuerySingleAsync<(int Plans,int BPlans,int EffectiveB)>(new CommandDefinition("""
                SELECT COUNT(*),
                    COALESCE(SUM(CASE WHEN EvidenceRef LIKE 'DEV-B-SALES-READY-01C:%' THEN 1 ELSE 0 END),0),
                    COALESCE(SUM(CASE WHEN EvidenceRef LIKE 'DEV-B-SALES-READY-01C:%'
                        AND EffectiveFromUtc<=@At AND @At<EffectiveUntilUtc THEN 1 ELSE 0 END),0)
                FROM dbo.F04PricePlan WHERE TenantId=@Tenant AND CustomerId=@CustomerId
                """,new {Tenant=tenant,input.CustomerId,At=at},cancellationToken:ct));
            return [p.Plans,p.BPlans,p.EffectiveB];
        }
        Task<BusinessCommandOutcome> Send(B01E3AtomicSaleInput input,bool legacy) => legacy
            ? posting.PostD2Sale(sales,new D2SaleInput(input.ProducerId,input.CommandId,input.SourceNumber,
                input.TripId,input.CustomerId,input.ShipToSnapshotId,input.SelectionId,input.OutletId,
                input.TripManifestLineId,input.SkuId,input.BaseQuantity,input.CountedCashAmount,
                App01c2BPostingService.W3AReference(tenant,input.ProducerId,input.CommandId)),ct)
            : posting.PostB01E3AtomicCashSale(sales,input,ct);
        async Task Probe(string label,B01E3AtomicSaleInput input,string reason,int[] prices,bool legacy=false)
        {
            var before=await Facts(); var beforeCounts=await Counts();
            string beforeDigest=await Effects(), peerBefore=await B01DSaleDigest(peer);
            DateTime at=DateTimeOffset.Parse(await File.ReadAllTextAsync(clock,ct)).UtcDateTime;
            var priceFacts=await PriceFacts(input,at);
            Assert.Null(await Journal(input));
            var outcome=await Send(input,legacy);
            var lookup=await posting.GetB01E3AtomicCashOutcome(sales,input.TripId,input.ProducerId,input.CommandId,ct);
            var replay=await Send(input,legacy);
            var journal=await Journal(input);
            var after=await Facts(); var afterCounts=await Counts();
            string afterDigest=await Effects(), peerAfter=await B01DSaleDigest(peer);
            negatives.Add(new {label,input,atUtc=at.ToString("O"),priceFacts,outcome,lookup,replay,journal,
                before,after,beforeCounts,afterCounts,beforeDigest,afterDigest,peerBefore,peerAfter,legacy});
            Assert.Equal(E4Loaded,before); Assert.Equal(E4Loaded,after);
            Assert.Equal(prices,priceFacts); Rejected(outcome,reason);
            Assert.False(outcome.Replayed); Assert.Null(outcome.SourceId);
            Rejected(replay,reason); Assert.True(replay.Replayed); Assert.Null(replay.SourceId);
            Assert.NotNull(journal); Assert.Equal("REJECTED",journal.Status);
            Assert.Equal(reason,journal.ReasonCode); Assert.Equal(outcome.OutcomeCode,journal.OutcomeCode);
            Assert.Equal(input.TripId,journal.TripId); Assert.Null(journal.SourceId);
            if (legacy) Assert.Null(lookup);
            else
            {
                Assert.Equal("B01E3_W3A_REJECTED",outcome.OutcomeCode);
                Assert.NotNull(lookup); Rejected(lookup,reason); Assert.True(lookup.Replayed); Assert.Null(lookup.SourceId);
            }
            Assert.Equal(new[]{beforeCounts[0]+1,beforeCounts[1]+1},afterCounts);
            Assert.Equal(beforeDigest,afterDigest); Assert.Equal(peerStart,peerBefore); Assert.Equal(peerBefore,peerAfter);
        }
        async Task Approve(App03CommercialProposalInput proposal,bool b)
        {
            Guid id=Applied(await c1.ProposeCommercial(sales,proposal,ct,b:b));
            string hash=(await c1.CommercialCatalog(checker,ct,b:b)).Proposals.Single(x=>x.Id==id).Hash;
            Applied(await c1.ApproveCommercial(checker,new(Guid.NewGuid(),id,hash,true),ct,b:b));
        }
        try
        {
            Guid alternate=Applied(await c1.SaveCustomer(sales,new(Guid.NewGuid(),null,null,"E4-ALT","E4 alternate"),ct));
            Guid altSelection=Applied(await c1.SelectAddress(sales,new(Guid.NewGuid(),alternate,null,null,null,
                new C1Address("VN","HN","DEV","E4 alternate","Receiver")),ct));
            Guid altShipTo=Applied(await c1.BindB01E3Address(sales,
                new B01E3AddressInput(Guid.NewGuid(),original.TripId,alternate,altSelection,null),ct));
            scope=new {original,alternate,altSelection,altShipTo,right,otherTrip,otherShipTo,otherSelection};
            await Probe("missing-price",Fresh() with {CustomerId=alternate,SelectionId=altSelection,ShipToSnapshotId=altShipTo},
                "APP03_B_PRICE_PLAN_REQUIRED",[0,0,0]);
            await Approve(initial with {CommandId=Guid.NewGuid(),CustomerId=alternate,ExpectedVersion=0},false);
            await Probe("non-b-price",Fresh() with {CustomerId=alternate,SelectionId=altSelection,ShipToSnapshotId=altShipTo},
                "APP03_B_PRICE_PLAN_REQUIRED",[1,0,0]);
            await Approve(second with {CommandId=Guid.NewGuid(),CustomerId=alternate,ExpectedVersion=1},true);
            await Probe("wrong-customer",Fresh() with {CustomerId=alternate},"CUSTOMER_SHIPTO_OR_SKU_NOT_ELIGIBLE",[2,1,1]);
            try
            {
                await File.WriteAllTextAsync(clock,DateTimeOffset.Parse(ClockStart).AddHours(2).UtcDateTime.ToString("O"),ct);
                await Probe("expired-price",Fresh(),"APP03_B_PRICE_PLAN_REQUIRED",[2,1,0]);
            }
            finally { await File.WriteAllTextAsync(clock,ClockStart,CancellationToken.None); }
            await Probe("uncounted",Fresh() with {Counted=false},"B01E3_W3A_CASH_COUNT_INVALID",[2,1,1]);
            await Probe("mixed-currency",Fresh() with {Currency="USD"},"B01E3_W3A_CASH_COUNT_INVALID",[2,1,1]);
            await Probe("short-cash",Fresh() with {CountedCashAmount=39999},"APP03_B_EXACT_CASH_REQUIRED",[2,1,1]);
            await Probe("over-cash",Fresh() with {CountedCashAmount=40001},"APP03_B_EXACT_CASH_REQUIRED",[2,1,1]);
            await Probe("wrong-shipto",Fresh() with {ShipToSnapshotId=Guid.NewGuid()},"CUSTOMER_SHIPTO_OR_SKU_NOT_ELIGIBLE",[2,1,1]);
            await Probe("wrong-selection",Fresh() with {SelectionId=Guid.NewGuid()},"D2_SHIPTO_SELECTION_INVALID",[2,1,1]);
            await Probe("other-trip-address",Fresh() with {ShipToSnapshotId=otherShipTo,SelectionId=otherSelection},
                "B01E3_W3A_ADDRESS_PROVENANCE_INVALID",[2,1,1]);
            await Probe("missing-manifest",Fresh() with {TripManifestLineId=Guid.NewGuid()},"B_LOADED_RIGHT_NOT_FOUND",[2,1,1]);
            await Probe("right-as-manifest",Fresh() with {TripManifestLineId=right},"B_LOADED_RIGHT_NOT_FOUND",[2,1,1]);
            await Probe("foreign-trip-manifest",Fresh() with {TripId=otherTrip,ShipToSnapshotId=otherShipTo,SelectionId=otherSelection},
                "B_LOADED_RIGHT_NOT_FOUND",[2,1,1]);
            await Probe("excess-quota",Fresh() with {BaseQuantity=5,CountedCashAmount=100000},"B_QUOTA_INSUFFICIENT",[2,1,1]);
            await Probe("fractional",Fresh() with {BaseQuantity=0.5m,CountedCashAmount=10000},"APP03_B_UNSUPPORTED_INPUT",[2,1,1]);
            await Probe("legacy-reference",Fresh(),"B01E3_W3A_EVIDENCE_SCOPE_INVALID",[2,1,1],legacy:true);

            string cashRef=App01c2BPostingService.W3AReference(tenant,original.ProducerId,original.CommandId);
            // The trigger predicate binds the single exact command's server-created evidence reference.
            // All names and error numbers are fixed test literals; the reference is a SHA-256 hex string.
            foreach(var (label,table,error,predicate) in new[]
            {
                ("writer-count","VerifiedCashEvidence",51998,$"SELECT 1 FROM inserted i WHERE i.EvidenceRef=N'{cashRef}'"),
                ("receipt-allocation","ReceiptAllocation",51999,$"SELECT 1 FROM inserted i JOIN dbo.CashReceipt r ON r.TenantId=i.TenantId AND r.Id=i.CashReceiptId WHERE r.VerificationEvidenceRef=N'{cashRef}'")
            })
            {
                var before=await Facts(); var beforeCounts=await Counts();
                string fullBefore=await B01DSaleDigest(cs), effectBefore=await Effects(), peerBefore=await B01DSaleDigest(peer);
                Assert.Null(await Journal(original));
                await db.ExecuteAsync(new CommandDefinition($"""
                    CREATE TRIGGER dbo.TR_E4SaleSafety ON dbo.[{table}] AFTER INSERT AS
                    BEGIN SET NOCOUNT ON;
                        IF EXISTS({predicate})
                        BEGIN
                            THROW {error},'E4 controlled command-bound rollback.',1;
                        END;
                    END;
                    """,cancellationToken:ct));
                int observedError;
                try
                {
                    observedError=(await Assert.ThrowsAsync<SqlException>(()=>Send(original,false))).Number;
                }
                finally
                {
                    await db.ExecuteAsync(new CommandDefinition("DROP TRIGGER dbo.TR_E4SaleSafety",cancellationToken:CancellationToken.None));
                }
                bool triggerRemoved=await db.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM sys.triggers WHERE name='TR_E4SaleSafety'",cancellationToken:ct))==0;
                var after=await Facts(); var afterCounts=await Counts();
                string fullAfter=await B01DSaleDigest(cs), effectAfter=await Effects(), peerAfter=await B01DSaleDigest(peer);
                bool lookupMissing=await posting.GetB01E3AtomicCashOutcome(sales,original.TripId,original.ProducerId,original.CommandId,ct) is null;
                bool journalMissing=await Journal(original) is null;
                faults.Add(new {label,table,commandId=original.CommandId,observedError,triggerRemoved,lookupMissing,journalMissing,
                    before,after,beforeCounts,afterCounts,fullBefore,fullAfter,effectBefore,effectAfter,peerBefore,peerAfter});
                Assert.Equal(error,observedError); Assert.True(triggerRemoved && lookupMissing && journalMissing);
                Assert.Equal(E4Loaded,before); Assert.Equal(E4Loaded,after); Assert.Equal(beforeCounts,afterCounts);
                Assert.Equal(fullBefore,fullAfter); Assert.Equal(effectBefore,effectAfter);
                Assert.Equal(peerStart,peerBefore); Assert.Equal(peerBefore,peerAfter);
            }

            var preSale=await Facts(); var countsBeforeSale=await Counts();
            var committed=await Send(original,false); Guid source=Applied(committed);
            Assert.False(committed.Replayed);
            var postSale=await Facts(); var countsAfterSale=await Counts();
            // Compare protected business rows and durable journal/scope counts at each
            // individual service boundary, not only after the combined recovery sequence.
            string? postedFull=null, revokedFull=null, postedEffects=null;
            async Task<string> CaptureRecovery(string stage)
            {
                string full=await B01DSaleDigest(cs), effects=await Effects();
                int[] counts=await Counts();
                recoveryCheckpoints.Add(new {stage,fullDigest=full,effectDigest=effects,counts});
                postedEffects ??= effects;
                Assert.Equal(postedEffects,effects);
                Assert.Equal(countsAfterSale,counts);
                if (stage.StartsWith("revoked",StringComparison.Ordinal))
                {
                    revokedFull ??= full;
                    Assert.Equal(revokedFull,full);
                }
                else
                {
                    postedFull ??= full;
                    Assert.Equal(postedFull,full);
                }
                return full;
            }
            string beforeRecovery=await CaptureRecovery("posted");
            var reopened=new App01c2BPostingService(connections);
            var originalLookup=await reopened.GetB01E3AtomicCashOutcome(sales,original.TripId,original.ProducerId,original.CommandId,ct);
            await CaptureRecovery("lookup");
            var originalReplay=await reopened.PostB01E3AtomicCashSale(sales,original,ct);
            await CaptureRecovery("replay");
            var conflict=await reopened.PostB01E3AtomicCashSale(sales,original with {CountedCashAmount=39999},ct);
            string afterRecovery=await CaptureRecovery("conflict");
            bool lookupDenied=false,replayDenied=false;
            string revokedBefore="",revokedAfter="";
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.App02ActorRoleGrant SET IsActive=0
                WHERE TenantId=@Tenant AND ActorId=@Actor AND RoleCode='sales' AND IsActive=1
                """,new {Tenant=tenant,Actor=SalesActor},cancellationToken:ct));
            try
            {
                revokedBefore=await CaptureRecovery("revoked");
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>reopened.GetB01E3AtomicCashOutcome(
                    sales,original.TripId,original.ProducerId,original.CommandId,ct));
                lookupDenied=true;
                await CaptureRecovery("revoked-lookup");
                await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>reopened.PostB01E3AtomicCashSale(sales,original,ct));
                replayDenied=true;
                revokedAfter=await CaptureRecovery("revoked-replay");
            }
            finally
            {
                await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.App02ActorRoleGrant SET IsActive=1
                    WHERE TenantId=@Tenant AND ActorId=@Actor AND RoleCode='sales'
                    """,new {Tenant=tenant,Actor=SalesActor},cancellationToken:CancellationToken.None));
            }
            await CaptureRecovery("restored");
            var journal=await Journal(original); string peerAfterRecovery=await B01DSaleDigest(peer);
            recovery=new {commandId=original.CommandId,source,committed,lookup=originalLookup,replay=originalReplay,conflict,
                journal,before=preSale,after=postSale,countsBefore=countsBeforeSale,countsAfter=countsAfterSale,
                beforeRecovery,afterRecovery,lookupDenied,replayDenied,revokedBefore,revokedAfter,
                peerBefore=peerStart,peerAfter=peerAfterRecovery};
            Assert.Equal(E4Loaded,preSale); Assert.Equal(E4Sold,postSale);
            Assert.Equal(new[]{countsBeforeSale[0]+1,countsBeforeSale[1]+1},countsAfterSale);
            Assert.NotNull(originalLookup); Assert.Equal(source,originalLookup.SourceId); Assert.True(originalLookup.Replayed);
            Assert.Equal(source,originalReplay.SourceId); Assert.True(originalReplay.Replayed);
            Assert.Equal("CONFLICT",conflict.Status); Assert.Equal("CONFLICT",conflict.OutcomeCode);
            Assert.Equal("IDEMPOTENCY_PAYLOAD_MISMATCH",conflict.ReasonCode);
            Assert.False(conflict.Replayed); Assert.Null(conflict.SourceId);
            Assert.NotNull(journal); Assert.Equal(source,journal.SourceId); Assert.Equal(original.TripId,journal.TripId);
            Assert.Equal(beforeRecovery,afterRecovery); Assert.Equal(revokedBefore,revokedAfter);
            Assert.True(lookupDenied&&replayDenied); Assert.Equal(peerStart,peerAfterRecovery);
            complete=true;
        }
        finally
        {
            await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory,"b01e4-ordinary-sale-safety-"+tenant,
                new {schema="B01E4_ORDINARY_SALE_SAFETY_V1",scopeKind="SERVICE_SQL_QUALIFICATION_ONLY",
                    sourceHeadSha=FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ??
                        Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha=FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId=Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),attempt=Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    fixtureNonce=scratch.Nonce,tenant,complete,columns=E4SaleColumns,scope,negatives,faults,recovery,recoveryCheckpoints},
                CancellationToken.None);
        }
    }
}
