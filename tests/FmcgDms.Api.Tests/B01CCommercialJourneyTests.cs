using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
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
    private static JsonElement ParseB01CEvidenceRows(string json)
    {
        var rows = JsonSerializer.Deserialize<JsonElement>(json);
        if (rows.ValueKind != JsonValueKind.Array)
            throw new JsonException("B01C evidence rowset must be a JSON array.");
        return rows;
    }

    [Fact]
    public void B01C_evidence_row_parser_preserves_arrays_and_rejects_invalid_json()
    {
        Assert.Equal(0, ParseB01CEvidenceRows("[]").GetArrayLength());
        var rows = ParseB01CEvidenceRows("""[{"UnitPrice":15000,"Optional":null}]""");
        Assert.Equal(1, rows.GetArrayLength());
        Assert.Equal(15000m, rows[0].GetProperty("UnitPrice").GetDecimal());
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("Optional").ValueKind);
        Assert.Throws<JsonException>(() => ParseB01CEvidenceRows("null"));
        Assert.Throws<JsonException>(() => ParseB01CEvidenceRows("{}"));
        Assert.Throws<JsonException>(() => ParseB01CEvidenceRows("1"));
        Assert.ThrowsAny<JsonException>(() => ParseB01CEvidenceRows("[{"));
        Assert.ThrowsAny<JsonException>(() => ParseB01CEvidenceRows(""));
        Assert.Throws<ArgumentNullException>(() => ParseB01CEvidenceRows(null!));
    }

    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public async Task B01C_signed_commercial_scope_and_immutable_A_B_versions(string tenant)
    {
        const string a = "/api/synthetic/app03/commercial-a";
        const string b = "/api/synthetic/app03/commercial-b";
        await using var scratch = new SqlScratchFixture();
        await scratch.InitializeAsync();
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), scratch.Nonce)).FullName;
        string clock = Path.Combine(directory, "clock.utc");
        string peer = tenant == "tenant-a" ? "tenant-b" : "tenant-a";
        string cs = tenant == "tenant-a" ? scratch.TenantAConnectionString : scratch.TenantBConnectionString;
        string peerCs = tenant == "tenant-a" ? scratch.TenantBConnectionString : scratch.TenantAConnectionString;
        var observations = new List<object>();
        var sql = new Dictionary<string, object>();
        bool completed = false;
        Guid customer = Guid.Empty, sku = Guid.Empty, warehouse = Guid.Empty;
        string? peerBefore = null, peerAfter = null;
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
                        (@Tenant,@WarehouseActor,'warehouse',1,'B01C-fixture'),
                        (@Tenant,@SalesActor,'sales',1,'B01C-fixture'),
                        (@Tenant,@CashierActor,'cashier',1,'B01C-fixture'),
                        (@Tenant,@Checker,'sales',1,'B01C-self-approval-fixture');
                    """, new { Tenant = id, WarehouseActor, SalesActor, CashierActor, Checker }, cancellationToken: ct));
            }
            var cfg = Configuration(scratch, clock);
            cfg["App02D4:Nonce"] = scratch.Nonce;
            cfg["App02D4:PartnerKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            cfg["App02D4:Origin"] = "http://127.0.0.1:51889";
            cfg["urls"] = "http://127.0.0.1:51889";
            var connections = new TenantConnections(cfg, new TestEnvironment());
            Assert.True(connections.UsesB01CCommercial);
            var finance = Configuration(scratch, clock);
            finance["App03:Profile"] = App03A1Profile.FinanceName;
            Assert.True(new TenantConnections(finance, new TestEnvironment()).UsesB01CCommercial);
            var field = Configuration(scratch, clock);
            field["App03:Profile"] = App03A1Profile.FieldName;
            // The direct capability check deliberately avoids starting an incompatible test host.
            Assert.False(new TenantConnections(field, new TestEnvironment()).UsesB01CCommercial);
            var c1 = new App02c1Service(connections);
            var commands = new App01a2CommandService(connections);
            var sales = Principal(tenant, SalesActor, "sales");
            var wh = Principal(tenant, WarehouseActor, "warehouse");
            var checker = Principal(tenant, Checker, App03CommercialRules.CheckerRole);
            await using var db = new SqlConnection(cs);
            await db.OpenAsync(ct);
            sku = Applied(await c1.CreateSku(sales, new(Guid.NewGuid(), "B01C-SKU", "B01C lot SKU", "EA"), ct));
            warehouse = Applied(await c1.SaveWarehouse(wh, new(Guid.NewGuid(), null, null, "B01C-MAIN"), ct));
            string version = (await c1.Warehouses(wh, ct)).Single(w => w.Id == warehouse).Version;
            Guid ready = Applied(await c1.PrepareReceipt(wh, new(Guid.NewGuid(), warehouse, version, sku, "EA", "1", true), ct));
            var receipt = await c1.PostReceipt(wh, new(Guid.NewGuid(), warehouse, "B01C-RECEIPT", "", true,
                [new(sku, "10", "LOT", "2026-11-30", "12000")]), ct);
            Assert.Equal("APPLIED", receipt.Code);
            Assert.NotNull(receipt.Id);
            Applied(await c1.PromoteSalesStock(wh, new(Guid.NewGuid(), ready, warehouse, sku, version, "10", "120000", true), ct));
            customer = Applied(await c1.SaveCustomer(sales, new(Guid.NewGuid(), null, null, "B01C-C", "B01C customer"), ct));
            var (trip, _) = await PrepareTrip(db, tenant, "B01C-TRIP", new DateTime(2026,11,23));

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
            peerBefore = await PeerFacts();
            using var baseFactory = scratch.CreateFactory();
            using var factory = baseFactory.WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, config) => config.AddConfiguration(cfg)));
            using var makerHttp = SqlScratchFixture.WithTenant(factory.CreateClient(), tenant, SalesActor, ["sales"]);
            using var checkerHttp = SqlScratchFixture.WithTenant(factory.CreateClient(), tenant, Checker, [App03CommercialRules.CheckerRole]);
            using var dualHttp = SqlScratchFixture.WithTenant(factory.CreateClient(), tenant, Checker, ["sales",App03CommercialRules.CheckerRole]);
            using var peerHttp = SqlScratchFixture.WithTenant(factory.CreateClient(), peer, Checker, [App03CommercialRules.CheckerRole]);
            using var warehouseHttp = SqlScratchFixture.WithTenant(factory.CreateClient(), tenant, WarehouseActor, ["warehouse"]);
            var from = DateTimeOffset.Parse(ClockStart);
            var aInput = new App03CommercialProposalInput(Guid.NewGuid(), customer, 0, from, from.AddDays(7),
                "EXCLUSIVE", "0", 7, "1000000", [new(sku, "18000", "0")], true);
            Guid aProposal = Id(await Post(makerHttp, a + "/propose", aInput, 200));
            var aView = (await Catalog(checkerHttp, a)).Proposals.Single(x => x.Id == aProposal);
            Guid aPlan = Id(await Post(checkerHttp, a + "/approve", new App03CommercialApproveInput(Guid.NewGuid(), aProposal, aView.Hash, true), 200));
            Assert.Null(await Price(true));
            Guid order = await ConfirmA("first");
            string snapshot = await Confirmation(order);
            var initialStock = await Stock();
            var bInput = aInput with { CommandId = Guid.NewGuid(), ExpectedVersion = 1,
                TermsDays = 0, CreditCap = "0", EffectiveUntilUtc = from.AddDays(1), Quotes = [new(sku, "20000", "0")] };
            await Post(makerHttp, b + "/propose", bInput with { CommandId = Guid.NewGuid(), TermsDays = 7 }, 400);
            await Post(makerHttp, b + "/propose", bInput with { CommandId = Guid.NewGuid(), ExpectedVersion = 0 }, 409);
            await Post(makerHttp, b + "/propose", bInput with { CommandId = Guid.NewGuid(), EffectiveFromUtc = from.AddDays(-1) }, 409);
            await Post(checkerHttp, b + "/approve", new App03CommercialApproveInput(Guid.NewGuid(), aProposal, aView.Hash, true), 404);
            using (var denied = await warehouseHttp.GetAsync(b, ct)) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Guid self = Id(await Post(dualHttp, b + "/propose", bInput with { CommandId = Guid.NewGuid() }, 200));
            var selfView = (await Catalog(checkerHttp, b)).Proposals.Single(x => x.Id == self);
            Assert.Equal("COMMERCIAL_SELF_APPROVAL", (await Post(dualHttp, b + "/approve",
                new App03CommercialApproveInput(Guid.NewGuid(), self, selfView.Hash, true), 409)).GetProperty("code").GetString());

            Guid bProposal = Id(await Post(makerHttp, b + "/propose", bInput, 200));
            Assert.Equal(bProposal, Id(await Post(makerHttp, b + "/propose", bInput, 200)));
            await Post(makerHttp, a + "/propose", bInput, 409);
            await Post(makerHttp, b + "/propose", bInput with { Quotes = [new(sku, "21000", "0")] }, 409);
            var bView = (await Catalog(checkerHttp, b)).Proposals.Single(x => x.Id == bProposal);
            Assert.DoesNotContain((await Catalog(checkerHttp, a)).Proposals, x => x.Id == bProposal);
            Assert.DoesNotContain((await Catalog(peerHttp, b)).Proposals, x => x.Id == bProposal);
            Assert.Null(await Price(true));
            var approve = new App03CommercialApproveInput(Guid.NewGuid(), bProposal, bView.Hash, true);
            await Post(makerHttp, b + "/approve", approve, 403);
            await Post(peerHttp, b + "/approve", approve, 404);
            await using (var peerDb = new SqlConnection(peerCs))
            {
                Assert.Equal(1, await peerDb.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT COUNT(*) FROM dbo.C1Command WHERE TenantId=@Tenant AND ActorId=@Checker
                        AND CommandId=@Command AND Kind='B_COMMERCIAL_APPROVE' AND HttpStatus=404 AND ResultId IS NULL
                    """, new { Tenant = peer, Checker, Command = approve.CommandId }, cancellationToken: ct)));
            }
            Assert.Equal(peerBefore, await PeerFacts());
            await Post(checkerHttp, a + "/approve", approve with { CommandId = Guid.NewGuid() }, 404);
            await Post(checkerHttp, b + "/approve", approve with { CommandId = Guid.NewGuid(), ProposalHash = aView.Hash }, 409);
            // Fail after C1, plan, quote and link insert; the whole SQL transaction must roll back.
            await db.ExecuteAsync(new CommandDefinition("""
                CREATE TRIGGER dbo.TR_B01C_Inject ON dbo.App03CommercialApproval AFTER INSERT AS
                    THROW 51996, 'B01C controlled rollback', 1;
                """, cancellationToken: ct));
            try
            {
                var fault = await Assert.ThrowsAsync<SqlException>(() => c1.ApproveCommercial(checker, approve, ct, b: true));
                Assert.Equal(51996, fault.Number);
                Assert.Null(await c1.CommercialOutcome(checker, approve.CommandId, ct, b: true));
                Assert.Null(await Price(true));
                Assert.Equal(1, await db.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM dbo.F04PricePlan WHERE TenantId=@Tenant AND CustomerId=@Customer",
                    new { Tenant = tenant, Customer = customer }, cancellationToken: ct)));
                observations.Add(new { stage = "rollback", sqlError = fault.Number, receiptAbsent = true, bPriceAbsent = true });
            }
            finally { await db.ExecuteAsync(new CommandDefinition("DROP TRIGGER dbo.TR_B01C_Inject", cancellationToken: ct)); }
            Guid bPlan = Id(await Post(checkerHttp, b + "/approve", approve, 200));
            Assert.Equal(bPlan, Id(await Post(checkerHttp, b + "/approve", approve, 200)));
            using (var lookup = await checkerHttp.GetAsync(b + "/commands/" + approve.CommandId, ct))
            {
                Assert.Equal(HttpStatusCode.OK, lookup.StatusCode);
                Assert.Equal(bPlan, Id((await lookup.Content.ReadFromJsonAsync<JsonElement>(ct))));
            }
            using (var lookup = await checkerHttp.GetAsync(a + "/commands/" + approve.CommandId, ct))
                Assert.Equal(HttpStatusCode.NotFound, lookup.StatusCode);
            Assert.Equal(20000m, (await Price(true))?.UnitPrice);
            Assert.Equal(bPlan, (await Price(true))?.PlanId);
            Assert.Equal(18000m, (await Price(false))?.UnitPrice);
            Assert.Equal(aPlan, (await Price(false))?.PlanId);
            var afterOrder = await ConfirmA("after-B");
            var afterLine = JsonSerializer.Deserialize<JsonElement>(await Confirmation(afterOrder))[0];
            Assert.Equal(18000m, afterLine.GetProperty("UnitPriceSnapshot").GetDecimal());
            sql["aConfirmAfterB"] = afterLine;
            Assert.Equal(snapshot, await Confirmation(order));
            Assert.Equal(initialStock, await Stock());

            // Two new proposals compete for the same expected customer version.
            var future = bInput with { CommandId = Guid.NewGuid(), ExpectedVersion = 2,
                EffectiveFromUtc = from.AddDays(2), EffectiveUntilUtc = from.AddDays(4), Quotes = [new(sku, "22000", "0")] };
            Guid f1 = Id(await Post(makerHttp, b + "/propose", future, 200));
            Guid f2 = Id(await Post(makerHttp, b + "/propose", future with { CommandId = Guid.NewGuid() }, 200));
            var views = (await Catalog(checkerHttp, b)).Proposals;
            var raceInputs = new[] { f1, f2 }.Select(id => new App03CommercialApproveInput(Guid.NewGuid(), id,
                views.Single(x => x.Id == id).Hash, true)).ToArray();
            var results = await Task.WhenAll(raceInputs.Select(x => checkerHttp.PostAsJsonAsync(b + "/approve", x, ct)));
            try
            {
                Assert.Equal(new[] { 200, 409 }, results.Select(x => (int)x.StatusCode).Order().ToArray());
                observations.Add(new { stage = "version-race", statuses = results.Select(x => (int)x.StatusCode).ToArray() });
            }
            finally { foreach (var response in results) response.Dispose(); }
            // Distinct actual legacy non-lot SKU/customer. Seed the historical
            // synthetic price records, not a new B01C approval or sale.
            Guid legacySku = Applied(await c1.CreateSku(sales,
                new(Guid.NewGuid(), "B01C-LEGACY-SKU", "Legacy non-lot SKU", "EA"), ct));
            Guid legacyCustomer = Applied(await c1.SaveCustomer(sales,
                new(Guid.NewGuid(), null, null, "B01C-LEGACY-C", "Legacy commercial customer"), ct));
            Guid legacyPlan = Guid.NewGuid(), legacyQuote = Guid.NewGuid();
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.F04PricePlan(TenantId,Id,CustomerId,Version,TaxMode,OrderDiscount,
                    EffectiveFromUtc,EffectiveUntilUtc,Maker,Checker,ApprovedAtUtc,EvidenceRef)
                VALUES(@Tenant,@Plan,@Customer,1,'EXCLUSIVE',0,'2026-11-23T01:00:00','2026-11-30T01:00:00',
                    'legacy-maker','legacy-checker','2026-11-23T01:00:00','B01C-LEGACY-FIXTURE');
                INSERT dbo.C2CommercialPolicy(TenantId,Id,CustomerId,SkuId,Version,Decision,EffectiveFromUtc,EffectiveUntilUtc,
                    Maker,Checker,ApprovedAtUtc,EvidenceRef,UnitPrice,DiscountPerUnit,TaxRate,TermsDays,CreditCap,SellerTimeZone)
                VALUES(@Tenant,@Quote,@Customer,@Sku,1,'APPROVED','2026-11-23T01:00:00','2026-11-30T01:00:00',
                    'legacy-maker','legacy-checker','2026-11-23T01:00:00','B01C-LEGACY-FIXTURE',15000,0,0,0,0,'Asia/Ho_Chi_Minh');
                INSERT dbo.F04PlanQuote(TenantId,PlanId,PolicyId) VALUES(@Tenant,@Plan,@Quote);
                """, new { Tenant = tenant, Plan = legacyPlan, Quote = legacyQuote, Customer = legacyCustomer, Sku = legacySku },
                cancellationToken: ct));
            var legacyBefore = await Price(false, legacyCustomer, legacySku);
            Assert.Equal(new App01a2CommandService.FieldBPrice(legacyPlan, legacyQuote, 15000m), legacyBefore);
            Assert.Null(await Price(true, legacyCustomer, legacySku));
            var legacyScopeDenied = await Post(makerHttp, b + "/propose", bInput with
                { CommandId = Guid.NewGuid(), CustomerId = legacyCustomer, ExpectedVersion = 1 }, 404);
            Assert.Equal("COMMERCIAL_CUSTOMER_UNAVAILABLE", legacyScopeDenied.GetProperty("code").GetString());
            // Version 3 starts two days later. The old window must fail at
            // the stale-version gate before reaching SKU eligibility.
            var staleLegacyProbe = await Post(makerHttp, b + "/propose", bInput with
                { CommandId = Guid.NewGuid(), ExpectedVersion = 3, Quotes = [new(legacySku,"20000","0")] }, 409);
            Assert.Equal("COMMERCIAL_VERSION_STALE", staleLegacyProbe.GetProperty("code").GetString());
            // Use the already-approved latest start with a valid half-open
            // window and current version so this probe reaches the SKU guard.
            var legacySkuDenied = await Post(makerHttp, b + "/propose", future with
                { CommandId = Guid.NewGuid(), ExpectedVersion = 3, Quotes = [new(legacySku,"20000","0")] }, 404);
            Assert.Equal("COMMERCIAL_SKU_UNAVAILABLE", legacySkuDenied.GetProperty("code").GetString());
            Assert.DoesNotContain((await Catalog(makerHttp,b)).Skus, x => x.Id == legacySku);
            Assert.DoesNotContain((await Catalog(makerHttp,b)).Customers, x => x.Id == legacyCustomer);
            var legacyAfter = await Price(false, legacyCustomer, legacySku);
            Assert.Equal(legacyBefore, legacyAfter);
            observations.Add(new { stage = "actual-legacy-nonlot-price", legacyCustomer, legacySku, legacyPlan, legacyQuote,
                expected = 15000m, before = legacyBefore, after = legacyAfter, bScoped = await Price(true, legacyCustomer, legacySku),
                customerCode = legacyScopeDenied.GetProperty("code").GetString(), skuCode = legacySkuDenied.GetProperty("code").GetString() });

            // A customer with only B approval must not Confirm A or acquire a
            // legacy price via the B-only version, even on the same ready SKU.
            Guid bOnlyCustomer = Applied(await c1.SaveCustomer(sales,
                new(Guid.NewGuid(), null, null, "B01C-ONLY-B", "B-only commercial customer"), ct));
            var onlyInput = bInput with { CommandId = Guid.NewGuid(), CustomerId = bOnlyCustomer, ExpectedVersion = 0 };
            Guid onlyProposal = Id(await Post(makerHttp, b + "/propose", onlyInput, 200));
            var onlyView = (await Catalog(checkerHttp, b)).Proposals.Single(x => x.Id == onlyProposal);
            Guid onlyPlan = Id(await Post(checkerHttp, b + "/approve",
                new App03CommercialApproveInput(Guid.NewGuid(), onlyProposal, onlyView.Hash, true), 200));
            var onlyPrice = await Price(true, bOnlyCustomer, sku);
            Assert.Equal(20000m, onlyPrice?.UnitPrice);
            Assert.Equal(onlyPlan, onlyPrice?.PlanId);
            var onlyLegacy = await Price(false, bOnlyCustomer, sku);
            Assert.Null(onlyLegacy);
            Guid onlySelection = Applied(await c1.SelectAddress(sales, new(Guid.NewGuid(), bOnlyCustomer, null, null, null,
                new C1Address("VN", "HN", "DEV", "B01C only B", "Receiver")), ct));
            Guid onlyDraft = Applied(await commands.DraftC2(sales, new(Guid.NewGuid(), bOnlyCustomer, trip,
                onlySelection, [new(sku, 1)]), ct));
            var onlyConfirm = await commands.ConfirmC2(sales, new(Guid.NewGuid(), onlyDraft), ct);
            Rejected(onlyConfirm, "F04_PRICE_PLAN_REQUIRED");
            int onlySnapshots = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM dbo.AConfirmedLineSnapshot WHERE TenantId=@Tenant AND AOrderId=@Draft
                """, new { Tenant = tenant, Draft = onlyDraft }, cancellationToken: ct));
            Assert.Equal(0, onlySnapshots);
            observations.Add(new { stage = "only-B-cannot-confirm-A", bOnlyCustomer, onlyProposal, onlyPlan, onlyDraft,
                bPrice = onlyPrice, legacyPrice = onlyLegacy, confirmStatus = onlyConfirm.Status, onlyConfirm.ReasonCode,
                onlySnapshots });
            await ObservePrice("before-expiry", 20000m);
            await File.WriteAllTextAsync(clock, "2026-11-24T01:00:00.0000000Z", ct);
            await ObservePrice("half-open-expired", null);
            await File.WriteAllTextAsync(clock, "2026-11-25T01:00:00.0000000Z", ct);
            await ObservePrice("future-version-started", 22000m);

            // An INSERT with the correct marker and plan link is not the maker's
            // approved quote. Use a rolled-back owned scratch transaction so the
            // final raw SQL remains the ordinary three approved versions.
            var selected = Assert.IsType<App01a2CommandService.FieldBPrice>(await Price(true));
            Guid driftId = Guid.NewGuid();
            await using (var driftDb = await new TenantConnections(cfg, new TestEnvironment()).OpenApp02c1Async(sales, ct))
            {
                await using var driftTx = (SqlTransaction)await driftDb.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                await driftDb.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.C2CommercialPolicy(TenantId,Id,CustomerId,SkuId,Version,Decision,EffectiveFromUtc,EffectiveUntilUtc,
                        Maker,Checker,ApprovedAtUtc,EvidenceRef,UnitPrice,DiscountPerUnit,TaxRate,TermsDays,CreditCap,SellerTimeZone)
                    SELECT TenantId,@DriftId,CustomerId,SkuId,Version+1,Decision,EffectiveFromUtc,EffectiveUntilUtc,
                        Maker,Checker,ApprovedAtUtc,EvidenceRef,UnitPrice+1,DiscountPerUnit,TaxRate,TermsDays,CreditCap,SellerTimeZone
                    FROM dbo.C2CommercialPolicy WHERE TenantId=@Tenant AND Id=@Quote;
                    INSERT dbo.F04PlanQuote(TenantId,PlanId,PolicyId) VALUES(@Tenant,@Plan,@DriftId);
                    """, new { Tenant = tenant, DriftId = driftId, Quote = selected.QuotePolicyId, Plan = selected.PlanId }, driftTx, cancellationToken: ct));
                decimal injectedPrice = await driftDb.QuerySingleAsync<decimal>(new CommandDefinition("""
                    SELECT UnitPrice FROM dbo.C2CommercialPolicy WHERE TenantId=@Tenant AND Id=@DriftId
                    """, new { Tenant = tenant, DriftId = driftId }, driftTx, cancellationToken: ct));
                var refused = await App01a2CommandService.ReadB01CPrice(driftDb, driftTx, tenant, SalesActor, customer, sku, ct);
                observations.Add(new { stage = "unapproved-linked-quote", injectedPrice, selected.PlanId, selected.QuotePolicyId,
                    driftId, observed = refused });
                Assert.Equal(22001m, injectedPrice);
                Assert.Null(refused);
                await driftTx.RollbackAsync(ct);
            }
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM dbo.C2CommercialPolicy WHERE TenantId=@Tenant AND Id=@DriftId
                """, new { Tenant = tenant, DriftId = driftId }, cancellationToken: ct)));
            await ObservePrice("after-drift-rollback", 22000m);
            Assert.Equal(snapshot, await Confirmation(order));
            Assert.Equal(initialStock, await Stock());
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.App03CommercialCheckerGrant SET IsActive=0 WHERE TenantId=@Tenant AND ActorId=@Checker
                """, new { Tenant = tenant, Checker }, cancellationToken: ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new App02c1Service(new TenantConnections(cfg, new TestEnvironment()))
                .CommercialOutcome(checker, approve.CommandId, ct, b: true));
            await Post(checkerHttp, b + "/approve", approve, 403);
            // Same database via fresh service instances is a service reopen, not actual OS/launcher Resume.
            Assert.Equal(22000m, (await Price(true))?.UnitPrice);
            peerAfter = await PeerFacts();
            Assert.Equal(peerBefore, peerAfter);

            foreach (var (name, query) in new[] {
                ("plans","SELECT * FROM dbo.F04PricePlan WHERE TenantId=@Tenant AND CustomerId=@Customer ORDER BY Version"),
                ("quotes","SELECT * FROM dbo.C2CommercialPolicy WHERE TenantId=@Tenant AND CustomerId=@Customer ORDER BY Version"),
                ("links","SELECT l.* FROM dbo.F04PlanQuote l JOIN dbo.F04PricePlan p ON p.TenantId=l.TenantId AND p.Id=l.PlanId WHERE p.TenantId=@Tenant AND p.CustomerId=@Customer ORDER BY p.Version"),
                ("approvals","SELECT a.* FROM dbo.App03CommercialApproval a JOIN dbo.App03CommercialProposal p ON p.TenantId=a.TenantId AND p.Id=a.ProposalId WHERE p.TenantId=@Tenant AND p.CustomerId=@Customer ORDER BY a.PlanId"),
                ("proposals","SELECT * FROM dbo.App03CommercialProposal WHERE TenantId=@Tenant AND CustomerId=@Customer ORDER BY Id"),
                ("commands","SELECT ActorId,CommandId,Kind,CONVERT(varchar(64),RequestHash,2) RequestHash,HttpStatus,Code,ResultId FROM dbo.C1Command WHERE TenantId=@Tenant AND Kind IN ('A_COMMERCIAL_PROPOSE','A_COMMERCIAL_APPROVE','B_COMMERCIAL_PROPOSE','B_COMMERCIAL_APPROVE') ORDER BY ActorId,CommandId") })
                sql.Add(name, await ReadEvidenceRows(query, customer));
            foreach (var (label, id) in new[] { ("legacy", legacyCustomer), ("bOnly", bOnlyCustomer) })
            {
                foreach (var (suffix, query) in new[] {
                    ("Plans","SELECT * FROM dbo.F04PricePlan WHERE TenantId=@Tenant AND CustomerId=@Customer ORDER BY Version"),
                    ("Quotes","SELECT * FROM dbo.C2CommercialPolicy WHERE TenantId=@Tenant AND CustomerId=@Customer ORDER BY Version"),
                    ("Links","SELECT l.* FROM dbo.F04PlanQuote l JOIN dbo.F04PricePlan p ON p.TenantId=l.TenantId AND p.Id=l.PlanId WHERE p.TenantId=@Tenant AND p.CustomerId=@Customer ORDER BY p.Version"),
                    ("Approvals","SELECT a.* FROM dbo.App03CommercialApproval a JOIN dbo.App03CommercialProposal p ON p.TenantId=a.TenantId AND p.Id=a.ProposalId WHERE p.TenantId=@Tenant AND p.CustomerId=@Customer"),
                    ("Proposals","SELECT * FROM dbo.App03CommercialProposal WHERE TenantId=@Tenant AND CustomerId=@Customer ORDER BY Id") })
                    sql.Add(label + suffix, await ReadEvidenceRows(query, id));
            }
            // Exercise the same SQL exporter with real empty and nonempty inventories.
            Assert.Equal(0, ((JsonElement)sql["legacyApprovals"]).GetArrayLength());
            Assert.Equal(0, ((JsonElement)sql["legacyProposals"]).GetArrayLength());
            Assert.Equal(1, ((JsonElement)sql["legacyPlans"]).GetArrayLength());
            Assert.Equal(1, ((JsonElement)sql["legacyQuotes"]).GetArrayLength());
            Assert.Equal(1, ((JsonElement)sql["legacyLinks"]).GetArrayLength());
            Assert.Equal(1, ((JsonElement)sql["bOnlyApprovals"]).GetArrayLength());
            Assert.Equal(1, ((JsonElement)sql["bOnlyPlans"]).GetArrayLength());
            Assert.Equal(1, ((JsonElement)sql["bOnlyProposals"]).GetArrayLength());
            Assert.Equal(1, ((JsonElement)sql["bOnlyQuotes"]).GetArrayLength());
            Assert.Equal(1, ((JsonElement)sql["bOnlyLinks"]).GetArrayLength());
            Assert.Equal(legacyPlan, ((JsonElement)sql["legacyPlans"])[0].GetProperty("Id").GetGuid());
            Assert.Equal(legacyQuote, ((JsonElement)sql["legacyQuotes"])[0].GetProperty("Id").GetGuid());
            Assert.Equal(15000m, ((JsonElement)sql["legacyQuotes"])[0].GetProperty("UnitPrice").GetDecimal());
            Assert.Equal(onlyPlan, ((JsonElement)sql["bOnlyPlans"])[0].GetProperty("Id").GetGuid());
            Assert.Equal(20000m, ((JsonElement)sql["bOnlyQuotes"])[0].GetProperty("UnitPrice").GetDecimal());
            var rawPlans = (JsonElement)sql["plans"];
            var rawQuotes = (JsonElement)sql["quotes"];
            Assert.Equal(3, rawPlans.GetArrayLength());
            Assert.Equal(3, rawQuotes.GetArrayLength());
            Assert.Equal(new[] { 18000m, 20000m, 22000m }, rawQuotes.EnumerateArray().Select(q => q.GetProperty("UnitPrice").GetDecimal()).ToArray());
            Assert.Equal(new[] { 1, 2, 3 }, rawPlans.EnumerateArray().Select(q => q.GetProperty("Version").GetInt32()).ToArray());
            Assert.Equal(3, ((JsonElement)sql["links"]).GetArrayLength());
            Assert.Equal(3, ((JsonElement)sql["approvals"]).GetArrayLength());
            sql["aSnapshot"] = snapshot; sql["stockBefore"] = initialStock; sql["stockAfter"] = await Stock();
            completed = true;

            async Task<JsonElement> ReadEvidenceRows(string query, Guid customerId)
            {
                // A scalar FOR JSON PATH subquery can be SQL NULL for zero rows.
                // Normalize only that empty rowset in SQL; do not swallow query or JSON errors.
                string json = await db.QuerySingleAsync<string>(new CommandDefinition(
                    "SELECT ISNULL((" + query + " FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]')",
                    new { Tenant = tenant, Customer = customerId }, cancellationToken: ct));
                return ParseB01CEvidenceRows(json);
            }

            async Task<JsonElement> Post<T>(HttpClient http, string route, T body, int expected)
            {
                using var response = await http.PostAsJsonAsync(route, body, ct);
                // Retain the durable rejection code even when an HTTP status
                // assertion fails. Do not record arbitrary response bodies.
                JsonElement result = default;
                string? code = null;
                if (response.Content.Headers.ContentType?.MediaType == "application/json")
                {
                    result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                    if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("code", out var value)
                        && value.ValueKind == JsonValueKind.String)
                        code = value.GetString();
                }
                observations.Add(new { route, expected, actual = (int)response.StatusCode, code });
                Assert.Equal(expected, (int)response.StatusCode);
                if (expected == 403) return default;
                return result;
            }
            static Guid Id(JsonElement result) => result.GetProperty("id").GetGuid();
            async Task<App03CommercialCatalog> Catalog(HttpClient client, string route) =>
                (await client.GetFromJsonAsync<App03CommercialCatalog>(route, ct))!;
            async Task ObservePrice(string stage, decimal? expected)
            {
                var scoped = await Price(true);
                var legacy = await Price(false);
                observations.Add(new { stage, expected, scoped, legacy });
                Assert.Equal(expected, scoped?.UnitPrice);
                Assert.Equal(18000m, legacy?.UnitPrice);
                Assert.Equal(aPlan, legacy?.PlanId);
            }
            async Task<App01a2CommandService.FieldBPrice?> Price(bool scoped, Guid? priceCustomer = null, Guid? priceSku = null)
            {
                await using var read = await new TenantConnections(cfg, new TestEnvironment()).OpenApp02c1Async(sales, ct);
                await using var tx = (SqlTransaction)await read.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var result = scoped ? await App01a2CommandService.ReadB01CPrice(read, tx, tenant, SalesActor, priceCustomer ?? customer, priceSku ?? sku, ct)
                    : await App01a2CommandService.ReadFieldBPrice(read, tx, tenant, SalesActor, priceCustomer ?? customer, priceSku ?? sku, ct);
                await tx.CommitAsync(ct);
                return result;
            }
            async Task<Guid> ConfirmA(string label)
            {
                Guid selection = Applied(await c1.SelectAddress(sales, new(Guid.NewGuid(), customer, null, null, null,
                    new C1Address("VN", "HN", "DEV", "B01C " + label, "Receiver")), ct));
                Guid draft = Applied(await commands.DraftC2(sales, new(Guid.NewGuid(), customer, trip, selection, [new(sku, 1)]), ct));
                Applied(await commands.ConfirmC2(sales, new(Guid.NewGuid(), draft), ct));
                return draft;
            }
            async Task<string> Confirmation(Guid draft) => await db.QuerySingleAsync<string>(new CommandDefinition("""
                SELECT (SELECT s.* FROM dbo.AConfirmedLineSnapshot s WHERE TenantId=@Tenant AND AOrderId=@Draft
                    FOR JSON PATH, INCLUDE_NULL_VALUES)
                """, new { Tenant = tenant, Draft = draft }, cancellationToken: ct));
            async Task<string> PeerFacts()
            {
                await using var other = new SqlConnection(peerCs);
                var facts = new Dictionary<string, string>();
                foreach (var table in new[] { "Customer", "Sku", "StockLocation", "F04PricePlan", "C2CommercialPolicy",
                    "F04PlanQuote", "App03CommercialProposal", "App03CommercialApproval", "BusinessSource", "LedgerEffect",
                    "PhysicalStockBalance", "StockPool", "StockRight", "BQuota", "SaleDelivery", "ReceivableOpenItem" })
                    facts[table] = await other.QuerySingleAsync<string>(new CommandDefinition(
                        "SELECT (SELECT * FROM dbo." + table + " FOR JSON PATH, INCLUDE_NULL_VALUES)", cancellationToken: ct));
                return JsonSerializer.Serialize(facts);
            }
            async Task<decimal[]> Stock()
            {
                var row = (IDictionary<string,object>)await db.QuerySingleAsync(new CommandDefinition("""
                    SELECT p.OnHandBaseQuantity AS quantity,p.AllocatedBaseQuantity AS allocated,b.OnHandCostAmount AS value,
                        (SELECT COUNT(*) FROM dbo.BQuota) AS quota,
                        (SELECT COUNT(*) FROM dbo.SaleDelivery) AS sales,
                        (SELECT COUNT(*) FROM dbo.ReceivableOpenItem) AS ar,
                        (SELECT COUNT(*) FROM dbo.LedgerEffect) AS ledger
                    FROM dbo.StockPool p JOIN dbo.PhysicalStockBalance b
                        ON b.TenantId=p.TenantId AND b.StockLocationId=p.StockLocationId AND b.SkuId=p.SkuId
                    WHERE p.TenantId=@Tenant AND p.StockLocationId=@Warehouse AND p.SkuId=@Sku
                    """, new { Tenant = tenant, Warehouse = warehouse, Sku = sku }, cancellationToken: ct));
                return row.Values.Select(v => Convert.ToDecimal(v)).ToArray();
            }
        }
        finally
        {
            await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory, $"b01c-{tenant}-commercial",
                new { schema = "DEV_B01C_COMMERCIAL_SQL_V1", scope = "SIGNED_TESTSERVER_SQL",
                    tenant, fixtureNonce = scratch.Nonce, sourceHeadSha = FailureDiagnostics.Sha(
                        Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"), attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    customer, sku, warehouse, completed, peerBefore, peerAfter, observations, rawSql = sql }, CancellationToken.None);
            File.Delete(clock);
            Directory.Delete(directory);
        }
    }
}
