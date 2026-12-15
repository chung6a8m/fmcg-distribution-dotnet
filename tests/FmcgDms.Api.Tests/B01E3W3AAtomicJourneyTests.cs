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
    private sealed class W3AOracle
    {
        public decimal Sold { get; set; }
        public decimal Collected { get; set; }
        public decimal Applied { get; set; }
        public decimal Outstanding { get; set; }
        public decimal Custody { get; set; }
        public decimal Issued { get; set; }
        public decimal Early { get; set; }
        public decimal Late { get; set; }
        public decimal Counted { get; set; }
        public decimal Pending { get; set; }
        public decimal Fund { get; set; }
        public decimal FundEffects { get; set; }
        public decimal CashierAcceptances { get; set; }
        public decimal QuotaConsumed { get; set; }
        public decimal LedgerQuotaConsumed { get; set; }
        public decimal LedgerCogs { get; set; }
    }

    private sealed class W3ACommittedRow
    {
        public Guid SourceId { get; set; }
        public string ProducerId { get; set; } = "";
        public string CommandId { get; set; } = "";
        public string ActorId { get; set; } = "";
        public string CommandStatus { get; set; } = "";
        public string OutcomeCode { get; set; } = "";
        public string EvidenceRef { get; set; } = "";
        public string VerifiedBy { get; set; } = "";
        public string VerificationStatus { get; set; } = "";
        public decimal VerifiedAmount { get; set; }
        public decimal ReceivedAmount { get; set; }
        public decimal AppliedAmount { get; set; }
        public decimal PayableAmount { get; set; }
        public decimal BaseQuantity { get; set; }
        public decimal CostAmount { get; set; }
        public Guid TripId { get; set; }
        public Guid CustomerId { get; set; }
        public Guid ShipToSnapshotId { get; set; }
    }

    // W3A source/transaction acceptance uses the ordinary nonce-owned host
    // configuration and two independent physical tenant DBs. W3B owns the
    // product UI and fresh-OS-process/browser persistent-session acceptance.
    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public Task W3A_atomic_writer_cash_sale_rollback_race_replay_and_isolation(string tenant) =>
        VerifyW3AOwnedJourney(tenant, raceOnly: false);

    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public Task W3C_case_and_exact_accept_are_mutually_exclusive(string tenant) =>
        VerifyW3AOwnedJourney(tenant, raceOnly: true);

    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public Task B01E4_ordinary_quota_competes_across_trips_without_consuming_A_hold(string tenant) =>
        VerifyW3AOwnedJourney(tenant, raceOnly: false, ownerQuotaRaceOnly: true);

    [Theory]
    [InlineData("tenant-a")]
    [InlineData("tenant-b")]
    public Task B01E4_ordinary_sale_negative_rollback_and_service_recovery(string tenant) =>
        VerifyW3AOwnedJourney(tenant, raceOnly: false, saleSafetyOnly: true);

    [Theory]
    [InlineData("tenant-a","CashOnlyB")]
    [InlineData("tenant-b","CashOnlyB")]
    [InlineData("tenant-a","MixedAB")]
    [InlineData("tenant-b","MixedAB")]
    public Task B01E4_case_work_candidate_scope_and_append_only_service(string tenant,string mode) =>
        VerifyW3AOwnedJourney(tenant,raceOnly:false,trialCaseMode:mode);

    [Theory]
    [InlineData("tenant-a","CashOnlyB")]
    [InlineData("tenant-b","CashOnlyB")]
    [InlineData("tenant-a","MixedAB")]
    [InlineData("tenant-b","MixedAB")]
    public Task B01E4_positive_signed_case_work_http_and_sql(string tenant,string mode) =>
        VerifyW3AOwnedJourney(tenant,raceOnly:false,trialCaseMode:mode,signedCaseHttp:true);

    private async Task VerifyW3AOwnedJourney(string tenant, bool raceOnly, bool ownerQuotaRaceOnly = false,
        bool saleSafetyOnly = false,string? trialCaseMode = null,bool signedCaseHttp = false)
    {
        await using var scratch = new SqlScratchFixture();
        await scratch.InitializeAsync();
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), scratch.Nonce)).FullName;
        string clock = Path.Combine(directory, "clock.utc");
        string cs = tenant == "tenant-a" ? scratch.TenantAConnectionString : scratch.TenantBConnectionString;
        string peer = tenant == "tenant-a" ? scratch.TenantBConnectionString : scratch.TenantAConnectionString;
        var observations = new List<object>();
        bool complete = false;
        try
        {
            await File.WriteAllTextAsync(clock, ClockStart, ct);
            foreach (var (id, ownedCs) in new[] {
                ("tenant-a", scratch.TenantAConnectionString), ("tenant-b", scratch.TenantBConnectionString) })
            {
                await using var owned = new SqlConnection(ownedCs);
                await owned.ExecuteAsync(new CommandDefinition("""
                    CREATE TABLE dbo.LocalDemoOwner(RunId char(32) NOT NULL PRIMARY KEY);
                    INSERT dbo.LocalDemoOwner VALUES(@Nonce);
                    """, new { scratch.Nonce }, cancellationToken: ct));
                ScratchMigrator.MigrateApp03A1(ownedCs, id, scratch.Nonce, field: true, settlement: true,
                    finance: true, closeReadiness: true, tripClosure: true, successor: true);
                await owned.ExecuteAsync(new CommandDefinition("""
                    INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy) VALUES
                        (@Tenant,@WarehouseActor,'warehouse',1,'W3A-fixture'),
                        (@Tenant,@SalesActor,'sales',1,'W3A-fixture'),
                        (@Tenant,@CashierActor,'cashier',1,'W3A-fixture');
                    """, new { Tenant = id, WarehouseActor, SalesActor, CashierActor }, cancellationToken: ct));
            }
            var cfg = Configuration(scratch, clock);
            cfg["App03:B01BVerifier"] = "false";
            cfg["App03:B01DVerifier"] = "false";
            cfg[B01OwnerWarehouseAdmission.Key] = scratch.Nonce;
            cfg["App02D4:Nonce"] = scratch.Nonce;
            cfg["App02D4:PartnerKey"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            cfg["App02D4:Origin"] = "http://127.0.0.1:51889";
            var connections = new TenantConnections(cfg, new TestEnvironment());
            Assert.True(connections.UsesOwnerB01Warehouse);
            Assert.False(connections.UsesB01DVerifier);
            var commands = new App01a2CommandService(connections);
            var c1 = new App02c1Service(connections);
            var posting = new App01c2BPostingService(connections);
            var sales = Principal(tenant, SalesActor, "sales");
            var wh = Principal(tenant, WarehouseActor, "warehouse");
            var checker = Principal(tenant, Checker, App03CommercialRules.CheckerRole);

            await using var db = new SqlConnection(cs);
            await db.OpenAsync(ct);
            string peerBefore = await B01DSaleDigest(peer);
            var (trip, vehicle) = await PrepareTrip(db, tenant, "W3A-T", new DateTime(2026, 11, 23));
            Guid sku = Applied(await c1.CreateSku(sales, new(Guid.NewGuid(), "W3A-SKU", "Writer count SKU", "EA"), ct));
            Guid warehouse = Applied(await c1.SaveWarehouse(wh, new(Guid.NewGuid(), null, null, "W3A-MAIN"), ct));
            string version = (await c1.Warehouses(wh, ct)).Single(w => w.Id == warehouse).Version;
            Guid ready = Applied(await c1.PrepareReceipt(wh,
                new(Guid.NewGuid(), warehouse, version, sku, "EA", "1", true), ct));
            Assert.Equal("APPLIED", (await c1.PostReceipt(wh,
                new(Guid.NewGuid(), warehouse, "W3A-EARLY", null, true,
                    [new(sku, "4", "EARLY", "2026-11-24", "12000")]), ct)).Code);
            Assert.Equal("APPLIED", (await c1.PostReceipt(wh,
                new(Guid.NewGuid(), warehouse, "W3A-LATE", null, true,
                    [new(sku, "6", "LATE", "2026-11-30", "12000")]), ct)).Code);
            Applied(await c1.PromoteSalesStock(wh,
                new(Guid.NewGuid(), ready, warehouse, sku, version, "10", "120000", true), ct));
            Guid customer = Applied(await c1.SaveCustomer(sales,
                new(Guid.NewGuid(), null, null, "W3A-C", "Writer count customer"), ct));
            var from = DateTimeOffset.Parse(ClockStart);
            var initial = new App03CommercialProposalInput(Guid.NewGuid(), customer, 0, from,
                from.AddDays(7), "EXCLUSIVE", "0", 7, "1000000", [new(sku, "18000", "0")], true);
            Guid initialId = Applied(await c1.ProposeCommercial(sales, initial, ct));
            string initialHash = (await c1.CommercialCatalog(checker, ct)).Proposals.Single(x => x.Id == initialId).Hash;
            Applied(await c1.ApproveCommercial(checker,
                new(Guid.NewGuid(), initialId, initialHash, true), ct));
            var second = initial with { CommandId = Guid.NewGuid(), ExpectedVersion = 1,
                TermsDays = 0, EffectiveUntilUtc = from.AddHours(2),
                CreditCap = "0", Quotes = [new(sku, "20000", "0")] };
            Guid secondId = Applied(await c1.ProposeCommercial(sales, second, ct, b: true));
            string secondHash = (await c1.CommercialCatalog(checker, ct, b: true))
                .Proposals.Single(x => x.Id == secondId).Hash;
            Applied(await c1.ApproveCommercial(checker,
                new(Guid.NewGuid(), secondId, secondHash, true), ct, b: true));

            Guid selection = Applied(await c1.SelectAddress(sales,
                new(Guid.NewGuid(), customer, null, null, null,
                    new C1Address("VN", "HN", "DEV", "01 W3A", "W3A Receiver")), ct));
            Guid shipTo = Applied(await c1.BindB01E3Address(sales,
                new B01E3AddressInput(Guid.NewGuid(), trip, customer, selection, null), ct));
            // The original D2 selection may be perfectly valid yet lack W1
            // provenance for THIS trip. A real other-trip W1 command must not
            // be usable to sell from the current vehicle.
            var (otherTrip, otherVehicle) = await PrepareTrip(db, tenant, "W3A-OTHER", new DateTime(2026, 11, 23));
            Guid otherSelection = Applied(await c1.SelectAddress(sales,
                new(Guid.NewGuid(), customer, null, null, null,
                    new C1Address("VN", "HN", "DEV", "02 W3A", "Other receiver")), ct));
            Guid otherShipTo = Applied(await c1.BindB01E3Address(sales,
                new B01E3AddressInput(Guid.NewGuid(), otherTrip, customer, otherSelection, null), ct));
            if (ownerQuotaRaceOnly)
            {
                await VerifyB01E4QuotaCompetition(scratch, commands, c1,
                    new App01dCashierUnloadService(connections), db, tenant, cs, peer,
                    sales, wh, customer, selection, warehouse, sku, trip, vehicle, otherTrip, otherVehicle);
                return;
            }
            Guid quotaSource = Applied(await commands.GrantOwnerB01Quota(wh,
                new B01OwnerQuotaInput(Guid.NewGuid(), trip, warehouse, sku, 5), ct));
            Guid right = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT r.Id FROM dbo.StockRight r
                JOIN dbo.BusinessSourceLine l ON l.TenantId=r.TenantId AND l.Id=r.BusinessSourceLineId
                WHERE r.TenantId=@Tenant AND l.BusinessSourceId=@Source AND r.RightKind='B'
                """, new { Tenant = tenant, Source = quotaSource }, cancellationToken: ct));
            Assert.Equal("APPLIED", (await commands.OpenB01BVehicle(wh,
                new(Guid.NewGuid(), trip, right, true), ct, owner: true)).Status);
            Applied(await commands.LoadB01B(wh,
                new C3LoadInput(Guid.NewGuid(), trip, [new(right, 5, 4)]), ct, owner: true));
            Guid manifest = await db.QuerySingleAsync<Guid>(new CommandDefinition("""
                SELECT Id FROM dbo.TripManifestLine WHERE TenantId=@Tenant AND StockRightId=@Right
                """, new { Tenant = tenant, Right = right }, cancellationToken: ct));
            Guid pending = Guid.NewGuid();
            Assert.Equal("APPLIED", (await c1.ProposeB01E3Cash(sales,
                new B01E3CashInput(pending, trip, customer, selection, shipTo,
                    null, "VND", 40000m, true), ct)).Code);

            B01E3AtomicSaleInput NewSale(decimal qty = 2, decimal money = 40000m) => new(
                SalesActor, Guid.NewGuid().ToString("N"), "W3A-S-" + Guid.NewGuid().ToString("N"),
                trip, customer, shipTo, selection, null, manifest, sku, qty, money, "VND", true);
            var original = NewSale();
            if (saleSafetyOnly)
            {
                await VerifyE4SaleSafety(scratch, connections, c1, posting, db, cs, peer, tenant,
                    sales, checker, original, initial, second, warehouse, vehicle, right,
                    otherTrip, otherShipTo, otherSelection, clock);
                return;
            }
            // W3B read path uses the same assigned actor, W1 proof, B01C price
            // and FEFO prefix; it does not advertise isolated legacy sales.
            var product = await posting.GetW3BSaleWorkspace(sales, trip, customer, shipTo, selection, null, ct);
            Assert.Equal(scratch.Nonce, product.SessionId);
            Assert.Equal(tenant, product.TenantId);
            Assert.Equal(SalesActor, product.ActorId);
            Assert.Equal(shipTo, product.SnapshotId);
            var productLine = Assert.Single(product.Lines);
            Assert.Equal(manifest, productLine.TripManifestLineId);
            Assert.Equal(4m, productLine.AvailableQuantity);
            Assert.Equal(20000m, productLine.UnitPrice);
            Assert.True(productLine.LotTracked);
            Assert.Empty(product.RecentSales);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                posting.GetW3BSaleWorkspace(sales, trip, customer, otherShipTo, otherSelection, null, ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                posting.GetW3BSaleWorkspace(wh, trip, customer, shipTo, selection, null, ct));
            var off = Configuration(scratch, clock);
            off["App03:B01BVerifier"] = "false";
            off["App03:B01DVerifier"] = "false";
            off["App02D4:Nonce"] = scratch.Nonce;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                new App01c2BPostingService(new TenantConnections(off, new TestEnvironment()))
                    .PostB01E3AtomicCashSale(sales, original, ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                posting.PostB01E3AtomicCashSale(wh, original, ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                posting.PostB01E3AtomicCashSale(Principal(tenant == "tenant-a" ? "tenant-b" : "tenant-a",
                    SalesActor, "sales"), original, ct));
            var badCount = NewSale() with { Counted = false };
            var badCountOutcome = await posting.PostB01E3AtomicCashSale(sales, badCount, ct);
            Rejected(badCountOutcome, "B01E3_W3A_CASH_COUNT_INVALID");
            Assert.Equal("B01E3_W3A_REJECTED", badCountOutcome.OutcomeCode);
            var rejectedLookup = await posting.GetB01E3AtomicCashOutcome(
                sales, trip, badCount.ProducerId, badCount.CommandId, ct);
            Assert.NotNull(rejectedLookup);
            Rejected(rejectedLookup, "B01E3_W3A_CASH_COUNT_INVALID");
            Assert.Equal("B01E3_W3A_REJECTED", rejectedLookup.OutcomeCode);
            Assert.Null(rejectedLookup.SourceId);
            Assert.True(rejectedLookup.Replayed);

            // A legacy posting lane cannot consume the reserved writer-count
            // reference; its persisted same-actor/trip rejection is NOT W3A.
            var legacy = NewSale();
            var legacyResult = await posting.PostD2Sale(sales, new D2SaleInput(
                legacy.ProducerId, legacy.CommandId, legacy.SourceNumber,
                trip, customer, shipTo, selection, null, manifest, sku,
                legacy.BaseQuantity, legacy.CountedCashAmount,
                App01c2BPostingService.W3AReference(tenant, legacy.ProducerId, legacy.CommandId)), ct);
            Rejected(legacyResult, "B01E3_W3A_EVIDENCE_SCOPE_INVALID");
            var legacyLookup = await posting.GetB01E3AtomicCashOutcome(
                sales, trip, legacy.ProducerId, legacy.CommandId, ct);
            Assert.Null(legacyLookup);
            Rejected(await posting.PostB01E3AtomicCashSale(sales,
                NewSale() with { Currency = "USD" }, ct), "B01E3_W3A_CASH_COUNT_INVALID");
            Rejected(await posting.PostB01E3AtomicCashSale(sales,
                NewSale(money: 39999), ct), "APP03_B_EXACT_CASH_REQUIRED");
            Rejected(await posting.PostB01E3AtomicCashSale(sales,
                NewSale() with { ShipToSnapshotId = Guid.NewGuid() }, ct), "CUSTOMER_SHIPTO_OR_SKU_NOT_ELIGIBLE");
            // Keep a separate negative for the later D2 selection guard:
            // the existing ShipTo passes customer eligibility, but the selection does not match.
            Rejected(await posting.PostB01E3AtomicCashSale(sales,
                NewSale() with { SelectionId = Guid.NewGuid() }, ct), "D2_SHIPTO_SELECTION_INVALID");
            Rejected(await posting.PostB01E3AtomicCashSale(sales,
                NewSale() with { ShipToSnapshotId = otherShipTo, SelectionId = otherSelection }, ct),
                "B01E3_W3A_ADDRESS_PROVENANCE_INVALID");
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM dbo.VerifiedCashEvidence
                WHERE TenantId=@Tenant AND EvidenceRef LIKE 'B01E3-W3A-%'
                """, new { Tenant = tenant }, cancellationToken: ct)));

            string beforeFault = await B01DSaleDigest(cs);
            await db.ExecuteAsync(new CommandDefinition("""
                CREATE TRIGGER dbo.TR_W3A_Rollback ON dbo.F03LotIssue AFTER INSERT AS
                BEGIN
                    SET NOCOUNT ON;
                    THROW 51997,'W3A controlled rollback after count, stock and sale writes.',1;
                END;
                """, cancellationToken: ct));
            try
            {
                var error = await Assert.ThrowsAsync<SqlException>(() =>
                    posting.PostB01E3AtomicCashSale(sales, original, ct));
                Assert.Equal(51997, error.Number);
                Assert.Equal(beforeFault, await B01DSaleDigest(cs));
                Assert.Null(await posting.GetB01E3AtomicCashOutcome(
                    sales, trip, original.ProducerId, original.CommandId, ct));
                observations.Add(new { stage = "rollback", error = error.Number, beforeFault,
                    afterFault = await B01DSaleDigest(cs) });
            }
            finally
            {
                await db.ExecuteAsync(new CommandDefinition("DROP TRIGGER dbo.TR_W3A_Rollback",
                    cancellationToken: ct));
            }
            var first = await posting.PostB01E3AtomicCashSale(sales, original, ct);
            Guid source = Applied(first);
            Assert.False(first.Replayed);
            Assert.Equal("B01E3_W3A_POSTED", first.OutcomeCode);
            var resumed = new App01c2BPostingService(new TenantConnections(cfg, new TestEnvironment()));
            var lookup = await resumed.GetB01E3AtomicCashOutcome(
                sales, trip, original.ProducerId, original.CommandId, ct);
            Assert.NotNull(lookup);
            Assert.Equal(source, lookup.SourceId);
            Assert.Equal("B01E3_W3A_POSTED", lookup.OutcomeCode);
            Assert.True(lookup.Replayed);
            var resumedProduct = await resumed.GetW3BSaleWorkspace(sales, trip, customer, shipTo, selection, null, ct);
            Assert.Equal(2m, Assert.Single(resumedProduct.Lines).AvailableQuantity);
            var recoveredSale = Assert.Single(resumedProduct.RecentSales);
            Assert.Equal(source, recoveredSale.SourceId);
            Assert.Equal(original.CommandId, recoveredSale.CommandId);
            Assert.Equal(2m, recoveredSale.Quantity);
            Assert.Equal(40000m, recoveredSale.Payable);
            Assert.Null(await resumed.GetB01E3AtomicCashOutcome(
                sales, otherTrip, original.ProducerId, original.CommandId, ct));
            var replay = await resumed.PostB01E3AtomicCashSale(sales, original, ct);
            Assert.True(replay.Replayed);
            Assert.Equal(source, replay.SourceId);
            Assert.Equal("B01E3_W3A_POSTED", replay.OutcomeCode);
            Assert.Equal("CONFLICT", (await resumed.PostB01E3AtomicCashSale(sales,
                original with { CountedCashAmount = 39999 }, ct)).Status);
            Assert.Equal("CONFLICT", (await resumed.PostB01E3AtomicCashSale(sales,
                original with { Counted = false }, ct)).Status);

            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.App02ActorRoleGrant SET IsActive=0
                WHERE TenantId=@Tenant AND ActorId=@Actor AND RoleCode='sales'
                """, new { Tenant = tenant, Actor = SalesActor }, cancellationToken: ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => resumed.GetB01E3AtomicCashOutcome(
                sales, trip, original.ProducerId, original.CommandId, ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                resumed.PostB01E3AtomicCashSale(sales, original, ct));
            await db.ExecuteAsync(new CommandDefinition("""
                UPDATE dbo.App02ActorRoleGrant SET IsActive=1
                WHERE TenantId=@Tenant AND ActorId=@Actor AND RoleCode='sales'
                """, new { Tenant = tenant, Actor = SalesActor }, cancellationToken: ct));

            var race = await Task.WhenAll(
                new App01c2BPostingService(connections).PostB01E3AtomicCashSale(sales, NewSale(), ct),
                new App01c2BPostingService(connections).PostB01E3AtomicCashSale(sales, NewSale(), ct));
            Assert.Single(race, x => x.Status == "APPLIED");
            Assert.Single(race, x => x.Status == "REJECTED" && x.ReasonCode == "B_QUOTA_INSUFFICIENT");
            Assert.Equal(2, await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*) FROM dbo.VerifiedCashEvidence
                WHERE TenantId=@Tenant AND EvidenceRef LIKE 'B01E3-W3A-%'
                """, new { Tenant = tenant }, cancellationToken: ct)));
            var values = await db.QuerySingleAsync<W3AOracle>(new CommandDefinition("""
                SELECT
                    (SELECT COALESCE(SUM(BaseQuantity),0) FROM dbo.SaleDelivery
                        WHERE TenantId=@Tenant AND TripId=@Trip AND RightKind='B') AS Sold,
                    (SELECT COALESCE(SUM(ReceivedAmount),0) FROM dbo.CashReceipt
                        WHERE TenantId=@Tenant AND TripId=@Trip) AS Collected,
                    (SELECT COALESCE(SUM(a.AppliedAmount),0) FROM dbo.ReceiptAllocation a
                        JOIN dbo.CashReceipt r ON r.TenantId=a.TenantId AND r.Id=a.CashReceiptId
                        WHERE r.TenantId=@Tenant AND r.TripId=@Trip) AS Applied,
                    (SELECT COALESCE(SUM(a.OutstandingAmount),0) FROM dbo.ReceivableOpenItem a
                        JOIN dbo.SaleDelivery d ON d.TenantId=a.TenantId AND d.Id=a.SaleDeliveryId
                        WHERE d.TenantId=@Tenant AND d.TripId=@Trip) AS Outstanding,
                    (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect e
                        JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='CUSTODY') AS Custody,
                    (SELECT COALESCE(SUM(i.BaseQuantity),0) FROM dbo.DeliveryStockIssue i
                        JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.SaleDeliveryId
                        WHERE d.TenantId=@Tenant AND d.TripId=@Trip) AS Issued,
                    (SELECT COALESCE(SUM(i.Quantity),0) FROM dbo.F03LotIssue i
                        JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId
                        JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.DeliveryId
                        WHERE d.TenantId=@Tenant AND d.TripId=@Trip AND l.Code='EARLY') AS Early,
                    (SELECT COALESCE(SUM(i.Quantity),0) FROM dbo.F03LotIssue i
                        JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId
                        JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.DeliveryId
                        WHERE d.TenantId=@Tenant AND d.TripId=@Trip AND l.Code='LATE') AS Late,
                    (SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WHERE TenantId=@Tenant
                        AND EvidenceRef LIKE 'B01E3-W3A-%' AND VerificationStatus='VERIFIED'
                        AND VerifiedBy=@Actor AND VerifiedAtUtc IS NOT NULL) AS Counted,
                    (SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WHERE TenantId=@Tenant
                        AND EvidenceRef=@Pending AND VerificationStatus='PENDING'
                        AND VerifiedBy IS NULL AND VerifiedAtUtc IS NULL) AS Pending,
                    (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect e
                        JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='FUND') AS Fund,
                    (SELECT COUNT(*) FROM dbo.LedgerEffect e
                        JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='FUND') AS FundEffects,
                    (SELECT COUNT(*) FROM dbo.CashHandoverAcceptance
                        WHERE TenantId=@Tenant AND TripId=@Trip) AS CashierAcceptances,
                    (SELECT COALESCE(SUM(r.ConsumedBaseQuantity),0) FROM dbo.StockRight r
                        WHERE r.TenantId=@Tenant AND r.Id=@Right AND r.RightKind='B') AS QuotaConsumed,
                    (SELECT COALESCE(SUM(-e.QuantityDelta),0) FROM dbo.LedgerEffect e
                        JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='RIGHT_B_CONSUMED') AS LedgerQuotaConsumed,
                    (SELECT COALESCE(SUM(e.AmountDelta),0) FROM dbo.LedgerEffect e
                        JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        WHERE s.TenantId=@Tenant AND s.TripId=@Trip AND e.LedgerKind='COGS') AS LedgerCogs
                """, new { Tenant = tenant, Trip = trip, Actor = SalesActor, Right = right,
                    Pending = App02c1Service.B01E3CashRef(pending) }, cancellationToken: ct));
            Assert.Equal(4m, values.Sold);
            Assert.Equal(80000m, values.Collected);
            Assert.Equal(80000m, values.Applied);
            Assert.Equal(0m, values.Outstanding);
            Assert.Equal(80000m, values.Custody);
            Assert.Equal(4m, values.Issued);
            Assert.Equal(4m, values.Early);
            Assert.Equal(0m, values.Late);
            Assert.Equal(2m, values.Counted);
            Assert.Equal(1m, values.Pending);
            Assert.Equal(0m, values.Fund);
            Assert.Equal(0m, values.FundEffects);
            Assert.Equal(0m, values.CashierAcceptances);
            Assert.Equal(4m, values.QuotaConsumed);
            Assert.Equal(4m, values.LedgerQuotaConsumed);
            Assert.Equal(48000m, values.LedgerCogs);
            var stock = await db.QuerySingleAsync<(decimal Quantity,decimal Value)>(new CommandDefinition("""
                SELECT OnHandBaseQuantity AS Quantity,OnHandCostAmount AS Value
                FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku
                """, new { Tenant = tenant, Vehicle = vehicle, Sku = sku }, cancellationToken: ct));
            Assert.Equal(0m, stock.Quantity);
            Assert.Equal(0m, stock.Value);
            string peerAfter = await B01DSaleDigest(peer);
            Assert.Equal(peerBefore, peerAfter);
            var rows = (await db.QueryAsync<W3ACommittedRow>(new CommandDefinition("""
                SELECT s.Id AS SourceId,c.ProducerId,c.CommandId,c.ActorId,c.Status AS CommandStatus,c.OutcomeCode,
                    e.EvidenceRef,e.VerifiedBy,e.VerificationStatus,e.VerifiedAmount,
                    r.ReceivedAmount,r.AppliedAmount,d.PayableAmount,d.BaseQuantity,d.CostAmount,
                    d.TripId,d.CustomerId,d.ShipToSnapshotId
                FROM dbo.SaleDelivery d
                JOIN dbo.BusinessSource s ON s.TenantId=d.TenantId AND s.Id=d.BusinessSourceId
                JOIN dbo.BusinessCommand c ON c.TenantId=s.TenantId AND c.Id=s.BusinessCommandId
                JOIN dbo.CashReceipt r ON r.TenantId=d.TenantId AND r.SaleDeliveryId=d.Id
                JOIN dbo.VerifiedCashEvidence e ON e.TenantId=r.TenantId
                    AND e.EvidenceRef=r.VerificationEvidenceRef
                WHERE d.TenantId=@Tenant AND d.TripId=@Trip AND d.RightKind='B'
                ORDER BY c.CommandId
                """, new { Tenant = tenant, Trip = trip }, cancellationToken: ct))).ToArray();
            Assert.Equal(2, rows.Length);
            Assert.All(rows, row =>
            {
                Assert.Equal("APPLIED", row.CommandStatus);
                Assert.Equal("B01E3_W3A_POSTED", row.OutcomeCode);
                Assert.Equal("VERIFIED", row.VerificationStatus);
                Assert.Equal(SalesActor, row.VerifiedBy);
                Assert.Equal(40000m, row.VerifiedAmount);
                Assert.Equal(40000m, row.ReceivedAmount);
                Assert.Equal(40000m, row.AppliedAmount);
                Assert.Equal(40000m, row.PayableAmount);
                Assert.Equal(2m, row.BaseQuantity);
                Assert.Equal(24000m, row.CostAmount);
                Assert.Equal(App01c2BPostingService.W3AReference(tenant, row.ProducerId, row.CommandId),
                    row.EvidenceRef);
            });
            Assert.Equal(source, rows.Single(row => row.CommandId == original.CommandId).SourceId);
            // Both tenant theories execute the ordinary owned atomic-sale admission
            // proof, including a deliberately mismatched source quantity and right.
            await using (var proofTx = (SqlTransaction)await db.BeginTransactionAsync(ct))
            {
                Assert.True(await B01BLotExit.IsOwnedAtomicConsumption(db, proofTx, tenant, right, 4, ct));
                Assert.False(await B01BLotExit.IsOwnedAtomicConsumption(db, proofTx, tenant, right, 3, ct));
                Assert.False(await B01BLotExit.IsOwnedAtomicConsumption(db, proofTx, tenant, Guid.NewGuid(), 4, ct));
                Assert.Equal(1, await db.ExecuteAsync(new CommandDefinition("""
                    UPDATE dbo.BusinessCommand SET OutcomeCode='B01E3_W3A_REJECTED'
                    WHERE TenantId=@Tenant AND CommandId=@Command AND OutcomeCode='B01E3_W3A_POSTED'
                    """, new { Tenant=tenant, Command=original.CommandId }, proofTx, cancellationToken:ct)));
                Assert.False(await B01BLotExit.IsOwnedAtomicConsumption(db,proofTx,tenant,right,4,ct));
                await proofTx.RollbackAsync(ct);
            }
            observations.Add(new { stage = "posted-atomic", tenant, trip, right, source, values,
                originalCommandId = original.CommandId,
                lookupSource = lookup.SourceId, lookupCode = lookup.OutcomeCode,
                rejectedLookupCode = rejectedLookup.OutcomeCode, legacyLookupMissing = legacyLookup is null,
                stock = new { stock.Quantity, stock.Value },
                peerBefore, peerAfter, rows, replay = replay.Replayed,
                race = race.Select(x => new { x.Status, x.OutcomeCode, x.ReasonCode }).ToArray() });
            complete = true;
            if (raceOnly)
                await VerifyW3CCaseAcceptRace(scratch, connections, db, tenant, trip, peer);
            else
                await VerifyW3CDiscrepancy(scratch, connections, db, tenant, trip, peer,trialCaseMode,clock,signedCaseHttp);
        }
        finally
        {
            if (!raceOnly && !ownerQuotaRaceOnly && !saleSafetyOnly && trialCaseMode is null)
                await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory, "b01e3-w3a-" + tenant,
                new { schema = "B01E3_W3A_ATOMIC_CASH_SQL_V1", sourceHeadSha = FailureDiagnostics.Sha(
                    Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA") ??
                    Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    fixtureNonce = scratch.Nonce, tenant, complete, observations },
                CancellationToken.None);
            if (File.Exists(clock)) File.Delete(clock);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    private sealed class W3CRaceState
    {
        public int Cases { get; set; }
        public int Acceptances { get; set; }
        public int CountEvidence { get; set; }
        public int CasePostingLines { get; set; }
        public int LedgerRows { get; set; }
        public decimal Custody { get; set; }
        public decimal Fund { get; set; }
        public decimal StockQty { get; set; }
        public decimal StockCost { get; set; }
        public decimal Outstanding { get; set; }
        public int Receipts { get; set; }
        public int CustodyOutEffects { get; set; }
        public int FundInEffects { get; set; }
        public decimal AcceptanceAmount { get; set; }
    }

    // Separate fresh owned scratch per tenant; preserve the original W3A/W3C
    // receipts and exact/short/excess scenarios. Only the actual race winner
    // determines the expected branch, never a weakened accounting oracle.
    private async Task VerifyW3CCaseAcceptRace(SqlScratchFixture scratch, TenantConnections connections,
        SqlConnection db, string tenant, Guid trip, string peer)
    {
        var observations = new List<object>();
        bool complete = false;
        string Next() => Guid.NewGuid().ToString("N");
        const string assignee = "w3c-race-assignee";
        const decimal offered = 40000m;
        var sales = Principal(tenant, SalesActor, "sales");
        var cashier = Principal(tenant, CashierActor, "cashier");
        var service = new App01dCashierUnloadService(connections);
        try
        {
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy)
                VALUES(@Tenant,@Assignee,'trip_assignee',1,'W3C-race-fixture');
                INSERT dbo.App05TripOperator(TenantId,TripId,ActorId,IsActive)
                VALUES(@Tenant,@Trip,@Assignee,1);
                """, new { Tenant = tenant, Trip = trip, Assignee = assignee }, cancellationToken: ct));
            string peerBefore = await B01DSaleDigest(peer);
            Guid offer = Applied(await service.OfferD3Async(sales,
                new(SalesActor, Next(), Next(), trip, offered), ct));
            var args = new { Tenant = tenant, Trip = trip, Offer = offer };
            Task<W3CRaceState> ReadState() => db.QuerySingleAsync<W3CRaceState>(new CommandDefinition("""
                SELECT
                  (SELECT COUNT(*) FROM dbo.B01E3CashDiscrepancy WHERE TenantId=@Tenant AND OfferId=@Offer) Cases,
                  (SELECT COUNT(*) FROM dbo.CashHandoverAcceptance WHERE TenantId=@Tenant AND OfferId=@Offer) Acceptances,
                  (SELECT COUNT(*) FROM dbo.CashierCountEvidence WHERE TenantId=@Tenant AND TripId=@Trip) CountEvidence,
                  (SELECT COUNT(*) FROM dbo.BusinessSourceLine l JOIN dbo.B01E3CashDiscrepancy c
                    ON c.TenantId=l.TenantId AND c.CaseId=l.BusinessSourceId
                    WHERE c.TenantId=@Tenant AND c.OfferId=@Offer) CasePostingLines,
                  (SELECT COUNT(*) FROM dbo.LedgerEffect WHERE TenantId=@Tenant) LedgerRows,
                  (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND LedgerKind='CUSTODY') Custody,
                  (SELECT COALESCE(SUM(AmountDelta),0) FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND LedgerKind='FUND') Fund,
                  (SELECT COALESCE(SUM(OnHandBaseQuantity),0) FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant) StockQty,
                  (SELECT COALESCE(SUM(OnHandCostAmount),0) FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant) StockCost,
                  (SELECT COALESCE(SUM(OutstandingAmount),0) FROM dbo.ReceivableOpenItem WHERE TenantId=@Tenant) Outstanding,
                  (SELECT COUNT(*) FROM dbo.CashReceipt WHERE TenantId=@Tenant AND TripId=@Trip) Receipts,
                  (SELECT COUNT(*) FROM dbo.LedgerEffect e JOIN dbo.CashHandoverAcceptance a
                    ON a.TenantId=e.TenantId AND a.SourceLineId=e.BusinessSourceLineId
                    WHERE a.TenantId=@Tenant AND a.OfferId=@Offer AND e.LedgerKind='CUSTODY'
                    AND e.AmountDelta=-a.AcceptedAmount) CustodyOutEffects,
                  (SELECT COUNT(*) FROM dbo.LedgerEffect e JOIN dbo.CashHandoverAcceptance a
                    ON a.TenantId=e.TenantId AND a.SourceLineId=e.BusinessSourceLineId
                    WHERE a.TenantId=@Tenant AND a.OfferId=@Offer AND e.LedgerKind='FUND'
                    AND e.AmountDelta=a.AcceptedAmount) FundInEffects,
                  (SELECT COALESCE(SUM(AcceptedAmount),0) FROM dbo.CashHandoverAcceptance
                    WHERE TenantId=@Tenant AND OfferId=@Offer) AcceptanceAmount
                """, args, cancellationToken: ct));
            var before = await ReadState();
            Assert.Equal(80000m, before.Custody);
            Assert.Equal(0m, before.Fund);
            Assert.Equal(0, before.Cases);
            Assert.Equal(0, before.Acceptances);
            Assert.Equal(0, before.CountEvidence);
            var mismatch = new B01E3CashDiscrepancyInput(CashierActor, Next(), Next(), trip,
                offer, offered, 39999m, "VND", true, "W3C-race-proof", assignee, ClockExpired);
            var accept = new App03CashCount(CashierActor, Next(), Next(), trip, offer, offered);
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<BusinessCommandOutcome> CaseArm()
            {
                await start.Task;
                return await new App01dCashierUnloadService(connections).RecordW3CDiscrepancy(cashier, mismatch, ct);
            }
            async Task<BusinessCommandOutcome> AcceptArm()
            {
                await start.Task;
                return await new App01dCashierUnloadService(connections).AcceptApp03CashAsync(cashier, accept, ct);
            }
            var caseTask = CaseArm();
            var acceptTask = AcceptArm();
            start.SetResult(true);
            var outcomes = await Task.WhenAll(caseTask, acceptTask);
            var after = await ReadState();
            string peerAfter = await B01DSaleDigest(peer);
            observations.Add(new { stage = "race", offer, caseCommandId = mismatch.CommandId,
                acceptCommandId = accept.CommandId, before, after, peerBefore, peerAfter,
                caseOutcome = outcomes[0], acceptOutcome = outcomes[1] });
            Assert.Single(outcomes, x => x.Status == "APPLIED");
            Assert.Single(outcomes, x => x.Status == "REJECTED");
            bool caseWon = outcomes[0].Status == "APPLIED";
            var report = await service.D3Report(cashier, trip, ct);
            if (caseWon)
            {
                Assert.Equal("CASH_HANDOVER_DISCREPANCY_RECORDED", outcomes[0].OutcomeCode);
                Rejected(outcomes[1], "CASH_HANDOVER_DISCREPANCY_OPEN");
                Assert.Equal(Applied(outcomes[0]), report.CashDiscrepancy?.CaseId);
                Assert.Equal(offer, report.PendingOfferId);
                Assert.False(report.CanAccept);
                Assert.True((await service.RecordW3CDiscrepancy(cashier, mismatch, ct)).Replayed);
            }
            else
            {
                Assert.Equal("CASH_HANDOVER_ACCEPTED", outcomes[1].OutcomeCode);
                Rejected(outcomes[0], "OFFER_ALREADY_ACCEPTED");
                Assert.Null(report.PendingOfferId);
                Assert.Null(report.CashDiscrepancy);
                Assert.True((await service.AcceptApp03CashAsync(cashier, accept, ct)).Replayed);
            }
            Assert.Equal(caseWon ? 1 : 0, after.Cases);
            Assert.Equal(caseWon ? 0 : 1, after.Acceptances);
            Assert.Equal(caseWon ? 0 : 1, after.CountEvidence);
            Assert.Equal(0, after.CasePostingLines);
            Assert.Equal(before.LedgerRows + (caseWon ? 0 : 2), after.LedgerRows);
            Assert.Equal(before.Custody - (caseWon ? 0m : offered), after.Custody);
            Assert.Equal(before.Fund + (caseWon ? 0m : offered), after.Fund);
            Assert.Equal(caseWon ? 0m : offered, after.AcceptanceAmount);
            Assert.Equal(caseWon ? 0 : 1, after.CustodyOutEffects);
            Assert.Equal(caseWon ? 0 : 1, after.FundInEffects);
            Assert.Equal(before.StockQty, after.StockQty);
            Assert.Equal(before.StockCost, after.StockCost);
            Assert.Equal(before.Outstanding, after.Outstanding);
            Assert.Equal(before.Receipts, after.Receipts);
            Assert.Equal(peerBefore, peerAfter);
            var caseLookup = await service.D3Outcome(cashier, trip, mismatch.ProducerId, mismatch.CommandId, ct);
            var acceptLookup = await service.D3Outcome(cashier, trip, accept.ProducerId, accept.CommandId, ct);
            Assert.NotNull(caseLookup);
            Assert.NotNull(acceptLookup);
            Assert.Equal(outcomes[0].Status, caseLookup.Status);
            Assert.Equal(outcomes[1].Status, acceptLookup.Status);
            Assert.Equal(outcomes[0].SourceId, caseLookup.SourceId);
            Assert.Equal(outcomes[1].SourceId, acceptLookup.SourceId);
            Assert.Equal(JsonSerializer.Serialize(after), JsonSerializer.Serialize(await ReadState()));
            observations.Add(new { stage = "replay-lookup", caseLookup, acceptLookup, final = await ReadState() });
            complete = true;
        }
        finally
        {
            await FailureDiagnostics.WriteAsync(AppContext.BaseDirectory, "b01e3-w3c-race-" + tenant,
                new { schema = "B01E3_W3C_CASE_ACCEPT_RACE_SQL_V1",
                    sourceHeadSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("APP02A4_SOURCE_HEAD_SHA")
                        ?? Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? "LOCAL") ?? "INVALID",
                    workflowSha = FailureDiagnostics.Sha(Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "LOCAL") ?? "INVALID",
                    runId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    fixtureNonce = scratch.Nonce, tenant, complete, observations }, CancellationToken.None);
        }
    }
}
