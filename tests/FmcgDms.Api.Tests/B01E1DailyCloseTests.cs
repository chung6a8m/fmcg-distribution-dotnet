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
    public Task B01E1_signed_daily_settlement_close(string tenant, bool mixed)
        => RunB01EDailyClose(tenant, mixed, fullyMixed: false);

    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public Task B01E2_fully_mixed_vehicle_next_day_successor(string tenant)
        => RunB01EDailyClose(tenant, mixed: true, fullyMixed: true);

    [Theory]
    [InlineData("tenant-a", false)]
    [InlineData("tenant-b", false)]
    [InlineData("tenant-a", true)]
    [InlineData("tenant-b", true)]
    public Task B01E3_signed_operational_witness_journey(string tenant, bool mixed)
        => RunB01EDailyClose(tenant, mixed, fullyMixed: mixed, operationalWitnesses: true);

    private async Task RunB01EDailyClose(string tenant, bool mixed, bool fullyMixed, bool operationalWitnesses = false)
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
        var journey = new Dictionary<string, JsonElement>();
        var witness = new Dictionary<string, JsonElement>();
        bool browserVerify = operationalWitnesses && Environment.GetEnvironmentVariable("B01E3_BROWSER_VERIFY") == "1";
        var browserInputs = new Dictionary<string, JsonElement>();
        Guid aOrder = Guid.Empty, aConfirm = Guid.Empty, aRight = Guid.Empty, aManifest = Guid.Empty;
        Guid nextTrip = Guid.Empty, nextVehicle = Guid.Empty;
        bool completed = false;
        Exception? journeyFailure = null;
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
            if (fullyMixed)
            {
                (nextTrip, nextVehicle) = await PrepareTrip(db, tenant, "B01E2-T2", new DateTime(2026, 11, 24));
                // Explicit synthetic open accounting period, not a posted transaction.
                await db.ExecuteAsync(new CommandDefinition("""
                    IF NOT EXISTS(SELECT 1 FROM dbo.F06Period WHERE TenantId=@Tenant AND MonthStart='20261101')
                        INSERT dbo.F06Period(TenantId,MonthStart,State) VALUES(@Tenant,'20261101','OPEN');
                    """, new { Tenant = tenant }, cancellationToken: ct));
            }

            sku = Applied(await c1.CreateSku(sales, new(Guid.NewGuid(), "B01E1-SKU", "B01E1 lot SKU", "EA"), ct));
            warehouse = Applied(await c1.SaveWarehouse(wh, new(Guid.NewGuid(), null, null, "B01E1-MAIN"), ct));
            string version = (await c1.Warehouses(wh, ct)).Single(w => w.Id == warehouse).Version;
            Guid ready = Applied(await c1.PrepareReceipt(wh, new(Guid.NewGuid(), warehouse, version, sku, "EA", "1", true), ct));
            var earlyReceipt = await c1.PostReceipt(wh, new(Guid.NewGuid(), warehouse, "B01E1-EARLY", null, true,
                [new(sku, "4", "EARLY", fullyMixed ? "2026-11-28" : "2026-11-24", "12000")]), ct);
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
                Guid reserveSource = Applied(await commands.ReserveC2(wh, new C2ReserveInput(Guid.NewGuid(), order, aLine, warehouse, 3, confirm), ct));
                if (fullyMixed)
                {
                    aOrder = order;
                    aConfirm = confirm;
                    aRight = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                        SELECT r.Id FROM dbo.StockRight r JOIN dbo.BusinessSourceLine l
                            ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                        WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind='A';
                        """, new { Tenant = tenant, Source = reserveSource }, cancellationToken: ct));
                }
            }
            Guid quotaSource = Applied(await commands.GrantB01BQuota(wh, NewQuota(trip, warehouse, sku, 5), ct));
            right = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT r.Id FROM dbo.StockRight r JOIN dbo.BusinessSourceLine l
                    ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind='B';
                """, new { Tenant = tenant, Source = quotaSource }, cancellationToken: ct));
            if (!fullyMixed)
            {
                Assert.Equal("APPLIED", (await commands.OpenB01BVehicle(wh,
                    new(Guid.NewGuid(), trip, right, true), ct)).Status);
                Applied(await commands.LoadB01B(wh, new C3LoadInput(Guid.NewGuid(), trip, [new(right, 5, 4)]), ct));
                manifest = await ManifestFor(right);
            }

            // Existing guarded D2 address binding and trusted cash-witness
            // fixture boundary. The selection is a real C1 command; no sale
            // or payment posting is pre-seeded. Evidence is not supplied by
            // a client verification flag.
            Guid shipTo = Guid.NewGuid();
            if (!operationalWitnesses) await db.ExecuteAsync(new CommandDefinition("""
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
            if (!browserVerify)
            {
                Guid bProposal = Applied(await c1.ProposeCommercial(sales, bInput, ct, b: true));
                string bHash = (await c1.CommercialCatalog(checker, ct, b: true)).Proposals.Single(x => x.Id == bProposal).Hash;
                plan = Applied(await c1.ApproveCommercial(checker,
                    new(Guid.NewGuid(), bProposal, bHash, true), ct, b: true));
            }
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

            if (fullyMixed)
                await db.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.App05TripOperator(TenantId,TripId,ActorId,IsActive)
                    VALUES(@Tenant,@Trip,@Ops,1),(@Tenant,@Trip,@Assignee,1);
                    INSERT d4app.TripProfile(TripId) VALUES(@Trip);
                    """, new { Tenant = tenant, Trip = nextTrip, Ops = opsActor, Assignee = assigneeActor }, cancellationToken: ct));

            if (operationalWitnesses)
                await db.ExecuteAsync(new CommandDefinition("""
                    -- Explicit independent finance assignment in this scratch
                    -- only. Dual-role maker is included to prove self-denial.
                    INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy) VALUES
                        (@Tenant,@Accountant,'finance',1,'B01E3-fixture'),
                        (@Tenant,@SalesActor,'finance',1,'B01E3-self-denial-fixture');
                    INSERT d4app.ActorRole(ActorId,RoleCode,IsActive) VALUES(@SalesActor,'accountant',1);
                    """, new { Tenant = tenant, Accountant = accountant, SalesActor }, cancellationToken: ct));
            peerBefore = await B01E1PeerDigest(peerCs);
            string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            await using var host = await StartB01BProcess(scratch, key, ct, b01d: true, browser: browserVerify, b01e: true);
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
            if (browserVerify)
            {
                using var priceChecker = RecoveryClient(host.BaseAddress, tenant, Checker, App03CommercialRules.CheckerRole, key);
                const string commercial = "/api/synthetic/app03/commercial-b";
                var proposal = await Post(field, commercial + "/propose", bInput, "browser-price-propose");
                Assert.Equal("APPLIED", proposal.GetProperty("code").GetString());
                Guid priceProposalId = proposal.GetProperty("id").GetGuid();
                string proposalHash = (await c1.CommercialCatalog(checker, ct, b: true)).Proposals.Single(x => x.Id == priceProposalId).Hash;
                var approved = await Post(priceChecker, commercial + "/approve",
                    new App03CommercialApproveInput(Guid.NewGuid(), priceProposalId, proposalHash, true), "browser-price-approve");
                Assert.Equal("APPLIED", approved.GetProperty("code").GetString());
                plan = approved.GetProperty("id").GetGuid();
            }
            if (fullyMixed)
            {
                var opened = await Command(kho, "/api/synthetic/app02c3/open-a-vehicle",
                    new C3OpenAVehicleInput(Guid.NewGuid(), trip, aRight, true), "day1-open-a");
                Assert.Equal("APPLIED", opened.Status);
                Assert.Equal("A_VEHICLE_OPENED", opened.OutcomeCode);
                Applied(await Command(kho, "/api/synthetic/app02c3/load",
                    new C3LoadInput(Guid.NewGuid(), trip, [new(aRight, 3, 3)]), "day1-load-a"));
                aManifest = await ManifestFor(aRight);
                Applied(await Command(kho, "/__b01b-verifier/load",
                    new C3LoadInput(Guid.NewGuid(), trip, [new(right, 5, 4)]), "day1-load-b"));
                manifest = await ManifestFor(right);
                await Stock("day1-loaded", vehicle, 3, 36000, 7, 84000, 1);
                journey["origin-loads"] = await Rows("""
                    SELECT m.Id,m.TripId,m.StockRightId,m.RightKind,m.VehicleLocationId,m.LoadBusinessSourceId,
                        l.LotId,k.Code,l.Quantity
                    FROM dbo.TripManifestLine m JOIN dbo.F03LotLoad l ON l.TenantId=m.TenantId AND l.ManifestLineId=m.Id
                    JOIN dbo.F03Lot k ON k.TenantId=l.TenantId AND k.Id=l.LotId
                    WHERE m.TenantId=@Tenant AND m.TripId=@Trip AND m.SkuId=@Sku
                    """, new { Tenant = tenant, Trip = trip, Sku = sku });
                journey["origin-opening"] = await Rows("""
                    SELECT SnapshotCode,BaseQuantity,CostAmount,StockLocationId,SkuId FROM dbo.PhysicalStockOpening
                    WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku
                    """, new { Tenant = tenant, Vehicle = vehicle, Sku = sku });
            }
            await Get(ops, tripUrl, "before-sale");
            using (var denied = await other.GetAsync(tripUrl, ct))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using (var denied = await kho.GetAsync(tripUrl, ct))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

            const string witnessRoute = "/__b01e3-witness";
            string cashRef = "B01E1-CASH-1";
            Guid bindId = Guid.Empty, proposalId = Guid.Empty, verifyId = Guid.Empty;
            if (operationalWitnesses)
            {
                using var verifier = RecoveryClient(host.BaseAddress, tenant, accountant, "finance", key);
                using var self = RecoveryClient(host.BaseAddress, tenant, SalesActor, "finance", key);
                using var peerField = RecoveryClient(host.BaseAddress, peer, SalesActor, "sales", key);
                witness["before-effects"] = await WitnessEffects();
                // B address selection is a new real field operation, not the
                // A confirmation selection and not the fixture ShipTo.
                var select = new C1SelectionInput(Guid.NewGuid(), customer, null, null, null,
                    new C1Address("VN", "HN", "DEV", "01 B01E3", "Receiver"));
                var selected = await Post(field, "/api/synthetic/app02c1/ship-to-selections", select, "witness-select");
                select = Actual("witness-select", select);
                Assert.Equal("APPLIED", selected.GetProperty("code").GetString());
                selection = selected.GetProperty("id").GetGuid();
                var binding = new B01E3AddressInput(Guid.NewGuid(), trip, customer, selection, null);
                bindId = binding.CommandId;
                await Denied(peerField, witnessRoute + "/address", binding, HttpStatusCode.Forbidden, "witness-peer-bind");
                await Denied(kho, witnessRoute + "/address", binding, HttpStatusCode.Forbidden, "witness-warehouse-bind");
                var bound = await Post(field, witnessRoute + "/address", binding, "witness-bind");
                binding = Actual("witness-bind", binding);
                bindId = binding.CommandId;
                Assert.Equal("APPLIED", bound.GetProperty("code").GetString());
                shipTo = bound.GetProperty("id").GetGuid();
                Assert.Equal(shipTo, (await Post(field, witnessRoute + "/address", binding, "witness-bind-replay")).GetProperty("id").GetGuid());
                Assert.Equal("COMMAND_PAYLOAD_CONFLICT", (await Post(field, witnessRoute + "/address",
                    binding with { SelectionId = Guid.NewGuid() }, "witness-bind-conflict", HttpStatusCode.Conflict)).GetProperty("code").GetString());
                Assert.Equal("B01E3_SELECTION_BOUND", (await Post(field, witnessRoute + "/address",
                    binding with { CommandId = Guid.NewGuid() }, "witness-bind-duplicate", HttpStatusCode.Conflict)).GetProperty("code").GetString());
                var propose = new B01E3CashInput(Guid.NewGuid(), trip, customer, selection, shipTo, null, "VND", 40000m, true);
                proposalId = propose.CommandId;
                cashRef = App02c1Service.B01E3CashRef(proposalId);
                var pending = await Post(field, witnessRoute + "/cash", propose, "witness-propose");
                propose = Actual("witness-propose", propose);
                proposalId = propose.CommandId;
                cashRef = App02c1Service.B01E3CashRef(proposalId);
                Assert.Equal(proposalId, pending.GetProperty("id").GetGuid());
                Assert.Equal("APPLIED", pending.GetProperty("code").GetString());
                var pendingReplay = await Post(field, witnessRoute + "/cash", propose, "witness-propose-replay");
                Assert.True(pendingReplay.GetProperty("replayed").GetBoolean());
                Assert.Equal(proposalId, pendingReplay.GetProperty("id").GetGuid());
                Assert.Equal("COMMAND_PAYLOAD_CONFLICT", (await Post(field, witnessRoute + "/cash", propose with { Amount = 39999m },
                    "witness-propose-conflict", HttpStatusCode.Conflict)).GetProperty("code").GetString());
                witness["pending"] = await WitnessCash();
                Assert.Equal("PENDING", Assert.Single(witness["pending"].EnumerateArray()).GetProperty("VerificationStatus").GetString());
                var pendingSale = new D2SaleInput(SalesActor, Guid.NewGuid().ToString("N"), "B01E3-P-" + Guid.NewGuid().ToString("N"),
                    trip, customer, shipTo, selection, null, manifest, sku, 2, 40000m, cashRef);
                var unpaid = await Post(field, "/api/synthetic/app02d2/b01d/preview", pendingSale, "witness-pending-sale",
                    HttpStatusCode.UnprocessableEntity);
                Assert.Equal("CASH_EVIDENCE_NOT_VERIFIED", unpaid.GetProperty("reasonCode").GetString());
                var approval = new B01E3VerifyCashInput(Guid.NewGuid(), proposalId, trip, customer, selection, shipTo,
                    null, "VND", 40000m, true);
                verifyId = approval.CommandId;
                await Denied(cashier, witnessRoute + "/verify", approval, HttpStatusCode.Forbidden, "witness-cashier-verify");
                await Denied(field, witnessRoute + "/verify", approval, HttpStatusCode.Forbidden, "witness-field-verify");
                var selfDenied = await Post(self, witnessRoute + "/verify", approval with { CommandId = Guid.NewGuid() },
                    "witness-self-verify", HttpStatusCode.Conflict);
                Assert.Equal("B01E3_CASH_INDEPENDENCE_REQUIRED", selfDenied.GetProperty("code").GetString());
                var wrongAmount = await Post(verifier, witnessRoute + "/verify",
                    approval with { CommandId = Guid.NewGuid(), Amount = 39999m }, "witness-wrong-amount", HttpStatusCode.NotFound);
                Assert.Equal("B01E3_CASH_SCOPE_INVALID", wrongAmount.GetProperty("code").GetString());
                var verified = await Post(verifier, witnessRoute + "/verify", approval, "witness-verify");
                approval = Actual("witness-verify", approval);
                verifyId = approval.CommandId;
                Assert.Equal("APPLIED", verified.GetProperty("code").GetString());
                Assert.Equal(proposalId, verified.GetProperty("id").GetGuid());
                var verifiedReplay = await Post(verifier, witnessRoute + "/verify", approval, "witness-verify-replay");
                Assert.True(verifiedReplay.GetProperty("replayed").GetBoolean());
                Assert.Equal(proposalId, verifiedReplay.GetProperty("id").GetGuid());
                Assert.Equal("B01E3_CASH_ALREADY_VERIFIED", (await Post(verifier, witnessRoute + "/verify",
                    approval with { CommandId = Guid.NewGuid() }, "witness-verify-duplicate", HttpStatusCode.Conflict)).GetProperty("code").GetString());
                witness["verified"] = await WitnessCash();
                Assert.Equal("VERIFIED", Assert.Single(witness["verified"].EnumerateArray()).GetProperty("VerificationStatus").GetString());
                await WitnessLookups(field, verifier, "witness-original");
                string financeLookup = witnessRoute + "/finance/" + trip + "/commands/" + verifyId;
                Assert.Equal(1, await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.App02ActorRoleGrant SET IsActive=0 WHERE TenantId=@Tenant AND ActorId=@Accountant
                        AND RoleCode='finance' AND IsActive=1
                    """, new { Tenant = tenant, Accountant = accountant }, cancellationToken: ct)));
                try
                {
                    await Denied(verifier, financeLookup, null, HttpStatusCode.Forbidden, "witness-revoked-lookup");
                    await Denied(verifier, witnessRoute + "/verify", approval, HttpStatusCode.Forbidden, "witness-revoked-replay");
                }
                finally
                {
                    Assert.Equal(1, await db.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.App02ActorRoleGrant SET IsActive=1 WHERE TenantId=@Tenant AND ActorId=@Accountant
                            AND RoleCode='finance' AND IsActive=0
                        """, new { Tenant = tenant, Accountant = accountant }, cancellationToken: CancellationToken.None)));
                }
                witness["after-effects"] = await WitnessEffects();
                Assert.True(JsonElement.DeepEquals(witness["before-effects"], witness["after-effects"]));
                witness["binding"] = await Rows("""
                    SELECT b.*,s.ActorId,s.CommandId AS SelectionCommandId,s.Payload,
                        CONVERT(varchar(64),s.PayloadHash,2) AS PayloadHash,s.ValidatorVersion,s.OutletId,
                        s.RegisteredId,s.RegisteredRevision,sh.DisplayName,sh.Address
                    FROM dbo.D2ShipToBinding b JOIN dbo.C1ShipToSelection s ON s.TenantId=b.TenantId AND s.Id=b.SelectionId
                    JOIN dbo.ShipToSnapshot sh ON sh.TenantId=b.TenantId AND sh.Id=b.ShipToSnapshotId
                    WHERE b.TenantId=@Tenant AND b.ShipToSnapshotId=@ShipTo
                    """, new { Tenant = tenant, ShipTo = shipTo });
                witness["commands"] = await Rows("""
                    SELECT TenantId,ActorId,CommandId,Kind,HttpStatus,Code,ResultId,HashVersion,
                        CONVERT(varchar(64),RequestHash,2) AS RequestHash
                    FROM dbo.C1Command WHERE TenantId=@Tenant AND CommandId IN (@Select,@Bind,@Proposal,@Verify)
                    ORDER BY Kind
                    """, new { Tenant = tenant, Select = select.CommandId, Bind = bindId, Proposal = proposalId, Verify = verifyId });
                Assert.Equal(4, witness["commands"].GetArrayLength());
                observations.Add(new { stage = "witness-identity", result = new { select, selection, binding, shipTo, propose, approval, cashRef } });
            }
            var sale = new D2SaleInput(SalesActor, Guid.NewGuid().ToString("N"),
                "B01E1-S-" + Guid.NewGuid().ToString("N"), trip, customer, shipTo, selection,
                null, manifest, sku, 2, 40000, cashRef);
            source = Applied(await Command(field, saleUrl, sale, "sale"));
            sale = Actual("sale", sale);
            delivery = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT Id FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND BusinessSourceId=@Source;
                """, new { Tenant = tenant, Source = source }, cancellationToken: ct));
            if (operationalWitnesses)
            {
                witness["receipt"] = await Rows("""
                    SELECT r.TenantId,r.Id,r.SaleDeliveryId,r.TripId,r.CustomerId,r.VerificationEvidenceRef,
                        r.VerificationStatus,r.ReceivedAmount,r.AppliedAmount,d.ShipToSnapshotId,d.D2SelectionId
                    FROM dbo.CashReceipt r JOIN dbo.SaleDelivery d ON d.TenantId=r.TenantId AND d.Id=r.SaleDeliveryId
                    WHERE r.TenantId=@Tenant AND r.TripId=@Trip
                    """, new { Tenant = tenant, Trip = trip });
                Assert.Equal(cashRef, Assert.Single(witness["receipt"].EnumerateArray()).GetProperty("VerificationEvidenceRef").GetString());
                var reused = sale with { CommandId = Guid.NewGuid().ToString("N"), SourceNumber = "B01E3-D-" + Guid.NewGuid().ToString("N") };
                var used = await Post(field, "/api/synthetic/app02d2/b01d/preview", reused, "witness-used-sale",
                    HttpStatusCode.UnprocessableEntity);
                Assert.Equal("CASH_EVIDENCE_ALREADY_USED", used.GetProperty("reasonCode").GetString());
            }
            if (fullyMixed) await Stock("day1-b-sold", vehicle, 3, 36000, 5, 60000, 1);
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
            unload = Actual("return", unload);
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
            if (browserVerify) reportId = browserInputs["reconcile"].GetProperty("requestId").GetGuid();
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
            var closeReplay = await Post(ops, tripUrl + "/close", BrowserOriginal("close", close), "close-replay");
            Assert.True(JsonElement.DeepEquals(closeReceipt, closeReplay));
            Assert.Equal(browserVerify ? browserInputs["close"].GetProperty("commandId").GetGuid() : close.commandId,
                closeReceipt.GetProperty("commandId").GetGuid());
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
                var originARight = Assert.Single(raw["aRights"].EnumerateArray());
                Assert.Equal(3m, originARight.GetProperty("GrantedBaseQuantity").GetDecimal());
                Assert.Equal(0m, originARight.GetProperty("ConsumedBaseQuantity").GetDecimal());
                Assert.Equal(0m, originARight.GetProperty("ReleasedBaseQuantity").GetDecimal());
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

            if (fullyMixed)
            {
                await Stock("day1-closed", vehicle, 8, 96000, 0, 0, 3);
                journey["origin-a-return"] = await Rows("""
                    SELECT d.TripUnloadId,d.TripManifestLineId,d.StockRightId,d.BaseQuantity,d.CostAmount,u.LotId,u.Quantity,l.Code
                    FROM dbo.D3TripUnloadLine d JOIN dbo.App03LotUnload u
                        ON u.TenantId=d.TenantId AND u.ManifestLineId=d.TripManifestLineId
                    JOIN dbo.F03Lot l ON l.TenantId=u.TenantId AND l.Id=u.LotId
                    WHERE d.TenantId=@Tenant AND d.TripManifestLineId=@Manifest
                    """, new { Tenant = tenant, Manifest = aManifest });
                journey["confirmed-before"] = await Rows("""
                    SELECT * FROM dbo.AConfirmedLineSnapshot WHERE TenantId=@Tenant AND AOrderLineId=@Line
                    """, new { Tenant = tenant, Line = aLine });
                journey["closure-before"] = raw["closure"];
                var dbBefore = await RecoveryDbIdentity(cs);
                var peerIdentity = await RecoveryDbIdentity(peerCs);
                string beforeRestart = await B01E1PeerDigest(cs);
                int firstPid = host.Pid;
                await host.DisposeAsync();
                Assert.True(host.SnapshotState().Exited);
                await File.WriteAllTextAsync(clock, from.AddDays(1).UtcDateTime.ToString("O"), ct);
                await using var nextHost = await StartB01BProcess(scratch, key, ct, b01d: true, browser: browserVerify, b01e: true);
                Assert.NotEqual(firstPid, nextHost.Pid);
                var dbAfter = await RecoveryDbIdentity(cs);
                var peerAfterRestart = await RecoveryDbIdentity(peerCs);
                Assert.Equal(dbBefore, dbAfter);
                Assert.Equal(peerIdentity, peerAfterRestart);
                string afterRestart = await B01E1PeerDigest(cs);
                Assert.Equal(beforeRestart, afterRestart);
                observations.Add(new { stage = "day2-restart", result = new { firstPid, nextPid = nextHost.Pid,
                    firstExited = true, dbIdentityStable = true, peerIdentityStable = true, beforeRestart, afterRestart,
                    dbBefore, dbAfter, peerIdentity, peerAfterRestart, businessDate = "2026-11-24" } });
                using var nextOps = RecoveryClient(nextHost.BaseAddress, tenant, opsActor, "tenant_ops", key);
                using var nextKho = RecoveryClient(nextHost.BaseAddress, tenant, WarehouseActor, "warehouse", key);
                using var nextField = RecoveryClient(nextHost.BaseAddress, tenant, SalesActor, "sales", key);
                using var nextPeer = RecoveryClient(nextHost.BaseAddress, peer, opsActor, "tenant_ops", key);
                using var nextAccounting = RecoveryClient(nextHost.BaseAddress, tenant, accountant, "accountant", key);
                using var nextReconciliation = RecoveryClient(nextHost.BaseAddress, tenant, reconciler, "reconciler", key);
                if (operationalWitnesses)
                {
                    using var nextVerifier = RecoveryClient(nextHost.BaseAddress, tenant, accountant, "finance", key);
                    await WitnessLookups(nextField, nextVerifier, "witness-restart");
                }

                string bLookup = "/api/synthetic/app02d2/sales/" + sale.ProducerId + "/" + sale.CommandId + "?tripId=" + trip;
                var historical = await Get(nextField, bLookup, "day2-historical-b-lookup");
                Assert.Equal(source, historical.GetProperty("sourceId").GetGuid());
                Assert.Equal("APPLIED", historical.GetProperty("status").GetString());
                string unchanged = await B01E1PeerDigest(cs);
                await Denied(nextField, saleUrl, sale with { BaseQuantity = 1 }, HttpStatusCode.Conflict, "day2-b-conflict");
                var afterBConflict = await B01E1PeerDigest(cs);
                Assert.Equal(unchanged, afterBConflict);
                observations.Add(new { stage = "day2-b-conflict-stable", result = new { before = unchanged, after = afterBConflict } });

                string successorRoute = tripUrl + "/a-remainders/" + aLine;
                var beforePeerDenial = await B01E1PeerDigest(cs);
                var peerBeforeDenial = await B01E1PeerDigest(peerCs);
                await Denied(nextPeer, successorRoute + "/successors", null, HttpStatusCode.Forbidden, "day2-peer-successors");
                var afterPeerDenial = await B01E1PeerDigest(cs);
                var peerAfterDenial = await B01E1PeerDigest(peerCs);
                Assert.Equal(beforePeerDenial, afterPeerDenial);
                Assert.Equal(peerBeforeDenial, peerAfterDenial);
                observations.Add(new { stage = "day2-peer-denial-stable", result = new { before = beforePeerDenial,
                    after = afterPeerDenial, peerBefore = peerBeforeDenial, peerAfter = peerAfterDenial } });
                var state = await Get(nextOps, successorRoute + "/successors", "day2-successors");
                Assert.Equal(aConfirm, state.GetProperty("confirmSourceId").GetGuid());
                Assert.Equal(3m, ReadNumber(state.GetProperty("remaining")));
                Assert.Contains(state.GetProperty("trips").EnumerateArray(), x => x.GetProperty("tripId").GetGuid() == nextTrip);
                Guid follow = state.GetProperty("followUpId").GetGuid();
                var bind = new App05CloseReadiness.SuccessorInput(Guid.NewGuid(), nextTrip, aConfirm, 3, null, null,
                    follow, state.GetProperty("revision").GetString());
                var bound = await Post(nextOps, successorRoute + "/assign-successor", bind, "day2-bind");
                bind = Actual("day2-bind", bind);
                Assert.Equal("APPLIED", bound.GetProperty("outcome").GetString());
                Guid binding = bound.GetProperty("bindingId").GetGuid();
                var boundReplay = await Post(nextOps, successorRoute + "/assign-successor", bind, "day2-bind-replay");
                Assert.True(JsonElement.DeepEquals(bound, boundReplay));
                state = await Get(nextOps, successorRoute + "/successors", "day2-bound-state");
                var transfer = new App05CloseReadiness.SuccessorInput(Guid.NewGuid(), nextTrip, aConfirm, 3, binding, aRight,
                    follow, state.GetProperty("revision").GetString());
                var transferred = await Post(nextOps, successorRoute + "/transfer-held", transfer, "day2-transfer");
                transfer = Actual("day2-transfer", transfer);
                Assert.Equal("APPLIED", transferred.GetProperty("outcome").GetString());
                Guid nextRight = transferred.GetProperty("successorRightId").GetGuid();
                var transferReplay = await Post(nextOps, successorRoute + "/transfer-held", transfer, "day2-transfer-replay");
                Assert.True(JsonElement.DeepEquals(transferred, transferReplay));
                string transferDigest = await B01E1PeerDigest(cs);
                await Denied(nextOps, successorRoute + "/transfer-held", transfer with { Quantity = 2 },
                    HttpStatusCode.Conflict, "day2-transfer-conflict");
                var afterTransferConflict = await B01E1PeerDigest(cs);
                Assert.Equal(transferDigest, afterTransferConflict);
                observations.Add(new { stage = "day2-transfer-conflict-stable", result = new { before = transferDigest, after = afterTransferConflict } });
                journey["transfer-pending"] = await Rows("""
                    SELECT h.*,l.LotId,l.NeverLoaded AS LotNeverLoaded,l.Returned AS LotReturned,k.Code
                    FROM dbo.App05AHeldTransfer h JOIN dbo.App05AHeldTransferLot l
                        ON l.TenantId=h.TenantId AND l.SuccessorRightId=h.SuccessorRightId
                    JOIN dbo.F03Lot k ON k.TenantId=l.TenantId AND k.Id=l.LotId
                    WHERE h.TenantId=@Tenant AND h.SuccessorRightId=@Right
                    """, new { Tenant = tenant, Right = nextRight });
                journey["pending-execution"] = await Rows("""
                    SELECT RightId FROM dbo.App05AHeldExecution WHERE TenantId=@Tenant AND RightId=@Right
                    """, new { Tenant = tenant, Right = nextRight });
                Assert.Empty(journey["pending-execution"].EnumerateArray());

                // F231-03: transferred-only, no extra Reserve to make opening possible.
                const string openRoute = "/api/synthetic/app02c3/open-a-vehicle";
                string rightsRoute = "/api/synthetic/app02c3/trips/" + nextTrip + "/rights";
                var beforeOpenRights = await Get(nextKho, rightsRoute, "day2-opening-rights-before");
                var pendingView = Assert.Single(beforeOpenRights.EnumerateArray());
                Assert.Equal(nextRight, pendingView.GetProperty("id").GetGuid());
                Assert.Equal(3m, ReadNumber(pendingView.GetProperty("warehouseHeld")));
                Assert.True(pendingView.GetProperty("vehicleOpeningRequired").GetBoolean());
                var nextOpeningInput = new C3OpenAVehicleInput(Guid.NewGuid(), nextTrip, nextRight, true);
                var openingArgs = new { Tenant = tenant, Trip = nextTrip, Vehicle = nextVehicle,
                    Sku = sku, Warehouse = warehouse, Original = aRight, Right = nextRight };
                const string openingRowsSql = """
                    SELECT SnapshotCode,BaseQuantity,CostAmount,StockLocationId,SkuId FROM dbo.PhysicalStockOpening
                    WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku
                    """;
                const string openingBalanceSql = """
                    SELECT StockLocationId,SkuId,OnHandBaseQuantity,OnHandCostAmount FROM dbo.PhysicalStockBalance
                    WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku
                    """;
                // Deliberately exclude BusinessCommand: valid business rejects and
                // the opening itself must retain a durable outcome. All business
                // sources/ledger/right/lot/movement counts and original right/pool
                // values, however, must remain unchanged until Load.
                const string openingEffectsSql = """
                    SELECT r.GrantedBaseQuantity AS OriginGranted,r.ConsumedBaseQuantity AS OriginConsumed,
                        r.ReleasedBaseQuantity AS OriginReleased,r.Status AS OriginStatus,
                        p.OnHandBaseQuantity AS PoolQ,p.AllocatedBaseQuantity AS Held,
                        (SELECT COUNT(*) FROM dbo.StockRight WHERE TenantId=@Tenant) AS Rights,
                        (SELECT COUNT(*) FROM dbo.StockRight WHERE TenantId=@Tenant AND TripId=@Trip) AS SuccessorRights,
                        (SELECT COUNT(*) FROM dbo.AReservation WHERE TenantId=@Tenant) AS Reservations,
                        (SELECT COUNT(*) FROM dbo.App05AHeldExecution WHERE TenantId=@Tenant AND RightId=@Right) AS Executions,
                        (SELECT COUNT(*) FROM dbo.App05ASuccessorReserve WHERE TenantId=@Tenant AND RightId=@Right) AS SuccessorReserves,
                        (SELECT COUNT(*) FROM dbo.App05AHeldTransfer WHERE TenantId=@Tenant AND SuccessorRightId=@Right) AS Transfers,
                        (SELECT COUNT(*) FROM dbo.BusinessSource WHERE TenantId=@Tenant) AS Sources,
                        (SELECT COUNT(*) FROM dbo.BusinessSourceLine WHERE TenantId=@Tenant) AS SourceLines,
                        (SELECT COUNT(*) FROM dbo.LedgerEffect WHERE TenantId=@Tenant) AS LedgerEffects,
                        (SELECT COUNT(*) FROM dbo.PhysicalStockMovement WHERE TenantId=@Tenant) AS Movements,
                        (SELECT COUNT(*) FROM dbo.TripManifest WHERE TenantId=@Tenant AND TripId=@Trip) AS Manifests,
                        (SELECT COUNT(*) FROM dbo.F03LotHold WHERE TenantId=@Tenant) AS LotHolds,
                        (SELECT COUNT(*) FROM dbo.F03LotLoad WHERE TenantId=@Tenant) AS LotLoads,
                        (SELECT COUNT(*) FROM dbo.F03LotOpening WHERE TenantId=@Tenant AND LocationId=@Vehicle) AS VehicleLotOpenings
                    FROM dbo.StockRight r JOIN dbo.StockPool p
                        ON p.TenantId=r.TenantId AND p.StockLocationId=r.StockLocationId AND p.SkuId=r.SkuId
                    WHERE r.TenantId=@Tenant AND r.Id=@Original
                    """;
                journey["opening-before-effects"] = await Rows(openingEffectsSql, openingArgs);
                var beforeEffects = Assert.Single(journey["opening-before-effects"].EnumerateArray());
                foreach (string name in new[] { "SuccessorRights", "Executions", "SuccessorReserves", "Manifests", "VehicleLotOpenings" })
                    Assert.Equal(0, beforeEffects.GetProperty(name).GetInt32());
                Assert.Equal(1, beforeEffects.GetProperty("Transfers").GetInt32());
                journey["opening-before-rows"] = await Rows(openingRowsSql, openingArgs);
                journey["opening-before-balance"] = await Rows(openingBalanceSql, openingArgs);
                Assert.Empty(journey["opening-before-rows"].EnumerateArray());
                Assert.Empty(journey["opening-before-balance"].EnumerateArray());

                using var peerWarehouse = RecoveryClient(nextHost.BaseAddress, peer, WarehouseActor, "warehouse", key);
                await Denied(nextField, openRoute, nextOpeningInput, HttpStatusCode.Forbidden, "day2-opening-role-denial");
                await Denied(peerWarehouse, openRoute, nextOpeningInput, HttpStatusCode.Forbidden, "day2-opening-peer-denial");
                var wrongRight = await Command(nextKho, openRoute, nextOpeningInput with { CommandId = Guid.NewGuid(), RightId = aRight },
                    "day2-opening-wrong-right", HttpStatusCode.UnprocessableEntity);
                Rejected(wrongRight, "C3_RESERVATION_NOT_ELIGIBLE");
                var unconfirmed = await Command(nextKho, openRoute, nextOpeningInput with { CommandId = Guid.NewGuid(), Confirmed = false },
                    "day2-opening-unconfirmed", HttpStatusCode.UnprocessableEntity);
                Rejected(unconfirmed, "A_VEHICLE_CONFIRMATION_REQUIRED");
                journey["opening-denied-effects"] = await Rows(openingEffectsSql, openingArgs);
                Assert.True(JsonElement.DeepEquals(journey["opening-before-effects"], journey["opening-denied-effects"]));
                Assert.Empty((await Rows(openingRowsSql, openingArgs)).EnumerateArray());
                Assert.Empty((await Rows(openingBalanceSql, openingArgs)).EnumerateArray());

                var nextOpen = await Command(nextKho, openRoute, nextOpeningInput, "day2-open-a");
                nextOpeningInput = Actual("day2-open-a", nextOpeningInput);
                Assert.Equal("APPLIED", nextOpen.Status);
                Assert.Equal("A_VEHICLE_OPENED", nextOpen.OutcomeCode);
                Assert.Null(nextOpen.SourceId);
                Assert.False(nextOpen.Replayed);
                journey["opening-applied-effects"] = await Rows(openingEffectsSql, openingArgs);
                Assert.True(JsonElement.DeepEquals(journey["opening-before-effects"], journey["opening-applied-effects"]));
                journey["opening-applied-rows"] = await Rows(openingRowsSql, openingArgs);
                journey["opening-applied-balance"] = await Rows(openingBalanceSql, openingArgs);
                var openedRow = Assert.Single(journey["opening-applied-rows"].EnumerateArray());
                Assert.Equal(0m, openedRow.GetProperty("BaseQuantity").GetDecimal());
                Assert.Equal(0m, openedRow.GetProperty("CostAmount").GetDecimal());
                var openedBalance = Assert.Single(journey["opening-applied-balance"].EnumerateArray());
                Assert.Equal(0m, openedBalance.GetProperty("OnHandBaseQuantity").GetDecimal());
                Assert.Equal(0m, openedBalance.GetProperty("OnHandCostAmount").GetDecimal());
                journey["opening-command"] = await Rows("""
                    SELECT c.Id,c.CommandId,c.Status,c.OutcomeCode,c.ActorId,s.LoadTripId,s.RoleCode
                    FROM dbo.BusinessCommand c JOIN dbo.C2CommandScope s ON s.TenantId=c.TenantId AND s.CommandRowId=c.Id
                    WHERE c.TenantId=@Tenant AND c.CommandId=@Command AND c.ActorId=@Actor
                    """, new { Tenant = tenant, Command = nextOpeningInput.CommandId.ToString("N"), Actor = WarehouseActor });
                var openingCommandRow = Assert.Single(journey["opening-command"].EnumerateArray());
                Assert.Equal("APP03-A-VEHICLE-" + openingCommandRow.GetProperty("Id").GetGuid().ToString("N"),
                    openedRow.GetProperty("SnapshotCode").GetString());

                var openingReplay = await Command(nextKho, openRoute, nextOpeningInput, "day2-opening-replay");
                Assert.True(openingReplay.Replayed);
                Assert.Equal(nextOpen.OutcomeCode, openingReplay.OutcomeCode);
                Assert.Null(openingReplay.SourceId);
                var openingLookup = await Get(nextKho, "/api/synthetic/app02c3/trips/" + nextTrip +
                    "/commands/" + nextOpeningInput.CommandId, "day2-opening-lookup");
                Assert.Equal("A_VEHICLE_OPENED", openingLookup.GetProperty("outcomeCode").GetString());
                await Denied(nextKho, openRoute, nextOpeningInput with { Confirmed = false },
                    HttpStatusCode.Conflict, "day2-opening-conflict");
                var duplicateOpen = await Command(nextKho, openRoute, nextOpeningInput with { CommandId = Guid.NewGuid() },
                    "day2-opening-duplicate", HttpStatusCode.UnprocessableEntity);
                Rejected(duplicateOpen, "A_VEHICLE_OPENING_NOT_ELIGIBLE");
                var afterOpenRights = await Get(nextKho, rightsRoute, "day2-opening-rights-after");
                var stillPending = Assert.Single(afterOpenRights.EnumerateArray());
                Assert.Equal(nextRight, stillPending.GetProperty("id").GetGuid());
                Assert.Equal(3m, ReadNumber(stillPending.GetProperty("warehouseHeld")));
                Assert.False(stillPending.TryGetProperty("vehicleOpeningRequired", out var openingRequired) && openingRequired.GetBoolean());
                journey["opening-replayed-effects"] = await Rows(openingEffectsSql, openingArgs);
                journey["opening-replayed-rows"] = await Rows(openingRowsSql, openingArgs);
                journey["opening-replayed-balance"] = await Rows(openingBalanceSql, openingArgs);
                Assert.True(JsonElement.DeepEquals(journey["opening-before-effects"], journey["opening-replayed-effects"]));
                Assert.True(JsonElement.DeepEquals(journey["opening-applied-rows"], journey["opening-replayed-rows"]));
                Assert.True(JsonElement.DeepEquals(journey["opening-applied-balance"], journey["opening-replayed-balance"]));
                await Stock("day2-opened-zero", nextVehicle, 8, 96000, 0, 0, 3);
                var nextLoad = new C3LoadInput(Guid.NewGuid(), nextTrip, [new(nextRight, 3, 3)]);
                Guid loadSource = Applied(await Command(nextKho, "/api/synthetic/app02c3/load", nextLoad, "day2-load-a"));
                nextLoad = Actual("day2-load-a", nextLoad);
                Guid nextManifest = await ManifestFor(nextRight);
                var loadReplay = await Command(nextKho, "/api/synthetic/app02c3/load", nextLoad, "day2-load-replay");
                Assert.True(loadReplay.Replayed);
                Assert.Equal(loadSource, loadReplay.SourceId);
                await Stock("day2-loaded", nextVehicle, 5, 60000, 3, 36000, 0);
                string c4 = "/api/synthetic/app02c4";
                var lines = await Get(nextField, c4 + "/trips/" + nextTrip + "/lines", "day2-delivery-lines");
                var line = Assert.Single(lines.EnumerateArray(), x => x.GetProperty("id").GetGuid() == nextManifest);
                Assert.Equal(aOrder, line.GetProperty("orderId").GetGuid());
                Assert.Equal(3m, ReadNumber(line.GetProperty("available")));
                var deliveryInput = new C4DeliveryInput(Guid.NewGuid(), nextTrip, nextManifest,
                    line.GetProperty("shipToVersion").GetInt32(), 3);
                Guid nextSource = Applied(await Command(nextField, c4 + "/deliver", deliveryInput, "day2-deliver-a"));
                deliveryInput = Actual("day2-deliver-a", deliveryInput);
                string deliveryLookup = c4 + "/trips/" + nextTrip + "/commands/" + deliveryInput.CommandId;
                var stored = await Get(nextField, deliveryLookup, "day2-a-lookup");
                Assert.Equal(nextSource, stored.GetProperty("sourceId").GetGuid());
                var deliveredAgain = await Command(nextField, c4 + "/deliver", deliveryInput, "day2-a-replay");
                Assert.True(deliveredAgain.Replayed);
                Assert.Equal(nextSource, deliveredAgain.SourceId);
                string posted = await B01E1PeerDigest(cs);
                await Denied(nextField, c4 + "/deliver", deliveryInput with { Quantity = 2 }, HttpStatusCode.Conflict, "day2-a-conflict");
                await Denied(nextField, c4 + "/trips/" + trip + "/commands/" + deliveryInput.CommandId,
                    null, HttpStatusCode.NotFound, "day2-wrong-trip-lookup");
                Assert.Equal(posted, await B01E1PeerDigest(cs));
                Assert.Equal(1, await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.App02ActorRoleGrant SET IsActive=0 WHERE TenantId=@Tenant AND ActorId=@SalesActor
                        AND RoleCode='sales' AND IsActive=1
                    """, new { Tenant = tenant, SalesActor }, cancellationToken: ct)));
                try
                {
                    await Denied(nextField, bLookup, null, HttpStatusCode.Forbidden, "day2-revoked-b-lookup");
                    await Denied(nextField, saleUrl, sale, HttpStatusCode.Forbidden, "day2-revoked-b-replay");
                    await Denied(nextField, deliveryLookup, null, HttpStatusCode.Forbidden, "day2-revoked-a-lookup");
                    await Denied(nextField, c4 + "/deliver", deliveryInput, HttpStatusCode.Forbidden, "day2-revoked-a-replay");
                }
                finally
                {
                    Assert.Equal(1, await db.ExecuteAsync(new CommandDefinition("""
                        UPDATE dbo.App02ActorRoleGrant SET IsActive=1 WHERE TenantId=@Tenant AND ActorId=@SalesActor
                            AND RoleCode='sales' AND IsActive=0
                        """, new { Tenant = tenant, SalesActor }, cancellationToken: CancellationToken.None)));
                }
                Assert.Equal(posted, await B01E1PeerDigest(cs));
                var restored = await Get(nextField, deliveryLookup, "day2-restored-lookup");
                Assert.Equal(nextSource, restored.GetProperty("sourceId").GetGuid());
                observations.Add(new { stage = "day2-denials-stable", result = new { before = posted, after = await B01E1PeerDigest(cs) } });

                Guid nextDelivery = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                    SELECT Id FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND BusinessSourceId=@Source
                    """, new { Tenant = tenant, Source = nextSource }, cancellationToken: ct));
                await Stock("day2-delivered", nextVehicle, 5, 60000, 0, 0, 0);
                var settledAgain = await Command(nextKho, d3 + "/unload", NewUnload(nextTrip), "day2-unload");
                Applied(settledAgain);
                await Post(nextAccounting, d4 + "/" + nextDelivery + "/receive",
                    new { transportId = Guid.NewGuid().ToString("D") }, "day2-accounting-receive");
                await Post(nextAccounting, d4 + "/" + nextDelivery + "/post",
                    new { transportId = Guid.NewGuid().ToString("D") }, "day2-accounting-post");
                var cutoff2 = from.AddDays(1).AddHours(1);
                await File.WriteAllTextAsync(clock, cutoff2.UtcDateTime.ToString("O"), ct);
                Guid nextReport = Guid.NewGuid();
                var nextRecon = await Post(nextReconciliation, d4 + "/reconcile",
                    new { from = from.AddDays(1).AddMinutes(-1), cutoff = cutoff2, asOf = cutoff2,
                        unknownScope = false, requestId = nextReport }, "day2-reconcile");
                Assert.Equal("RECONCILED_OK", nextRecon.GetProperty("report").GetProperty("status").GetString());
                if (browserVerify) nextReport = browserInputs["day2-reconcile"].GetProperty("requestId").GetGuid();
                string nextUrl = "/api/synthetic/app05/trip-close/trips/" + nextTrip;
                var nextReady = await Get(nextOps, nextUrl, "day2-ready");
                Assert.True(nextReady.GetProperty("canClose").GetBoolean());
                Assert.Equal("READY", nextReady.GetProperty("state").GetString());
                var nextCloseInput = new { commandId = Guid.NewGuid(), expectedRevision = nextReady.GetProperty("revision").GetString() };
                var nextClose = await Post(nextOps, nextUrl + "/close", nextCloseInput, "day2-close");
                Assert.Equal("CLOSED", nextClose.GetProperty("status").GetString());
                var nextCloseReplay = await Post(nextOps, nextUrl + "/close", BrowserOriginal("day2-close", nextCloseInput), "day2-close-replay");
                Assert.True(JsonElement.DeepEquals(nextClose, nextCloseReplay));
                var nextClosure = await Get(nextOps, nextUrl + "/closure", "day2-successor-closure");
                Assert.True(JsonElement.DeepEquals(nextClose, nextClosure.GetProperty("closure")));
                Assert.Equal(0, nextClosure.GetProperty("currentOpenWorkCount").GetInt32());
                if (browserVerify)
                {
                    using var freshOwner = RecoveryClient(nextHost.BaseAddress, tenant, ownerActor, "owner", key);
                    await Get(freshOwner, "/api/synthetic/app03/owner-overview", "browser-restart-owner");
                }
                var originLookup = await Get(nextOps, tripUrl + "/closure", "day2-origin-closure");
                Assert.True(JsonElement.DeepEquals(closeReceipt, originLookup.GetProperty("closure")));
                Assert.Equal(0, originLookup.GetProperty("currentOpenWorkCount").GetInt32());
                var work = await Get(nextOps, "/api/synthetic/app05/trip-close/trips/work?status=COMPLETED", "day2-work");
                var finished = Assert.Single(work.GetProperty("work").EnumerateArray(), x =>
                    x.GetProperty("tripId").GetGuid() == trip && x.GetProperty("sourceId").GetGuid() == aLine);
                Assert.Equal("COMPLETED", finished.GetProperty("status").GetString());
                Assert.Contains(finished.GetProperty("completionSourceIds").EnumerateArray(), x => x.GetGuid() == nextSource);

                var args = new { Tenant = tenant, Trip = trip, NextTrip = nextTrip, Vehicle = vehicle, NextVehicle = nextVehicle,
                    Sku = sku, Warehouse = warehouse, ARight = aRight, BRight = right, NextRight = nextRight,
                    Binding = binding, Line = aLine, Order = aOrder, NextManifest = nextManifest,
                    NextDelivery = nextDelivery, NextReport = nextReport };
                foreach (var (name, query) in new[]
                {
                    ("binding", "SELECT * FROM dbo.App05ASuccessor WHERE TenantId=@Tenant AND BindingId=@Binding"),
                    ("execution", "SELECT * FROM dbo.App05AHeldExecution WHERE TenantId=@Tenant AND RightId=@NextRight"),
                    ("rights", "SELECT Id,TripId,RightKind,GrantedBaseQuantity,ConsumedBaseQuantity,ReleasedBaseQuantity,Status FROM dbo.StockRight WHERE TenantId=@Tenant AND Id IN (@ARight,@BRight,@NextRight)"),
                    ("successor-load", "SELECT m.Id,m.TripId,m.StockRightId,m.RightKind,m.LoadBusinessSourceId,l.LotId,k.Code,l.Quantity FROM dbo.TripManifestLine m JOIN dbo.F03LotLoad l ON l.TenantId=m.TenantId AND l.ManifestLineId=m.Id JOIN dbo.F03Lot k ON k.TenantId=l.TenantId AND k.Id=l.LotId WHERE m.TenantId=@Tenant AND m.Id=@NextManifest"),
                    ("successor-issue", "SELECT i.DeliveryId,i.LotId,l.Code,i.Quantity FROM dbo.F03LotIssue i JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId WHERE i.TenantId=@Tenant AND i.DeliveryId=@NextDelivery"),
                    ("successor-delivery", "SELECT * FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND Id=@NextDelivery"),
                    ("successor-ar", "SELECT * FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant AND SaleDeliveryId=@NextDelivery"),
                    ("successor-finance", "SELECT * FROM d4app.AccountingReportLine WHERE ReportId=@NextReport AND DeliveryId=@NextDelivery"),
                    ("confirmed-after", "SELECT * FROM dbo.AConfirmedLineSnapshot WHERE TenantId=@Tenant AND AOrderLineId=@Line"),
                    ("closure-after", "SELECT TenantId,TripId,ClosureId,ActorId,CommandId,ExpectedRevision,Status,OpenWorkCount,HandoffId,JSON_QUERY(Snapshot) AS Snapshot FROM dbo.App05TripClosure WHERE TenantId=@Tenant AND TripId=@Trip"),
                    ("final-trips", "SELECT Id,Status,BusinessDate FROM dbo.Trip WHERE TenantId=@Tenant AND Id IN (@Trip,@NextTrip)"),
                    ("successor-closure", "SELECT TenantId,TripId,ClosureId,ActorId,CommandId,ExpectedRevision,Status,OpenWorkCount,HandoffId,JSON_QUERY(Snapshot) AS Snapshot FROM dbo.App05TripClosure WHERE TenantId=@Tenant AND TripId=@NextTrip"),
                    ("successor-unload", "SELECT * FROM dbo.D3TripUnload WHERE TenantId=@Tenant AND TripId=@NextTrip"),
                    ("successor-opening", "SELECT SnapshotCode,BaseQuantity,CostAmount,StockLocationId,SkuId FROM dbo.PhysicalStockOpening WHERE TenantId=@Tenant AND StockLocationId=@NextVehicle AND SkuId=@Sku"),
                    ("successor-cash", "SELECT (SELECT COUNT(*) FROM dbo.CashReceipt WHERE TenantId=@Tenant AND TripId=@NextTrip) AS Receipts,(SELECT COUNT(*) FROM dbo.CashHandoverOffer WHERE TenantId=@Tenant AND TripId=@NextTrip) AS Offers,(SELECT COUNT(*) FROM dbo.CashHandoverAcceptance WHERE TenantId=@Tenant AND TripId=@NextTrip) AS Acceptances,(SELECT COUNT(*) FROM dbo.LedgerEffect e JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId WHERE s.TenantId=@Tenant AND s.TripId=@NextTrip AND e.LedgerKind IN ('CUSTODY','FUND')) AS LedgerEffects"),
                    ("final-balances", "SELECT StockLocationId,OnHandBaseQuantity,OnHandCostAmount FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND SkuId=@Sku"),
                    ("final-deliveries", "SELECT Id,TripId,RightKind,BaseQuantity,PayableAmount,CostAmount,BusinessDate,BusinessSourceId FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND SkuId=@Sku"),
                    ("final-pool", "SELECT OnHandBaseQuantity,AllocatedBaseQuantity FROM dbo.StockPool WHERE TenantId=@Tenant AND StockLocationId=@Warehouse AND SkuId=@Sku")
                })
                    journey[name] = await Rows(query, args);
                Assert.True(JsonElement.DeepEquals(journey["confirmed-before"], journey["confirmed-after"]));
                Assert.True(JsonElement.DeepEquals(journey["closure-before"], journey["closure-after"]));
                observations.Add(new { stage = "day2-identity", result = new { aOrder, aConfirm, aRight, aManifest, nextTrip,
                    nextVehicle, binding, follow, nextRight, nextManifest, nextSource, nextDelivery, nextReport,
                    deliveryCommandId = deliveryInput.CommandId, openingCommandId = nextOpeningInput.CommandId, loadSource } });
            }
            if (operationalWitnesses)
            {
                if (!fullyMixed)
                {
                    var identityBefore = await RecoveryDbIdentity(cs);
                    int firstPid = host.Pid;
                    await host.DisposeAsync();
                    Assert.True(host.SnapshotState().Exited);
                    string nextKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                    await using var resumed = await StartB01BProcess(scratch, nextKey, ct, b01d: true, browser: browserVerify, b01e: true);
                    var identityAfter = await RecoveryDbIdentity(cs);
                    Assert.Equal(identityBefore, identityAfter);
                    Assert.NotEqual(firstPid, resumed.Pid);
                    using var freshField = RecoveryClient(resumed.BaseAddress, tenant, SalesActor, "sales", nextKey);
                    using var freshVerifier = RecoveryClient(resumed.BaseAddress, tenant, accountant, "finance", nextKey);
                    using var stale = RecoveryClient(resumed.BaseAddress, tenant, SalesActor, "sales", key);
                    await Denied(stale, witnessRoute + "/sales/" + trip + "/commands/" + bindId, null,
                        HttpStatusCode.Unauthorized, "witness-stale-token");
                    await WitnessLookups(freshField, freshVerifier, "witness-restart");
                    if (browserVerify)
                    {
                        using var freshOwner = RecoveryClient(resumed.BaseAddress, tenant, ownerActor, "owner", nextKey);
                        await Get(freshOwner, "/api/synthetic/app03/owner-overview", "browser-restart-owner");
                    }
                    observations.Add(new { stage = "witness-restart-identity", result = new { firstPid, nextPid = resumed.Pid,
                        identityBefore, identityAfter } });
                }
                witness["final"] = await WitnessCash();
                Assert.True(JsonElement.DeepEquals(witness["verified"], witness["final"]));
                await using var peerDb = new SqlConnection(peerCs);
                witness["peer"] = ParseB01CEvidenceRows(await peerDb.QuerySingleAsync<string>(new CommandDefinition("""
                    SELECT (SELECT COUNT(*) FROM dbo.C1Command WHERE Kind LIKE 'B01E3[_]%') AS Commands,
                        (SELECT COUNT(*) FROM dbo.D2ShipToBinding WHERE ShipToSnapshotId=@ShipTo OR SelectionId=@Selection) AS Bindings,
                        (SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WHERE EvidenceRef=@Reference) AS Cash
                    FOR JSON PATH
                    """, new { ShipTo = shipTo, Selection = selection, Reference = cashRef }, cancellationToken: ct)));
                var peerWitness = Assert.Single(witness["peer"].EnumerateArray());
                Assert.Equal(0, peerWitness.GetProperty("Commands").GetInt32());
                Assert.Equal(0, peerWitness.GetProperty("Bindings").GetInt32());
                Assert.Equal(0, peerWitness.GetProperty("Cash").GetInt32());
            }
            peerAfter = await B01E1PeerDigest(peerCs);
            Assert.Equal(peerBefore, peerAfter);
            completed = true;

            Task<JsonElement> WitnessCash() => Rows("""
                SELECT TenantId,EvidenceRef,TripId,CustomerId,ShipToSnapshotId,PaymentMethod,VerificationStatus,
                    VerifiedAmount,VerifiedBy,VerifiedAtUtc
                FROM dbo.VerifiedCashEvidence WHERE TenantId=@Tenant AND TripId=@Trip AND EvidenceRef=@Reference
                """, new { Tenant = tenant, Trip = trip, Reference = cashRef });

            Task<JsonElement> WitnessEffects() => Rows("""
                SELECT (SELECT COUNT(*) FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND TripId=@Trip) AS Sales,
                    (SELECT COUNT(*) FROM dbo.CashReceipt WHERE TenantId=@Tenant AND TripId=@Trip) AS Receipts,
                    (SELECT COUNT(*) FROM dbo.BusinessSource WHERE TenantId=@Tenant) AS Sources,
                    (SELECT COUNT(*) FROM dbo.LedgerEffect WHERE TenantId=@Tenant) AS Ledger,
                    (SELECT SUM(OnHandBaseQuantity) FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND SkuId=@Sku) AS StockQ,
                    (SELECT SUM(OnHandCostAmount) FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND SkuId=@Sku) AS StockV,
                    (SELECT SUM(AllocatedBaseQuantity) FROM dbo.StockPool WHERE TenantId=@Tenant AND SkuId=@Sku) AS Held,
                    (SELECT COUNT(*) FROM dbo.F03LotIssue WHERE TenantId=@Tenant) AS Issues
                """, new { Tenant = tenant, Trip = trip, Sku = sku });

            async Task WitnessLookups(HttpClient seller, HttpClient verifier, string stage)
            {
                foreach (var (id, result, suffix, client, role) in new[]
                {
                    (bindId, shipTo, "bind", seller, "sales"), (proposalId, proposalId, "cash", seller, "sales"),
                    (verifyId, proposalId, "verify", verifier, "finance")
                })
                {
                    var found = await Get(client, witnessRoute + "/" + role + "/" + trip + "/commands/" + id, stage + "-" + suffix);
                    Assert.Equal(result, found.GetProperty("id").GetGuid());
                    Assert.Equal("APPLIED", found.GetProperty("code").GetString());
                    Assert.True(found.GetProperty("replayed").GetBoolean());
                }
            }

            Task<Guid> ManifestFor(Guid stockRight) => db.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT Id FROM dbo.TripManifestLine WHERE TenantId=@Tenant AND StockRightId=@Right",
                new { Tenant = tenant, Right = stockRight }, cancellationToken: ct));

            async Task<JsonElement> Rows(string sql, object parameters)
                => ParseB01CEvidenceRows(await db.QuerySingleAsync<string>(new CommandDefinition(
                    "SELECT ISNULL((" + sql + " FOR JSON PATH, INCLUDE_NULL_VALUES),N'[]')",
                    parameters, cancellationToken: ct)));

            async Task Stock(string stage, Guid location, decimal mainQ, decimal mainV, decimal vehicleQ, decimal vehicleV, decimal held)
            {
                var values = await Rows("""
                    SELECT m.OnHandBaseQuantity AS MainQ,m.OnHandCostAmount AS MainV,
                        v.OnHandBaseQuantity AS VehicleQ,v.OnHandCostAmount AS VehicleV,
                        p.OnHandBaseQuantity AS PoolQ,p.AllocatedBaseQuantity AS Held
                    FROM dbo.PhysicalStockBalance m JOIN dbo.StockPool p
                        ON p.TenantId=m.TenantId AND p.StockLocationId=m.StockLocationId AND p.SkuId=m.SkuId
                    JOIN dbo.PhysicalStockBalance v ON v.TenantId=m.TenantId AND v.SkuId=m.SkuId AND v.StockLocationId=@Vehicle
                    WHERE m.TenantId=@Tenant AND m.StockLocationId=@Warehouse AND m.SkuId=@Sku
                    """, new { Tenant = tenant, Warehouse = warehouse, Vehicle = location, Sku = sku });
                journey[stage] = values;
                var row = Assert.Single(values.EnumerateArray());
                Assert.Equal(mainQ, row.GetProperty("MainQ").GetDecimal());
                Assert.Equal(mainV, row.GetProperty("MainV").GetDecimal());
                Assert.Equal(vehicleQ, row.GetProperty("VehicleQ").GetDecimal());
                Assert.Equal(vehicleV, row.GetProperty("VehicleV").GetDecimal());
                Assert.Equal(mainQ, row.GetProperty("PoolQ").GetDecimal());
                Assert.Equal(held, row.GetProperty("Held").GetDecimal());
            }

            async Task Denied(HttpClient client, string url, object? input, HttpStatusCode expected, string stage)
            {
                using var response = input is null ? await client.GetAsync(url, ct) : await client.PostAsJsonAsync(url, input, ct);
                string responseBody = await response.Content.ReadAsStringAsync(ct);
                observations.Add(new { stage, result = new { httpStatus = (int)response.StatusCode, responseBody } });
                Assert.Equal(expected, response.StatusCode);
            }

            T Actual<T>(string stage, T fallback) => browserInputs.TryGetValue(stage, out var value)
                ? value.Deserialize<T>(new JsonSerializerOptions(JsonSerializerDefaults.Web))! : fallback;
            object BrowserOriginal(string stage, object fallback) =>
                browserInputs.TryGetValue(stage, out var value) ? value : fallback;

            async Task<JsonElement> Get(HttpClient client, string url, string stage)
            {
                if (browserVerify && stage is "owner-report" or "browser-restart-owner")
                {
                    var browserResult = await RunB01E3BrowserStep(client, scratch.Nonce, tenant, stage, url,
                        new { tripId = trip }, ct);
                    var actual = browserResult.GetProperty("response");
                    observations.Add(new { stage, result = actual });
                    return actual;
                }
                using var response = await client.GetAsync(url, ct);
                string responseBody = await response.Content.ReadAsStringAsync(ct);
                if (response.StatusCode != HttpStatusCode.OK)
                    observations.Add(new { stage = stage + "-http", result = new { httpStatus = (int)response.StatusCode, responseBody } });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var result = JsonSerializer.Deserialize<JsonElement>(responseBody);
                observations.Add(new { stage, result });
                return result;
            }
            async Task<JsonElement> Post(HttpClient client, string url, object input, string stage,
                HttpStatusCode expected = HttpStatusCode.OK)
            {
                if (browserVerify && expected == HttpStatusCode.OK && IsB01E3BrowserPost(stage))
                {
                    var browserResult = await RunB01E3BrowserStep(client, scratch.Nonce, tenant, stage, url, input, ct);
                    browserInputs.Add(stage, browserResult.GetProperty("request"));
                    var actual = browserResult.GetProperty("response");
                    observations.Add(new { stage, result = actual });
                    return actual;
                }
                using var response = await client.PostAsJsonAsync(url, input, ct);
                string responseBody = await response.Content.ReadAsStringAsync(ct);
                if (response.StatusCode != HttpStatusCode.OK || response.StatusCode != expected)
                    observations.Add(new { stage = stage + "-http", result = new { httpStatus = (int)response.StatusCode, responseBody } });
                Assert.Equal(expected, response.StatusCode);
                var result = JsonSerializer.Deserialize<JsonElement>(responseBody);
                observations.Add(new { stage, result });
                return result;
            }
            async Task<BusinessCommandOutcome> Command(HttpClient client, string url, object input, string stage,
                HttpStatusCode expected = HttpStatusCode.OK)
                => (await Post(client, url, input, stage, expected)).Deserialize<BusinessCommandOutcome>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        }
        catch (Exception error)
        {
            journeyFailure = error;
            throw;
        }
        finally
        {
            await JourneyEvidenceFinalizer.FinishAsync(journeyFailure, WriteReceipt, () =>
            {
                File.Delete(clock);
                Directory.Delete(directory);
            });

            Task WriteReceipt()
            {
                var artifact = new { schema = operationalWitnesses ? "DEV_B01E3_WITNESS_JOURNEY_SQL_V1"
                    : fullyMixed ? "DEV_B01E2_MIXED_NEXTDAY_SQL_V1" : "DEV_B01E1_DAILY_CLOSE_SQL_V1",
                    scope = "SIGNED_KESTREL_SQL_ISOLATED", operationalWitnesses, browserVerify,
                    tenant, mixed, fixtureNonce = scratch.Nonce, sourceHeadSha = FailureDiagnostics.Sha(
                        Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ??
                        Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"), attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    completed, sku, warehouse, trip, vehicle, right, manifest, plan, source, delivery, reportId, aLine, peerBefore, peerAfter, observations, raw, journey, witness };
                if (operationalWitnesses)
                    return B01E3QualificationEvidence.WriteAsync(AppContext.BaseDirectory, tenant, mixed,
                        browserVerify, artifact, CancellationToken.None);
                return FailureDiagnostics.WriteAsync(AppContext.BaseDirectory,
                    fullyMixed ? $"b01e2-{tenant}-fully-mixed" : $"b01e1-{tenant}-{(mixed ? "mixed-held" : "b-only")}",
                    artifact, CancellationToken.None);
            }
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
            ("dbo.App05ASuccessor", "TenantId,BindingId"),
            ("dbo.App05ASuccessorCommand", "TenantId,ActorId,CommandId"),
            ("dbo.App05AHeldTransfer", "TenantId,SuccessorRightId"),
            ("dbo.App05AHeldTransferLot", "TenantId,SuccessorRightId,LotId"),
            ("dbo.App05AHeldExecution", "TenantId,RightId"),
            ("dbo.App05ASuccessorReserve", "TenantId,RightId"),
            ("dbo.C4DeliveryEvidence", "TenantId,Id"),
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
