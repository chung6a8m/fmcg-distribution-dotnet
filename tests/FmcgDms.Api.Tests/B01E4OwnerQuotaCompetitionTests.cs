using System.Security.Claims;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    private sealed record B01E4HeldRow
    {
        public Guid RightId { get; init; }
        public Guid LotId { get; init; }
        public string Code { get; init; } = "";
        public decimal Quantity { get; init; }
    }

    private sealed record B01E4GrantRow
    {
        public string CommandId { get; init; } = "";
        public string Status { get; init; } = "";
        public Guid? SourceId { get; init; }
        public Guid? RightId { get; init; }
        public Guid? TripId { get; init; }
        public decimal? Granted { get; init; }
    }

    // Separate owned SQL arm. The ordinary command service is exercised, not
    // the isolated B01B route; fixture identities remain test-only. The calls
    // compete for seven free EA on different trips. Do not claim observed lock
    // overlap: this is a concurrent invocation and conservation regression.
    private async Task VerifyB01E4QuotaCompetition(SqlScratchFixture scratch,
        App01a2CommandService commands, SqlConnection db, string tenant, string cs, string peer,
        ClaimsPrincipal sales, ClaimsPrincipal wh, Guid customer, Guid selection, Guid warehouse,
        Guid sku, Guid trip, Guid vehicle, Guid otherTrip, Guid otherVehicle)
    {
        var observations = new List<object>();
        bool complete = false;
        string peerBefore = await B01DSaleDigest(peer);
        try
        {
            Guid order = Applied(await commands.DraftC2(sales,
                new(Guid.NewGuid(), customer, trip, selection, [new(sku, 3)]), ct));
            Guid confirm = Applied(await commands.ConfirmC2(sales, new(Guid.NewGuid(), order), ct));
            Guid line = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM dbo.AOrderLine WHERE TenantId=@Tenant AND AOrderId=@Order",
                new { Tenant = tenant, Order = order }, cancellationToken: ct));
            Guid aSource = Applied(await commands.ReserveC2(wh,
                new C2ReserveInput(Guid.NewGuid(), order, line, warehouse, 3, confirm), ct));
            Task<B01E4HeldRow> ReadA() => db.QuerySingleAsync<B01E4HeldRow>(new CommandDefinition("""
                SELECT r.Id AS RightId,h.LotId,l.Code,h.Quantity
                FROM dbo.StockRight r
                JOIN dbo.BusinessSourceLine s ON s.TenantId=r.TenantId AND s.Id=r.BusinessSourceLineId
                JOIN dbo.F03LotHold h ON h.TenantId=r.TenantId AND h.StockRightId=r.Id
                JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                WHERE r.TenantId=@Tenant AND s.BusinessSourceId=@Source AND r.RightKind='A'
                """, new { Tenant=tenant, Source=aSource }, cancellationToken: ct));
            var aBefore = await ReadA();
            Assert.Equal("EARLY", aBefore.Code);
            Assert.Equal(3m, aBefore.Quantity);
            decimal?[] beforeExpected = [10,120000,null,null,10,3,7,3,0,0,0,0,0,0,0,0,0,0,0,0];
            var inputs = new B01OwnerQuotaInput[]
            {
                new(Guid.NewGuid(), trip, warehouse, sku, 5),
                new(Guid.NewGuid(), otherTrip, warehouse, sku, 5)
            };
            Guid[] vehicles = [vehicle, otherVehicle];
            for (int i=0; i<inputs.Length; i++)
            {
                var actual = await ReadOracle(cs, tenant, warehouse, sku, inputs[i].TripId, vehicles[i]);
                observations.Add(new { stage="before", index=i, inputs[i].TripId, actual });
                Assert.Equal(beforeExpected, actual);
            }

            var results = await Task.WhenAll(inputs.Select(x => commands.GrantOwnerB01Quota(wh,x,ct)));
            observations.Add(new { stage="outcomes", commands=inputs.Select((x,i)=>new
            {
                x.CommandId,x.TripId,x.WarehouseId,x.SkuId,x.Quantity,
                results[i].Status,results[i].OutcomeCode,results[i].ReasonCode,results[i].SourceId
            }).ToArray() });
            Assert.Single(results, x => x.Status=="APPLIED");
            Assert.Single(results, x => x.Status=="REJECTED");
            int winner = Array.FindIndex(results, x => x.Status=="APPLIED");
            int loser = 1-winner;
            Guid winnerSource = Applied(results[winner]);
            Assert.Equal("B_QUOTA_GRANTED",results[winner].OutcomeCode);
            Assert.Equal("B01B_QUOTA_NOT_ELIGIBLE",results[loser].ReasonCode);
            Assert.Null(results[loser].SourceId);

            for (int i=0; i<inputs.Length; i++)
            {
                decimal?[] expected = i==winner
                    ? [10,120000,null,null,10,8,2,3,5,1,4,0,0,0,0,0,0,0,0,0]
                    : [10,120000,null,null,10,8,2,3,0,0,0,0,0,0,0,0,0,0,0,0];
                var actual=await ReadOracle(cs,tenant,warehouse,sku,inputs[i].TripId,vehicles[i]);
                observations.Add(new { stage="after", index=i, inputs[i].TripId, actual });
                Assert.Equal(expected,actual);
            }
            var rows=(await db.QueryAsync<B01E4GrantRow>(new CommandDefinition("""
                SELECT c.CommandId,c.Status,s.Id AS SourceId,r.Id AS RightId,r.TripId,
                    r.GrantedBaseQuantity AS Granted
                FROM dbo.BusinessCommand c
                LEFT JOIN dbo.BusinessSource s ON s.TenantId=c.TenantId AND s.BusinessCommandId=c.Id
                LEFT JOIN dbo.BusinessSourceLine l ON l.TenantId=s.TenantId AND l.BusinessSourceId=s.Id
                LEFT JOIN dbo.StockRight r ON r.TenantId=l.TenantId AND r.BusinessSourceLineId=l.Id
                WHERE c.TenantId=@Tenant AND c.CommandId IN @Ids
                ORDER BY c.CommandId
                """,new { Tenant=tenant,Ids=inputs.Select(x=>x.CommandId.ToString("N")).ToArray() },
                cancellationToken:ct))).ToArray();
            observations.Add(new {stage="journal",rows});
            Assert.Equal(2,rows.Length);
            var applied=Assert.Single(rows,x=>x.CommandId==inputs[winner].CommandId.ToString("N"));
            Assert.Equal("APPLIED",applied.Status);
            Assert.Equal(winnerSource,applied.SourceId);
            Assert.NotNull(applied.RightId);
            Assert.Equal(inputs[winner].TripId,applied.TripId);
            Assert.Equal(5m,applied.Granted);
            var rejected=Assert.Single(rows,x=>x.CommandId==inputs[loser].CommandId.ToString("N"));
            Assert.Equal("REJECTED",rejected.Status);
            Assert.Null(rejected.SourceId);
            Assert.Null(rejected.RightId);
            Assert.Null(rejected.TripId);
            Assert.Null(rejected.Granted);

            var aAfter=await ReadA();
            Assert.Equal(aBefore,aAfter);
            string beforeReplay=await Digest(cs);
            var lookup=await commands.OwnerB01Outcome(wh,inputs[winner].TripId,inputs[winner].CommandId,true,ct);
            Assert.NotNull(lookup);
            Assert.Equal(winnerSource,lookup.SourceId);
            var replay=await commands.GrantOwnerB01Quota(wh,inputs[winner],ct);
            Assert.True(replay.Replayed);
            Assert.Equal(winnerSource,replay.SourceId);
            var conflict=await commands.GrantOwnerB01Quota(wh,inputs[winner] with { Quantity=4 },ct);
            Assert.Equal("CONFLICT",conflict.Status);
            string afterReplay=await Digest(cs);
            string peerAfter=await B01DSaleDigest(peer);
            observations.Add(new {stage="preservation",aSource,aBefore,aAfter,
                lookupSource=lookup.SourceId,replaySource=replay.SourceId,replay.Replayed,
                conflict=conflict.Status,beforeReplay,afterReplay,peerBefore,peerAfter});
            Assert.Equal(beforeReplay,afterReplay);
            Assert.Equal(peerBefore,peerAfter);
            complete=true;
        }
        finally
        {
            await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory,"b01e4-owner-quota-race-"+tenant,
                new {schema="B01E4_ORDINARY_QUOTA_COMPETITION_V1",scope="SERVICE_SQL_QUALIFICATION_ONLY",
                    tenant,fixtureNonce=scratch.Nonce,sourceHeadSha=FailureDiagnostics.Sha(
                        Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha=FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId=Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    attempt=Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    complete,columns=Columns,observations},
                CancellationToken.None);
        }
    }
}
