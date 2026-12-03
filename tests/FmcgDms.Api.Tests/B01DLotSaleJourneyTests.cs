using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using FmcgDms.Api.Persistence;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    // Setup uses real command services; signed HTTP goes only to the explicit
    // isolated Kestrel verifier. Browser/TCP recovery retains its separate
    // process boundary; no ordinary API write admission is implied.
    [Theory]
    [InlineData("tenant-a", false)]
    [InlineData("tenant-b", false)]
    [InlineData("tenant-a", true)]
    [InlineData("tenant-b", true)]
    public async Task B01D_signed_lot_sale_atomic_posting_and_recovery(string tenant, bool partialReturn)
    {
        const string route = "/api/synthetic/app02d2/b01d/sales";
        const string preview = "/api/synthetic/app02d2/b01d/preview";
        const string legacy = "/api/synthetic/app02d2/sales";
        await using var scratch = new SqlScratchFixture();
        await scratch.InitializeAsync();
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), scratch.Nonce)).FullName;
        string clock = Path.Combine(directory, "clock.utc");
        string peer = tenant == "tenant-a" ? "tenant-b" : "tenant-a";
        string cs = tenant == "tenant-a" ? scratch.TenantAConnectionString : scratch.TenantBConnectionString;
        string peerCs = tenant == "tenant-a" ? scratch.TenantBConnectionString : scratch.TenantAConnectionString;
        var observations = new List<object>();
        var checkpoints = new List<object>();
        var raw = new Dictionary<string, JsonElement>();
        bool completed = false;
        bool browserVerify = Environment.GetEnvironmentVariable("B01D_BROWSER_VERIFY") == "1";
        string? peerBefore = null, peerAfter = null;
        Guid sku = Guid.Empty, warehouse = Guid.Empty, trip = Guid.Empty, vehicle = Guid.Empty, right = Guid.Empty;
        Guid manifest = Guid.Empty, plan = Guid.Empty, source = Guid.Empty;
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
                        (@Tenant,@WarehouseActor,'warehouse',1,'B01D-fixture'),
                        (@Tenant,@SalesActor,'sales',1,'B01D-fixture'),
                        (@Tenant,@CashierActor,'cashier',1,'B01D-fixture');
                    """, new { Tenant = id, WarehouseActor, SalesActor, CashierActor }, cancellationToken: ct));
            }
            var cfg = Configuration(scratch, clock);
            cfg["App03:B01DVerifier"] = "true";
            cfg["App02D4:Nonce"] = scratch.Nonce;
            cfg["App02D4:PartnerKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            cfg["App02D4:Origin"] = "http://127.0.0.1:51889";
            cfg["urls"] = "http://127.0.0.1:51889";
            var connections = new TenantConnections(cfg, new TestEnvironment());
            Assert.True(connections.UsesB01DVerifier);
            var c1 = new App02c1Service(connections);
            var commands = new App01a2CommandService(connections);
            var sales = Principal(tenant, SalesActor, "sales");
            var wh = Principal(tenant, WarehouseActor, "warehouse");
            var checker = Principal(tenant, Checker, App03CommercialRules.CheckerRole);
            await using var db = new SqlConnection(cs);
            await db.OpenAsync(ct);
            (trip, vehicle) = await PrepareTrip(db, tenant, "B01D-T", new DateTime(2026, 11, 23));

            sku = Applied(await c1.CreateSku(sales, new(Guid.NewGuid(), "B01D-SKU", "B01D lot SKU", "EA"), ct));
            warehouse = Applied(await c1.SaveWarehouse(wh, new(Guid.NewGuid(), null, null, "B01D-MAIN"), ct));
            string version = (await c1.Warehouses(wh, ct)).Single(w => w.Id == warehouse).Version;
            Guid ready = Applied(await c1.PrepareReceipt(wh, new(Guid.NewGuid(), warehouse, version, sku, "EA", "1", true), ct));
            var earlyReceipt = await c1.PostReceipt(wh, new(Guid.NewGuid(), warehouse, "B01D-EARLY", null, true,
                [new(sku, "4", "EARLY", "2026-11-24", "12000")]), ct);
            Assert.Equal("APPLIED", earlyReceipt.Code);
            Assert.NotNull(earlyReceipt.Id);
            var lateReceipt = await c1.PostReceipt(wh, new(Guid.NewGuid(), warehouse, "B01D-LATE", null, true,
                [new(sku, "6", "LATE", "2026-11-30", "12000")]), ct);
            Assert.Equal("APPLIED", lateReceipt.Code);
            Assert.NotNull(lateReceipt.Id);
            Applied(await c1.PromoteSalesStock(wh,
                new(Guid.NewGuid(), ready, warehouse, sku, version, "10", "120000", true), ct));
            Guid customer = Applied(await c1.SaveCustomer(sales,
                new(Guid.NewGuid(), null, null, "B01D-C", "B01D customer"), ct));
            var from = DateTimeOffset.Parse(ClockStart);
            var aInput = new App03CommercialProposalInput(Guid.NewGuid(), customer, 0, from,
                from.AddDays(7), "EXCLUSIVE", "0", 7, "1000000", [new(sku, "18000", "0")], true);
            Guid aProposal = Applied(await c1.ProposeCommercial(sales, aInput, ct));
            string aHash = (await c1.CommercialCatalog(checker, ct)).Proposals.Single(x => x.Id == aProposal).Hash;
            Applied(await c1.ApproveCommercial(checker, new(Guid.NewGuid(), aProposal, aHash, true), ct));
            var address = new C1Address("VN", "HN", "DEV", "01 B01D", "Receiver");
            Guid selection = Applied(await c1.SelectAddress(sales,
                new(Guid.NewGuid(), customer, null, null, null, address), ct));
            Guid order = Applied(await commands.DraftC2(sales, new(Guid.NewGuid(), customer, trip, selection, [new(sku, 3)]), ct));
            Guid confirm = Applied(await commands.ConfirmC2(sales, new(Guid.NewGuid(), order), ct));
            Guid line = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM dbo.AOrderLine WHERE TenantId=@Tenant AND AOrderId=@Order",
                new { Tenant = tenant, Order = order }, cancellationToken: ct));
            Applied(await commands.ReserveC2(wh, new C2ReserveInput(Guid.NewGuid(), order, line, warehouse, 3, confirm), ct));
            Guid quotaSource = Applied(await commands.GrantB01BQuota(wh, NewQuota(trip, warehouse, sku, 5), ct));
            right = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT r.Id FROM dbo.StockRight r JOIN dbo.BusinessSourceLine l
                    ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind='B';
                """, new { Tenant = tenant, Source = quotaSource }, cancellationToken: ct));
            Assert.Equal("APPLIED", (await commands.OpenB01BVehicle(wh,
                new(Guid.NewGuid(), trip, right, true), ct)).Status);
            Applied(await commands.LoadB01B(wh, new C3LoadInput(Guid.NewGuid(), trip, [new(right, 5, 4)]), ct));
            manifest = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT Id FROM dbo.TripManifestLine WHERE TenantId=@Tenant AND StockRightId=@Right;
                """, new { Tenant = tenant, Right = right }, cancellationToken: ct));

            // Existing guarded D2 address binding and trusted cash-witness
            // fixture boundary. The selection is a real C1 command; no sale
            // or payment posting is pre-seeded. Evidence is not supplied by
            // a client verification flag.
            Guid shipTo = Guid.NewGuid();
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.ShipToSnapshot(Id,TenantId,CustomerId,DisplayName,Address,CapturedAtUtc)
                VALUES(@ShipTo,@Tenant,@Customer,@Recipient,@Address,@Now);
                INSERT dbo.D2ShipToBinding(TenantId,CustomerId,ShipToSnapshotId,SelectionId)
                VALUES(@Tenant,@Customer,@ShipTo,@Selection);
                INSERT dbo.VerifiedCashEvidence(TenantId,EvidenceRef,TripId,CustomerId,ShipToSnapshotId,
                    PaymentMethod,VerificationStatus,VerifiedAmount,VerifiedBy,VerifiedAtUtc)
                SELECT @Tenant,w.Ref,@Trip,@Customer,@ShipTo,'CASH','VERIFIED',40000,@CashierActor,@Now
                FROM (VALUES ('B01D-CASH-1'),('B01D-CASH-2'),('B01D-CASH-3')) w(Ref);
                """, new { Tenant = tenant, Customer = customer, ShipTo = shipTo, Selection = selection,
                    Trip = trip, address.Recipient, Address = string.Join(", ", address.Line, address.Locality,
                        address.Region, address.Country), Now = from.UtcDateTime, CashierActor }, cancellationToken: ct));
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
            peerBefore = await B01DSaleDigest(peerCs);
            string probeKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await using var probe = await StartB01BProcess(scratch, probeKey, ct, b01d: true);
            using var http = RecoveryClient(probe.BaseAddress, tenant, SalesActor, "sales", probeKey);
            using var other = RecoveryClient(probe.BaseAddress, peer, SalesActor, "sales", probeKey);
            using var warehouseHttp = RecoveryClient(probe.BaseAddress, tenant, WarehouseActor, "warehouse", probeKey);

            D2SaleInput NewSale(string cash = "B01D-CASH-1", decimal qty = 2, decimal amount = 40000) =>
                new(SalesActor, Guid.NewGuid().ToString("N"), "B01D-S-" + Guid.NewGuid().ToString("N"),
                    trip, customer, shipTo, selection, null, manifest, sku, qty, amount, cash);

            // Literal independent oracle order: MAIN Q/V, vehicle Q/V,
            // pool Q/allocated/free, A held, B consumed, deliveries, cash,
            // allocation, AR gross/applied/net, COGS, custody, issue EARLY/LATE.
            decimal[] loaded = [6,72000,4,48000,6,4,2,3,0,0,0,0,0,0,0,0,0,0,0];
            decimal[] sold = [6,72000,2,24000,6,4,2,3,2,1,40000,40000,40000,40000,0,24000,40000,1,1];
            decimal[] soldAll = [6,72000,0,0,6,4,2,3,4,2,80000,80000,80000,80000,0,48000,80000,1,3];
            await Check("loaded", loaded);
            var disabled = Configuration(scratch, clock);
            Assert.False(new TenantConnections(disabled, new TestEnvironment()).UsesB01DVerifier);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new App01c2BPostingService(
                new TenantConnections(disabled, new TestEnvironment())).PostB01DSale(sales, NewSale(), ct));
            Rejected(await Send(http, route, NewSale()), "APP03_B_PRICE_PLAN_REQUIRED");

            var bInput = aInput with { CommandId = Guid.NewGuid(), ExpectedVersion = 1, TermsDays = 0,
                EffectiveUntilUtc = from.AddHours(2), CreditCap = "0", Quotes = [new(sku, "20000", "0")] };
            Guid bProposal = Applied(await c1.ProposeCommercial(sales, bInput, ct, b: true));
            string bHash = (await c1.CommercialCatalog(checker, ct, b: true)).Proposals.Single(x => x.Id == bProposal).Hash;
            plan = Applied(await c1.ApproveCommercial(checker,
                new(Guid.NewGuid(), bProposal, bHash, true), ct, b: true));
            // Expiry at the exact half-open boundary, within the same
            // business day: this must be a price rejection, not trip-day denial.
            await File.WriteAllTextAsync(clock, from.AddHours(2).UtcDateTime.ToString("O"), ct);
            Rejected(await Send(http, route, NewSale()), "APP03_B_PRICE_PLAN_REQUIRED");
            await File.WriteAllTextAsync(clock, ClockStart, ct);
            Rejected(await Send(http, legacy, NewSale()), "APP03_B_SKU_UNSUPPORTED");
            Rejected(await Send(http, route, NewSale(amount: 39999)), "APP03_B_EXACT_CASH_REQUIRED");
            Rejected(await Send(http, route, NewSale(amount: 40001)), "APP03_B_EXACT_CASH_REQUIRED");
            Rejected(await Send(http, route, NewSale() with { CustomerCreditReservationId = Guid.NewGuid() }), "APP03_B_UNSUPPORTED_INPUT");
            Rejected(await Send(http, route, NewSale() with { PendingBankEvidenceRef = "B01D-BANK",
                ReceivedCashAmount = 0, VerificationEvidenceRef = "" }), "APP03_B_UNSUPPORTED_INPUT");
            Rejected(await Send(http, route, NewSale("MISSING")), "CASH_EVIDENCE_NOT_VERIFIED");
            Rejected(await Send(http, route, NewSale(qty: 0.5m, amount: 10000)), "APP03_B_UNSUPPORTED_INPUT");
            Rejected(await Send(http, route, NewSale() with { TripManifestLineId = Guid.NewGuid() }), "B_LOADED_RIGHT_NOT_FOUND");
            using (var denied = await other.PostAsJsonAsync(route, NewSale(), ct))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using (var denied = await warehouseHttp.PostAsJsonAsync(route, NewSale(), ct))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var catalog = (await http.GetFromJsonAsync<D2Workspace>("/api/synthetic/app02d2/trips/" + trip, ct))!;
            Assert.True(catalog.LotSaleVerifier);
            var lotLine = Assert.Single(catalog.Lines);
            Assert.Equal(manifest, lotLine.TripManifestLineId);
            Assert.True(lotLine.LotTracked);
            Assert.Equal(4m, lotLine.AvailableQuantity);
            Assert.Null(lotLine.UnitPrice);
            observations.Add(new { stage = "field-catalog-before", lotLine, catalog.LotSaleVerifier });
            var sale = NewSale();
            using (var result = await http.PostAsJsonAsync(preview, sale, ct))
            {
                Assert.Equal(HttpStatusCode.OK, result.StatusCode);
                var value = (await result.Content.ReadFromJsonAsync<D2SalePreview>(ct))!;
                Assert.Equal(40000m, value.Payable);
                Assert.Equal(40000m, value.ReceiptApplied);
                Assert.Equal(0m, value.Receivable);
                Assert.Equal(24000m, value.Cost);
                observations.Add(new { stage = "preview", value });
            }
            await Check("no-posting-before-sale", loaded);

            string beforeRollback = await B01DSaleDigest(cs);
            await db.ExecuteAsync(new CommandDefinition("""
                CREATE TRIGGER dbo.TR_B01D_Rollback ON dbo.F03LotIssue AFTER INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    THROW 51995,'B01D controlled issue rollback.',1;
                END;
                """, cancellationToken: ct));
            try
            {
                var fault = await Assert.ThrowsAsync<SqlException>(() =>
                    new App01c2BPostingService(connections).PostB01DSale(sales, sale, ct));
                Assert.Equal(51995, fault.Number);
                Assert.Equal(beforeRollback, await B01DSaleDigest(cs));
                using var absent = await http.GetAsync(OutcomeUrl(sale), ct);
                Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
                observations.Add(new { stage = "rollback", fault = fault.Number, digest = beforeRollback });
            }
            finally { await db.ExecuteAsync(new CommandDefinition("DROP TRIGGER dbo.TR_B01D_Rollback;", cancellationToken: ct)); }
            await Check("rollback-no-effects", loaded);
            var recoveredSale = await CommitB01DAndRestart(scratch, cs, peerCs, clock, tenant, sale, browserVerify, ct);
            sale = recoveredSale.Original;
            source = recoveredSale.SourceId;
            observations.Add(recoveredSale.Evidence);
            await Check("first-sale", sold);
            var afterCatalog = (await http.GetFromJsonAsync<D2Workspace>("/api/synthetic/app02d2/trips/" + trip, ct))!;
            Assert.Equal(2m, Assert.Single(afterCatalog.Lines).AvailableQuantity);
            Assert.Equal(source, Assert.Single(afterCatalog.RecentSales!).SourceId);
            observations.Add(new { stage = "field-catalog-after", afterCatalog.Lines, afterCatalog.RecentSales });
            using (var lookup = await http.GetAsync(OutcomeUrl(sale), ct))
            {
                Assert.Equal(HttpStatusCode.OK, lookup.StatusCode);
                var stored = (await lookup.Content.ReadFromJsonAsync<BusinessCommandOutcome>(ct))!;
                Assert.Equal(source, stored.SourceId);
                Assert.True(stored.Replayed);
            }
            var replay = await Send(http, route, sale);
            Assert.True(replay.Replayed);
            Assert.Equal(source, replay.SourceId);
            Assert.Equal("CONFLICT", (await Send(http, route, sale with { ReceivedCashAmount = 39999 }, 409)).Status);
            Assert.Equal("CONFLICT", (await Send(http, legacy, sale, 409)).Status);
            Rejected(await Send(http, route, NewSale()), "CASH_EVIDENCE_ALREADY_USED");
            await Check("replay-no-duplicate", sold);

            // Revoke the actual grant; neither replay nor lookup is authorized.
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.App02ActorRoleGrant SET IsActive=0 WHERE TenantId=@Tenant AND ActorId=@SalesActor AND RoleCode='sales';
                """, new { Tenant = tenant, SalesActor }, cancellationToken: ct));
            using (var denied = await http.GetAsync(OutcomeUrl(sale), ct)) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using (var denied = await http.PostAsJsonAsync(route, sale, ct)) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.App02ActorRoleGrant SET IsActive=1 WHERE TenantId=@Tenant AND ActorId=@SalesActor AND RoleCode='sales';
                """, new { Tenant = tenant, SalesActor }, cancellationToken: ct));

            // Two different signed commands and witnesses compete for the
            // remaining two loaded units. Exactly one may consume them.
            if (!partialReturn)
            {
                var race = await Task.WhenAll(Send(http, route, NewSale("B01D-CASH-2")),
                    Send(http, route, NewSale("B01D-CASH-3")));
                Assert.Single(race, x => x.Status == "APPLIED");
                Assert.Single(race, x => x.Status == "REJECTED" && x.ReasonCode == "B_QUOTA_INSUFFICIENT");
                observations.Add(new { stage = "race", outcomes = race });
                await Check("race-no-oversale", soldAll);
            }
            else
                await Check("partial-sale-before-return", sold);

            foreach (var (name, query) in new[] {
                ("deliveries", "SELECT * FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND StockRightId=@Right ORDER BY Id"),
                ("pricing", "SELECT p.* FROM dbo.App03BSalePricing p JOIN dbo.SaleDelivery d ON d.TenantId=p.TenantId AND d.Id=p.SaleDeliveryId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right ORDER BY p.SaleDeliveryId"),
                ("issues", "SELECT i.*,l.Code FROM dbo.F03LotIssue i JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.DeliveryId JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right ORDER BY i.DeliveryId,i.LotId"),
                ("receipts", "SELECT c.* FROM dbo.CashReceipt c JOIN dbo.SaleDelivery d ON d.TenantId=c.TenantId AND d.Id=c.SaleDeliveryId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right ORDER BY c.Id"),
                ("allocations", "SELECT a.* FROM dbo.ReceiptAllocation a JOIN dbo.CashReceipt c ON c.TenantId=a.TenantId AND c.Id=a.CashReceiptId JOIN dbo.SaleDelivery d ON d.TenantId=c.TenantId AND d.Id=c.SaleDeliveryId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right ORDER BY a.Id"),
                ("receivables", "SELECT a.* FROM dbo.ReceivableOpenItem a JOIN dbo.SaleDelivery d ON d.TenantId=a.TenantId AND d.Id=a.SaleDeliveryId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right ORDER BY a.Id"),
                ("ledger", "SELECT e.* FROM dbo.LedgerEffect e JOIN dbo.SaleDelivery d ON d.TenantId=e.TenantId AND d.BusinessSourceLineId=e.BusinessSourceLineId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right ORDER BY e.Id"),
                ("commands", "SELECT c.*,s.TripId FROM dbo.BusinessCommand c JOIN dbo.D2SaleCommandScope s ON s.TenantId=c.TenantId AND s.CommandRowId=c.Id WHERE c.TenantId=@Tenant AND s.TripId=@Trip ORDER BY c.Id"),
                ("saleSources", "SELECT s.* FROM dbo.BusinessSource s JOIN dbo.SaleDelivery d ON d.TenantId=s.TenantId AND d.BusinessSourceId=s.Id WHERE d.TenantId=@Tenant AND d.StockRightId=@Right ORDER BY s.Id")
            })
            {
                string json = await db.QuerySingleAsync<string>(new CommandDefinition(
                    "SELECT ISNULL((" + query + " FOR JSON PATH, INCLUDE_NULL_VALUES),N'[]')",
                    new { Tenant = tenant, Right = right, Trip = trip }, cancellationToken: ct));
                raw[name] = ParseB01CEvidenceRows(json);
            }
            int salesCount = partialReturn ? 1 : 2;
            Assert.Equal(salesCount, raw["deliveries"].GetArrayLength());
            Assert.Equal(salesCount, raw["pricing"].GetArrayLength());
            Assert.All(raw["pricing"].EnumerateArray(), p =>
            {
                Assert.Equal(plan, p.GetProperty("PlanId").GetGuid());
                Assert.Equal("VND", p.GetProperty("Currency").GetString());
                Assert.Equal(20000m, p.GetProperty("UnitPrice").GetDecimal());
            });
            Assert.Equal(partialReturn ? 2 : 3, raw["issues"].GetArrayLength());
            Assert.Equal(salesCount, raw["receipts"].GetArrayLength());
            Assert.Equal(salesCount, raw["allocations"].GetArrayLength());
            Assert.Equal(salesCount, raw["receivables"].GetArrayLength());
            Assert.Equal(6 * salesCount, raw["ledger"].GetArrayLength());

            // Cash must move into the fund before D3 can return/release.
            var settlement = new App01dCashierUnloadService(connections);
            var cashier = Principal(tenant, CashierActor, "cashier");
            Rejected(await settlement.UnloadD3Async(wh, NewUnload(trip), ct), "CUSTODY_NOT_SETTLED");
            decimal cashTotal = partialReturn ? 40000m : 80000m;
            Guid offer = Applied(await settlement.OfferD3Async(sales,
                new OfferCashHandoverCommand(SalesActor, Guid.NewGuid().ToString("N"),
                    "B01D-O-" + Guid.NewGuid().ToString("N"), trip, cashTotal), ct));
            Applied(await settlement.AcceptApp03CashAsync(cashier,
                new App03CashCount(CashierActor, Guid.NewGuid().ToString("N"),
                    "B01D-A-" + Guid.NewGuid().ToString("N"), trip, offer, cashTotal), ct));
            var unload = NewUnload(trip);
            string beforeExit = await B01DSaleDigest(cs);
            await db.ExecuteAsync(new CommandDefinition("""
                CREATE TRIGGER dbo.TR_B01D_ExitRollback ON dbo.D3BQuotaRelease AFTER INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    THROW 51994,'B01D controlled post-sale return rollback.',1;
                END;
                """, cancellationToken: ct));
            try
            {
                var fault = await Assert.ThrowsAsync<SqlException>(() => settlement.UnloadD3Async(wh, unload, ct));
                Assert.Equal(51994, fault.Number);
                Assert.Equal(beforeExit, await B01DSaleDigest(cs));
                Assert.Null(await settlement.D3Outcome(wh, trip, unload.ProducerId, unload.CommandId, ct));
            }
            finally { await db.ExecuteAsync(new CommandDefinition("DROP TRIGGER dbo.TR_B01D_ExitRollback;", cancellationToken: ct)); }
            Guid returned = Applied(await settlement.UnloadD3Async(wh, unload, ct));
            Assert.True((await settlement.UnloadD3Async(wh, unload, ct)).Replayed);
            Rejected(await settlement.UnloadD3Async(wh, NewUnload(trip), ct));
            var report = await settlement.D3Report(wh, trip, ct);
            Assert.Equal(0m, report.Custody);
            Assert.Equal(cashTotal, report.Fund);
            Assert.Equal(0m, report.BQuota);
            Assert.Equal(3m, report.AHold);
            Assert.Equal(0m, report.TripQty);
            Assert.Equal(0m, report.TripCost);
            Assert.Equal("RECONCILING", report.TripStatus);
            // The stock/AR/lot issue oracle still describes only B sales,
            // not the paired custody/fund transfer. Physical and pool change.
            decimal[] returnedFacts = partialReturn
                ? [8,96000,0,0,8,3,5,3,2,1,40000,40000,40000,40000,0,24000,40000,1,1]
                : [6,72000,0,0,6,3,3,3,4,2,80000,80000,80000,80000,0,48000,80000,1,3];
            await Check("post-sale-return", returnedFacts);
            // Independently inspect immutable return rows and the actual free
            // lot equation by using the existing warehouse precheck.
            var release = await db.QuerySingleAsync<(decimal Released,decimal NeverLoaded)>(new CommandDefinition("""
                SELECT ReleasedBaseQuantity AS Released,NeverLoadedBaseQuantity AS NeverLoaded
                FROM dbo.D3BQuotaRelease WHERE TenantId=@Tenant AND TripUnloadId=@Source AND StockRightId=@Right;
                """, new { Tenant = tenant, Source = returned, Right = right }, cancellationToken: ct));
            Assert.Equal(partialReturn ? 3m : 1m, release.Released);
            Assert.Equal(1m, release.NeverLoaded);
            var returnedLots = (await db.QueryAsync<(string Code,decimal Quantity)>(new CommandDefinition("""
                SELECT l.Code,u.Quantity FROM dbo.App03LotUnload u
                JOIN dbo.F03Lot l ON l.TenantId=u.TenantId AND l.Id=u.LotId
                WHERE u.TenantId=@Tenant AND u.ManifestLineId=@Manifest;
                """, new { Tenant = tenant, Manifest = manifest }, cancellationToken: ct))).ToArray();
            if (partialReturn) Assert.Equal(("LATE",2m), Assert.Single(returnedLots));
            else Assert.Empty(returnedLots);
            var readiness = (await commands.BReadinessC3(wh, warehouse, null, ct))!;
            var pair = Assert.Single(readiness.Pairs);
            Assert.Equal(partialReturn ? 5m : 3m, pair.PoolFree);
            Assert.Equal(0m, pair.Lots.Single(x => x.Code == "EARLY").FreeQuantity);
            Assert.Equal(partialReturn ? 5m : 3m, pair.Lots.Single(x => x.Code == "LATE").FreeQuantity);
            Assert.Equal(pair.PoolFree, pair.EligibleFree);
            foreach (var (name, query) in new[] {
                ("rightAfter", "SELECT * FROM dbo.StockRight WHERE TenantId=@Tenant AND Id=@Right"),
                ("quotaRelease", "SELECT * FROM dbo.D3BQuotaRelease WHERE TenantId=@Tenant AND StockRightId=@Right"),
                ("unloadLines", "SELECT * FROM dbo.D3TripUnloadLine WHERE TenantId=@Tenant AND StockRightId=@Right ORDER BY TripManifestLineId"),
                ("lotUnload", "SELECT u.*,l.Code FROM dbo.App03LotUnload u JOIN dbo.F03Lot l ON l.TenantId=u.TenantId AND l.Id=u.LotId WHERE u.TenantId=@Tenant AND u.ManifestLineId=@Manifest ORDER BY u.LotId")
            })
            {
                string json = await db.QuerySingleAsync<string>(new CommandDefinition(
                    "SELECT ISNULL((" + query + " FOR JSON PATH, INCLUDE_NULL_VALUES),N'[]')",
                    new { Tenant = tenant, Right = right, Manifest = manifest }, cancellationToken: ct));
                raw[name] = ParseB01CEvidenceRows(json);
            }
            observations.Add(new { stage = "return", returned, released = release.Released,
                neverLoaded = release.NeverLoaded, returnedLots = returnedLots.Select(x => new { x.Code,x.Quantity }), report });
            peerAfter = await B01DSaleDigest(peerCs);
            Assert.Equal(peerBefore, peerAfter);
            completed = true;

            string OutcomeUrl(D2SaleInput input) => legacy + "/" + input.ProducerId + "/" + input.CommandId + "?tripId=" + trip;
            async Task<BusinessCommandOutcome> Send(HttpClient client, string url, D2SaleInput input, int expected = 200)
            {
                using var response = await client.PostAsJsonAsync(url, input, ct);
                string responseBody = await response.Content.ReadAsStringAsync(ct);
                if ((int)response.StatusCode != expected)
                    lock (observations) observations.Add(new { url, input.CommandId, expected, actual = (int)response.StatusCode, responseBody });
                Assert.Equal(expected, (int)response.StatusCode);
                var result = JsonSerializer.Deserialize<BusinessCommandOutcome>(responseBody,
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                Assert.NotNull(result);
                lock (observations) observations.Add(new { url, input.CommandId, expected, actual = (int)response.StatusCode, result });
                return result;
            }
            async Task Check(string stage, decimal[] expected)
            {
                await using var read = new SqlConnection(cs);
                var row = (IDictionary<string, object>)await read.QuerySingleAsync(new CommandDefinition("""
                    SELECT w.OnHandBaseQuantity AS mainQ,w.OnHandCostAmount AS mainV,
                        v.OnHandBaseQuantity AS vehicleQ,v.OnHandCostAmount AS vehicleV,
                        p.OnHandBaseQuantity AS poolQ,p.AllocatedBaseQuantity AS allocated,
                        p.OnHandBaseQuantity-p.AllocatedBaseQuantity AS free,
                        (SELECT SUM(GrantedBaseQuantity-ConsumedBaseQuantity-ReleasedBaseQuantity)
                            FROM dbo.StockRight WHERE TenantId=@Tenant AND SkuId=@Sku AND RightKind='A') AS aHeld,
                        r.ConsumedBaseQuantity AS bConsumed,
                        (SELECT COUNT(*) FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND StockRightId=@Right) AS deliveries,
                        COALESCE((SELECT SUM(c.ReceivedAmount) FROM dbo.CashReceipt c JOIN dbo.SaleDelivery d
                            ON d.TenantId=c.TenantId AND d.Id=c.SaleDeliveryId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right),0) AS cash,
                        COALESCE((SELECT SUM(a.AppliedAmount) FROM dbo.ReceiptAllocation a JOIN dbo.CashReceipt c
                            ON c.TenantId=a.TenantId AND c.Id=a.CashReceiptId JOIN dbo.SaleDelivery d
                            ON d.TenantId=c.TenantId AND d.Id=c.SaleDeliveryId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right),0) AS allocatedCash,
                        COALESCE((SELECT SUM(a.OriginalAmount) FROM dbo.ReceivableOpenItem a JOIN dbo.SaleDelivery d
                            ON d.TenantId=a.TenantId AND d.Id=a.SaleDeliveryId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right),0) AS gross,
                        COALESCE((SELECT SUM(a.AppliedAmount) FROM dbo.ReceivableOpenItem a JOIN dbo.SaleDelivery d
                            ON d.TenantId=a.TenantId AND d.Id=a.SaleDeliveryId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right),0) AS applied,
                        COALESCE((SELECT SUM(a.OutstandingAmount) FROM dbo.ReceivableOpenItem a JOIN dbo.SaleDelivery d
                            ON d.TenantId=a.TenantId AND d.Id=a.SaleDeliveryId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right),0) AS net,
                        COALESCE((SELECT SUM(e.AmountDelta) FROM dbo.LedgerEffect e JOIN dbo.SaleDelivery d
                            ON d.TenantId=e.TenantId AND d.BusinessSourceLineId=e.BusinessSourceLineId
                            WHERE d.TenantId=@Tenant AND d.StockRightId=@Right AND e.EffectKey='COGS'),0) AS cogs,
                        COALESCE((SELECT SUM(e.AmountDelta) FROM dbo.LedgerEffect e JOIN dbo.SaleDelivery d
                            ON d.TenantId=e.TenantId AND d.BusinessSourceLineId=e.BusinessSourceLineId
                            WHERE d.TenantId=@Tenant AND d.StockRightId=@Right AND e.EffectKey='CASH-CUSTODY'),0) AS custody,
                        COALESCE((SELECT SUM(i.Quantity) FROM dbo.F03LotIssue i JOIN dbo.SaleDelivery d
                            ON d.TenantId=i.TenantId AND d.Id=i.DeliveryId JOIN dbo.F03Lot l
                            ON l.TenantId=i.TenantId AND l.Id=i.LotId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right AND l.Code='EARLY'),0) AS early,
                        COALESCE((SELECT SUM(i.Quantity) FROM dbo.F03LotIssue i JOIN dbo.SaleDelivery d
                            ON d.TenantId=i.TenantId AND d.Id=i.DeliveryId JOIN dbo.F03Lot l
                            ON l.TenantId=i.TenantId AND l.Id=i.LotId WHERE d.TenantId=@Tenant AND d.StockRightId=@Right AND l.Code='LATE'),0) AS late
                    FROM dbo.PhysicalStockBalance w
                    JOIN dbo.PhysicalStockBalance v ON v.TenantId=w.TenantId AND v.SkuId=w.SkuId AND v.StockLocationId=@Vehicle
                    JOIN dbo.StockPool p ON p.TenantId=w.TenantId AND p.StockLocationId=w.StockLocationId AND p.SkuId=w.SkuId
                    JOIN dbo.StockRight r ON r.TenantId=w.TenantId AND r.Id=@Right
                    WHERE w.TenantId=@Tenant AND w.StockLocationId=@Warehouse AND w.SkuId=@Sku;
                    """, new { Tenant = tenant, Sku = sku, Warehouse = warehouse, Vehicle = vehicle, Right = right },
                    cancellationToken: ct));
                var actual = row.Values.Select(Convert.ToDecimal).ToArray();
                checkpoints.Add(new { stage, columns = row.Keys.ToArray(), expected, actual });
                Assert.Equal(expected, actual);
            }
        }
        finally
        {
            await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory, $"b01d-{tenant}-lot-sale-{(partialReturn ? "partial" : "race")}",
                new { schema = "DEV_B01D_LOT_SALE_SQL_V1", scope = browserVerify ? "BROWSER_Kestrel_SQL_ISOLATED" : "SIGNED_KESTREL_TCP_SQL_ISOLATED",
                    tenant, fixtureNonce = scratch.Nonce, sourceHeadSha = FailureDiagnostics.Sha(
                        Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ??
                        Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"), attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    completed, browserVerify, partialReturn, sku, warehouse, trip, vehicle, right, manifest, plan, source, peerBefore, peerAfter, observations, checkpoints, raw },
                CancellationToken.None);
            File.Delete(clock);
            Directory.Delete(directory);
        }
    }
}
