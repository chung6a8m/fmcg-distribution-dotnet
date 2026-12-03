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
    // First B01E slice: isolated signed Kestrel settlement and close.
    // Real catalog/receipt/price/quota commands, trusted fixture witnesses.
    // Mixed retains an A reservation at MAIN (A vehicle load and successor
    // execution, browser, and persistent Owner launcher are later gates).
    [Theory]
    [InlineData("tenant-a", false)]
    [InlineData("tenant-b", false)]
    [InlineData("tenant-a", true)]
    [InlineData("tenant-b", true)]
    public async Task B01E1_signed_daily_settlement_close(string tenant, bool mixed)
    {
        const string opsActor = "b01e1-ops";
        const string assigneeActor = "b01e1-assignee";
        const string accountant = "b01e1-accountant";
        const string reconciler = "b01e1-reconciler";
        const string ownerActor = "b01e1-owner";
        await using var scratch = new SqlScratchFixture();
        await scratch.InitializeAsync();
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), scratch.Nonce)).FullName;
        string clock = Path.Combine(directory, "clock.utc");
        string peer = tenant == "tenant-a" ? "tenant-b" : "tenant-a";
        string cs = tenant == "tenant-a" ? scratch.TenantAConnectionString : scratch.TenantBConnectionString;
        string peerCs = tenant == "tenant-a" ? scratch.TenantBConnectionString : scratch.TenantAConnectionString;
        var observations = new List<object>();
        var raw = new Dictionary<string, JsonElement>();
        bool completed = false;
        string? peerBefore = null, peerAfter = null;
        Guid sku = Guid.Empty, warehouse = Guid.Empty, trip = Guid.Empty, vehicle = Guid.Empty, right = Guid.Empty;
        Guid manifest = Guid.Empty, plan = Guid.Empty, source = Guid.Empty, delivery = Guid.Empty;
        Guid reportId = Guid.Empty, aLine = Guid.Empty;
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
                        (@Tenant,@WarehouseActor,'warehouse',1,'B01E1-fixture'),
                        (@Tenant,@SalesActor,'sales',1,'B01E1-fixture'),
                        (@Tenant,@CashierActor,'cashier',1,'B01E1-fixture');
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
            (trip, vehicle) = await PrepareTrip(db, tenant, "B01E1-T", new DateTime(2026, 11, 23));

            sku = Applied(await c1.CreateSku(sales, new(Guid.NewGuid(), "B01E1-SKU", "B01E1 lot SKU", "EA"), ct));
            warehouse = Applied(await c1.SaveWarehouse(wh, new(Guid.NewGuid(), null, null, "B01E1-MAIN"), ct));
            string version = (await c1.Warehouses(wh, ct)).Single(w => w.Id == warehouse).Version;
            Guid ready = Applied(await c1.PrepareReceipt(wh, new(Guid.NewGuid(), warehouse, version, sku, "EA", "1", true), ct));
            var earlyReceipt = await c1.PostReceipt(wh, new(Guid.NewGuid(), warehouse, "B01E1-EARLY", null, true,
                [new(sku, "4", "EARLY", "2026-11-24", "12000")]), ct);
            Assert.Equal("APPLIED", earlyReceipt.Code);
            Assert.NotNull(earlyReceipt.Id);
            var lateReceipt = await c1.PostReceipt(wh, new(Guid.NewGuid(), warehouse, "B01E1-LATE", null, true,
                [new(sku, "6", "LATE", "2026-11-30", "12000")]), ct);
            Assert.Equal("APPLIED", lateReceipt.Code);
            Assert.NotNull(lateReceipt.Id);
            Applied(await c1.PromoteSalesStock(wh,
                new(Guid.NewGuid(), ready, warehouse, sku, version, "10", "120000", true), ct));
            Guid customer = Applied(await c1.SaveCustomer(sales,
                new(Guid.NewGuid(), null, null, "B01E1-C", "B01E1 customer"), ct));
            var from = DateTimeOffset.Parse(ClockStart);
            var aInput = new App03CommercialProposalInput(Guid.NewGuid(), customer, 0, from,
                from.AddDays(7), "EXCLUSIVE", "0", 7, "1000000", [new(sku, "18000", "0")], true);
            Guid aProposal = Applied(await c1.ProposeCommercial(sales, aInput, ct));
            string aHash = (await c1.CommercialCatalog(checker, ct)).Proposals.Single(x => x.Id == aProposal).Hash;
            Applied(await c1.ApproveCommercial(checker, new(Guid.NewGuid(), aProposal, aHash, true), ct));
            var address = new C1Address("VN", "HN", "DEV", "01 B01E1", "Receiver");
            Guid selection = Applied(await c1.SelectAddress(sales,
                new(Guid.NewGuid(), customer, null, null, null, address), ct));
            if (mixed)
            {
                Guid order = Applied(await commands.DraftC2(sales, new(Guid.NewGuid(), customer, trip, selection, [new(sku, 3)]), ct));
                Guid confirm = Applied(await commands.ConfirmC2(sales, new(Guid.NewGuid(), order), ct));
                aLine = await db.QuerySingleAsync<Guid>(new CommandDefinition(
                    "SELECT Id FROM dbo.AOrderLine WHERE TenantId=@Tenant AND AOrderId=@Order",
                    new { Tenant = tenant, Order = order }, cancellationToken: ct));
                Applied(await commands.ReserveC2(wh, new C2ReserveInput(Guid.NewGuid(), order, aLine, warehouse, 3, confirm), ct));
            }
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
                FROM (VALUES ('B01E1-CASH-1')) w(Ref);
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
            var bInput = aInput with { CommandId = Guid.NewGuid(), ExpectedVersion = 1, TermsDays = 0,
                EffectiveUntilUtc = from.AddHours(2), CreditCap = "0", Quotes = [new(sku, "20000", "0")] };
            Guid bProposal = Applied(await c1.ProposeCommercial(sales, bInput, ct, b: true));
            string bHash = (await c1.CommercialCatalog(checker, ct, b: true)).Proposals.Single(x => x.Id == bProposal).Hash;
            plan = Applied(await c1.ApproveCommercial(checker,
                new(Guid.NewGuid(), bProposal, bHash, true), ct, b: true));
            // Only admission/scope witnesses are provisioned directly. No
            // sale, cash handover, accounting, return, or close is seeded.
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy) VALUES
                    (@Tenant,@Ops,'tenant_ops',1,'B01E1-fixture'),
                    (@Tenant,@Assignee,'trip_assignee',1,'B01E1-fixture'),
                    (@Tenant,@Owner,'owner',1,'B01E1-fixture');
                INSERT dbo.App05TripOperator(TenantId,TripId,ActorId,IsActive) VALUES
                    (@Tenant,@Trip,@Ops,1),(@Tenant,@Trip,@Assignee,1);
                INSERT d4app.TripProfile(TripId) VALUES(@Trip);
                INSERT d4app.ActorRole(ActorId,RoleCode,IsActive) VALUES
                    (@Accountant,'accountant',1),(@Reconciler,'reconciler',1);
                """, new { Tenant = tenant, Trip = trip, Ops = opsActor, Assignee = assigneeActor,
                    Owner = ownerActor, Accountant = accountant, Reconciler = reconciler }, cancellationToken: ct));

            peerBefore = await B01E1PeerDigest(peerCs);
            string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await using var host = await StartB01BProcess(scratch, key, ct, b01d: true, b01e: true);
            using var field = RecoveryClient(host.BaseAddress, tenant, SalesActor, "sales", key);
            using var cashier = RecoveryClient(host.BaseAddress, tenant, CashierActor, "cashier", key);
            using var kho = RecoveryClient(host.BaseAddress, tenant, WarehouseActor, "warehouse", key);
            using var ops = RecoveryClient(host.BaseAddress, tenant, opsActor, "tenant_ops", key);
            using var other = RecoveryClient(host.BaseAddress, peer, opsActor, "tenant_ops", key);
            using var accounting = RecoveryClient(host.BaseAddress, tenant, accountant, "accountant", key);
            using var reconciliation = RecoveryClient(host.BaseAddress, tenant, reconciler, "reconciler", key);
            using var owner = RecoveryClient(host.BaseAddress, tenant, ownerActor, "owner", key);
            string tripUrl = "/api/synthetic/app05/trip-close/trips/" + trip;
            const string d3 = "/api/synthetic/app02d3";
            const string d4 = "/api/synthetic/app02d4/accounting";
            const string saleUrl = "/api/synthetic/app02d2/b01d/sales";
            await Get(ops, tripUrl, "before-sale");
            using (var denied = await other.GetAsync(tripUrl, ct))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using (var denied = await kho.GetAsync(tripUrl, ct))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

            var sale = new D2SaleInput(SalesActor, Guid.NewGuid().ToString("N"),
                "B01E1-S-" + Guid.NewGuid().ToString("N"), trip, customer, shipTo, selection,
                null, manifest, sku, 2, 40000, "B01E1-CASH-1");
            source = Applied(await Command(field, saleUrl, sale, "sale"));
            delivery = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT Id FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND BusinessSourceId=@Source;
                """, new { Tenant = tenant, Source = source }, cancellationToken: ct));
            var replay = await Command(field, saleUrl, sale, "sale-replay");
            Assert.True(replay.Replayed);
            Assert.Equal(source, replay.SourceId);

            Rejected(await Command(kho, d3 + "/unload", NewUnload(trip), "unsettled-unload"), "CUSTODY_NOT_SETTLED");
            Guid offer = Applied(await Command(field, d3 + "/offer",
                new OfferCashHandoverCommand(SalesActor, Guid.NewGuid().ToString("N"),
                    "B01E1-O-" + Guid.NewGuid().ToString("N"), trip, 40000), "offer"));
            Applied(await Command(cashier, d3 + "/accept",
                new App03CashCount(CashierActor, Guid.NewGuid().ToString("N"),
                    "B01E1-A-" + Guid.NewGuid().ToString("N"), trip, offer, 40000), "accept"));
            var unload = NewUnload(trip);
            Guid returned = Applied(await Command(kho, d3 + "/unload", unload, "return"));
            var returnReplay = await Command(kho, d3 + "/unload", unload, "return-replay");
            Assert.True(returnReplay.Replayed);
            Assert.Equal(returned, returnReplay.SourceId);
            var settled = await Get(kho, d3 + "/trips/" + trip, "settled");
            Assert.Equal("RECONCILING", settled.GetProperty("tripStatus").GetString());
            Assert.Equal(0m, settled.GetProperty("custody").GetDecimal());
            Assert.Equal(40000m, settled.GetProperty("fund").GetDecimal());
            Assert.Equal(0m, settled.GetProperty("tripQty").GetDecimal());
            Assert.Equal(0m, settled.GetProperty("bQuota").GetDecimal());
            Assert.Equal(mixed ? 3m : 0m, settled.GetProperty("aHold").GetDecimal());

            var beforeAccounting = await Get(ops, tripUrl, "before-accounting");
            Assert.False(beforeAccounting.GetProperty("canClose").GetBoolean());
            Assert.Contains(beforeAccounting.GetProperty("work").EnumerateArray(),
                x => x.GetProperty("sourceKind").GetString() == "D4_RECONCILIATION");

            await Post(accounting, d4 + "/" + delivery + "/receive",
                new { transportId = Guid.NewGuid().ToString("D") }, "accounting-receive");
            await Post(accounting, d4 + "/" + delivery + "/post",
                new { transportId = Guid.NewGuid().ToString("D") }, "accounting-post");
            var cutoff = from.AddHours(1);
            await File.WriteAllTextAsync(clock, cutoff.UtcDateTime.ToString("O"), ct);
            reportId = Guid.NewGuid();
            var reconciled = await Post(reconciliation, d4 + "/reconcile",
                new { from = from.AddMinutes(-1), cutoff, asOf = cutoff, unknownScope = false, requestId = reportId },
                "reconcile");
            Assert.Equal("RECONCILED_OK", reconciled.GetProperty("report").GetProperty("status").GetString());
            Assert.Equal(reportId, reconciled.GetProperty("report").GetProperty("id").GetGuid());

            var readyToClose = await Get(ops, tripUrl, "ready");
            if (mixed)
            {
                Assert.Equal("NEEDS_ASSIGNMENT", readyToClose.GetProperty("state").GetString());
                Assert.False(readyToClose.GetProperty("canClose").GetBoolean());
                var pending = Assert.Single(readyToClose.GetProperty("work").EnumerateArray());
                Assert.Equal("A_REMAINDER", pending.GetProperty("sourceKind").GetString());
                Assert.Equal(aLine, pending.GetProperty("sourceId").GetGuid());
                await Post(ops, tripUrl + "/follow-ups", new
                {
                    commandId = Guid.NewGuid(), sourceKind = "A_REMAINDER", sourceId = aLine,
                    assignee = assigneeActor, dueAt = from.AddDays(1).ToString("O"),
                    nextAction = "Review and assign successor trip", reason = "Undelivered A",
                    expectedRevision = readyToClose.GetProperty("revision").GetString()
                }, "assign-a");
                readyToClose = await Get(ops, tripUrl, "assigned");
                Assert.Equal("READY_WITH_WORK", readyToClose.GetProperty("state").GetString());
            }
            else
            {
                Assert.Equal("READY", readyToClose.GetProperty("state").GetString());
                Assert.Empty(readyToClose.GetProperty("work").EnumerateArray());
            }
            Assert.True(readyToClose.GetProperty("canClose").GetBoolean());
            var close = new { commandId = Guid.NewGuid(), expectedRevision = readyToClose.GetProperty("revision").GetString() };
            var closeReceipt = await Post(ops, tripUrl + "/close", close, "close");
            var closeReplay = await Post(ops, tripUrl + "/close", close, "close-replay");
            Assert.True(JsonElement.DeepEquals(closeReceipt, closeReplay));
            Assert.Equal(close.commandId, closeReceipt.GetProperty("commandId").GetGuid());
            Assert.Equal(trip, closeReceipt.GetProperty("tripId").GetGuid());
            var closed = await Get(ops, tripUrl, "closed");
            string expectedStatus = mixed ? "CLOSED_WITH_OPEN_CASES" : "CLOSED";
            Assert.Equal(expectedStatus, closed.GetProperty("status").GetString());
            Assert.False(closed.GetProperty("canClose").GetBoolean());
            var lookup = await Get(ops, tripUrl + "/closure", "closure");
            Assert.True(JsonElement.DeepEquals(closeReceipt, lookup.GetProperty("closure")));
            Assert.Equal(mixed ? 1 : 0, lookup.GetProperty("currentOpenWorkCount").GetInt32());
            var overview = await Get(owner, "/api/synthetic/app03/owner-overview", "owner-report");
            Assert.Equal(tenant, overview.GetProperty("tenantId").GetString());
            CheckMetric("ar-b", "VND", delivery, "relatedId", 0m);
            CheckMetric("cogs", "VND", delivery, "relatedId", 24000m);
            CheckMetric("b-quota", "EA", right, "id", 0m);
            CheckMetric("trip-qty", "EA", trip, "id", 0m);
            CheckMetric("trip-value", "VND", trip, "id", 0m);
            CheckMetric("custody", "VND", trip, "relatedId", 0m);
            CheckMetric("fund", "VND", trip, "relatedId", 40000m);

            void CheckMetric(string metric, string unit, Guid id, string fieldName, decimal expected)
            {
                var bucket = Assert.Single(overview.GetProperty("metrics").EnumerateArray(), x =>
                    x.GetProperty("metric").GetString() == metric && x.GetProperty("unit").GetString() == unit);
                var matches = bucket.GetProperty("sources").EnumerateArray().Where(x =>
                    x.TryGetProperty(fieldName, out var field) && field.ValueKind == JsonValueKind.String &&
                    field.TryGetGuid(out var value) && value == id).ToArray();
                Assert.NotEmpty(matches);
                Assert.All(matches, x => Assert.Equal(JsonValueKind.String, x.GetProperty("value").ValueKind));
                Assert.Equal(expected, matches.Sum(x => decimal.Parse(x.GetProperty("value").GetString()!,
                    System.Globalization.CultureInfo.InvariantCulture)));
            }

            // Independent literal SQL checks, distinct from API projections.
            foreach (var (name, query) in new[]
            {
                ("balances", "SELECT StockLocationId,OnHandBaseQuantity,OnHandCostAmount FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND SkuId=@Sku AND StockLocationId IN (@Warehouse,@Vehicle)"),
                ("right", "SELECT * FROM dbo.StockRight WHERE TenantId=@Tenant AND Id=@Right"),
                ("pool", "SELECT OnHandBaseQuantity,AllocatedBaseQuantity FROM dbo.StockPool WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku"),
                ("aRights", "SELECT Id,GrantedBaseQuantity,ConsumedBaseQuantity,ReleasedBaseQuantity,Status FROM dbo.StockRight WHERE TenantId=@Tenant AND SkuId=@Sku AND TripId=@Trip AND RightKind='A'"),
                ("release", "SELECT * FROM dbo.D3BQuotaRelease WHERE TenantId=@Tenant AND StockRightId=@Right"),
                ("return", "SELECT * FROM dbo.D3TripUnloadLine WHERE TenantId=@Tenant AND StockRightId=@Right"),
                ("lotReturn", "SELECT u.Quantity,l.Code FROM dbo.App03LotUnload u JOIN dbo.F03Lot l ON l.TenantId=u.TenantId AND l.Id=u.LotId WHERE u.TenantId=@Tenant AND u.ManifestLineId=@Manifest"),
                ("trip", "SELECT Id,Status FROM dbo.Trip WHERE TenantId=@Tenant AND Id=@Trip"),
                ("delivery", "SELECT * FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND BusinessSourceId=@Source"),
                ("ar", "SELECT * FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant AND SaleDeliveryId=@Delivery"),
                ("finance", "SELECT * FROM d4app.AccountingReportLine WHERE ReportId=@ReportId AND DeliveryId=@Delivery"),
                ("closure", "SELECT TenantId,TripId,ClosureId,ActorId,CommandId,ExpectedRevision,Status,OpenWorkCount,HandoffId,JSON_QUERY(Snapshot) AS Snapshot FROM dbo.App05TripClosure WHERE TenantId=@Tenant AND TripId=@Trip"),
                ("assignments", "SELECT TenantId,TripId,SourceKind,SourceId,FollowUpId,ActorId,CommandId,Assignee,DueAt,AssignedAt FROM dbo.App05FollowUpAssignment WHERE TenantId=@Tenant AND TripId=@Trip"),
                ("cashReceipt", "SELECT Id,TenantId,TripId,ReceivedAmount FROM dbo.CashReceipt WHERE TenantId=@Tenant AND TripId=@Trip"),
                ("cashOffer", "SELECT Id,TenantId,TripId,SourceLineId,OfferedAmount FROM dbo.CashHandoverOffer WHERE TenantId=@Tenant AND TripId=@Trip"),
                ("cashAcceptance", "SELECT Id,TenantId,TripId,OfferId,SourceLineId,AcceptedAmount FROM dbo.CashHandoverAcceptance WHERE TenantId=@Tenant AND TripId=@Trip"),
                ("cashLedger", "SELECT e.Id,e.BusinessSourceLineId,e.LedgerKind,e.AmountDelta,s.Id AS BusinessSourceId FROM dbo.LedgerEffect e JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind IN ('CUSTODY','FUND')")
            })
            {
                string json = await db.QuerySingleAsync<string>(new CommandDefinition(
                    "SELECT ISNULL((" + query + " FOR JSON PATH, INCLUDE_NULL_VALUES),N'[]')",
                    new { Tenant = tenant, Sku = sku, Warehouse = warehouse, Vehicle = vehicle, Right = right,
                        Manifest = manifest, Trip = trip, Source = source, Delivery = delivery, ReportId = reportId },
                    cancellationToken: ct));
                raw[name] = ParseB01CEvidenceRows(json);
            }
            var main = raw["balances"].EnumerateArray().Single(x => x.GetProperty("StockLocationId").GetGuid() == warehouse);
            var veh = raw["balances"].EnumerateArray().Single(x => x.GetProperty("StockLocationId").GetGuid() == vehicle);
            Assert.Equal(8m, main.GetProperty("OnHandBaseQuantity").GetDecimal());
            Assert.Equal(96000m, main.GetProperty("OnHandCostAmount").GetDecimal());
            Assert.Equal(0m, veh.GetProperty("OnHandBaseQuantity").GetDecimal());
            Assert.Equal(0m, veh.GetProperty("OnHandCostAmount").GetDecimal());
            var pool = Assert.Single(raw["pool"].EnumerateArray());
            Assert.Equal(8m, pool.GetProperty("OnHandBaseQuantity").GetDecimal());
            Assert.Equal(mixed ? 3m : 0m, pool.GetProperty("AllocatedBaseQuantity").GetDecimal());
            var bRight = Assert.Single(raw["right"].EnumerateArray());
            Assert.Equal(5m, bRight.GetProperty("GrantedBaseQuantity").GetDecimal());
            Assert.Equal(2m, bRight.GetProperty("ConsumedBaseQuantity").GetDecimal());
            Assert.Equal(3m, bRight.GetProperty("ReleasedBaseQuantity").GetDecimal());
            if (mixed)
            {
                var aRight = Assert.Single(raw["aRights"].EnumerateArray());
                Assert.Equal(3m, aRight.GetProperty("GrantedBaseQuantity").GetDecimal());
                Assert.Equal(0m, aRight.GetProperty("ConsumedBaseQuantity").GetDecimal());
                Assert.Equal(0m, aRight.GetProperty("ReleasedBaseQuantity").GetDecimal());
            }
            else Assert.Empty(raw["aRights"].EnumerateArray());
            var released = Assert.Single(raw["release"].EnumerateArray());
            Assert.Equal(3m, released.GetProperty("ReleasedBaseQuantity").GetDecimal());
            Assert.Equal(1m, released.GetProperty("NeverLoadedBaseQuantity").GetDecimal());
            Assert.Equal(2m, Assert.Single(raw["return"].EnumerateArray()).GetProperty("BaseQuantity").GetDecimal());
            Assert.Equal(2m, Assert.Single(raw["lotReturn"].EnumerateArray()).GetProperty("Quantity").GetDecimal());
            Assert.Equal(mixed ? "LATE" : "EARLY", Assert.Single(raw["lotReturn"].EnumerateArray()).GetProperty("Code").GetString());
            Assert.Equal(expectedStatus, Assert.Single(raw["trip"].EnumerateArray()).GetProperty("Status").GetString());
            Assert.Equal(0m, Assert.Single(raw["ar"].EnumerateArray()).GetProperty("OutstandingAmount").GetDecimal());
            var finance = Assert.Single(raw["finance"].EnumerateArray());
            Assert.Equal("RECONCILED_OK", finance.GetProperty("Status").GetString());
            Assert.Equal(2m, finance.GetProperty("ExpectedQuantity").GetDecimal());
            Assert.Equal(40000m, finance.GetProperty("ExpectedGross").GetDecimal());
            Assert.Equal(0m, finance.GetProperty("ExpectedAr").GetDecimal());
            Assert.Equal(24000m, finance.GetProperty("ExpectedCost").GetDecimal());
            foreach (string name in new[] { "Quantity", "Gross", "Ar", "Cost" })
                Assert.Equal(finance.GetProperty("Expected" + name).GetDecimal(), finance.GetProperty("Actual" + name).GetDecimal());

            peerAfter = await B01E1PeerDigest(peerCs);
            Assert.Equal(peerBefore, peerAfter);
            completed = true;

            async Task<JsonElement> Get(HttpClient client, string url, string stage)
            {
                using var response = await client.GetAsync(url, ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                observations.Add(new { stage, result });
                return result;
            }
            async Task<JsonElement> Post(HttpClient client, string url, object input, string stage)
            {
                using var response = await client.PostAsJsonAsync(url, input, ct);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                observations.Add(new { stage, result });
                return result;
            }
            async Task<BusinessCommandOutcome> Command(HttpClient client, string url, object input, string stage)
                => (await Post(client, url, input, stage)).Deserialize<BusinessCommandOutcome>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        }
        finally
        {
            await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory, $"b01e1-{tenant}-{(mixed ? "mixed-held" : "b-only")}",
                new { schema = "DEV_B01E1_DAILY_CLOSE_SQL_V1", scope = "SIGNED_KESTREL_SQL_ISOLATED",
                    tenant, mixed, fixtureNonce = scratch.Nonce, sourceHeadSha = FailureDiagnostics.Sha(
                        Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ??
                        Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"), attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    completed, sku, warehouse, trip, vehicle, right, manifest, plan, source, delivery, reportId, aLine, peerBefore, peerAfter, observations, raw },
                CancellationToken.None);
            File.Delete(clock);
            Directory.Delete(directory);
        }
    }

    // Extend the B01D digest to the new finance/close lanes.
    private async Task<string> B01E1PeerDigest(string connectionString)
    {
        var rows = new List<string> { await B01DSaleDigest(connectionString) };
        await using var db = new SqlConnection(connectionString);
        foreach (var (table, key) in new[]
        {
            ("dbo.App05TripClosure", "TenantId,TripId"),
            ("dbo.App05TripCloseRejection", "TenantId,ActorId,CommandId"),
            ("dbo.App05FollowUp", "TenantId,TripId,SourceKind,SourceId"),
            ("dbo.App05FollowUpAssignment", "EventId"),
            ("d4app.AccountingReport", "Id"),
            ("d4app.AccountingReportLine", "ReportId,SourceLineId"),
            ("d4app.AccountingCase", "Id"),
            ("d4app.AccountingCorrection", "Id"),
            ("d4accounting.Receipt", "Id"),
            ("d4accounting.Posting", "Id"),
            ("d4accounting.Journal", "Id")
        })
        {
            string json = string.Concat(await db.QueryAsync<string>(new CommandDefinition(
                $"SELECT * FROM {table} ORDER BY {key} FOR JSON PATH, INCLUDE_NULL_VALUES", cancellationToken: ct)));
            rows.Add(table + ":" + json);
        }
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", rows))));
    }
}
