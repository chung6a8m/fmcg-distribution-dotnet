using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

internal static class App03DevSessionEvidence
{
    private const string C1 = "/api/synthetic/app02c1";
    private const string C2 = "/api/synthetic/app02c2";
    private const string C3 = "/api/synthetic/app02c3";
    private const string C4 = "/api/synthetic/app02c4";
    private const string Tenant = "tenant-a";
    private const string SkuCatalog = "/api/synthetic/app03/skus";
    private const string WarehouseCatalog = "/api/synthetic/app03/warehouses";
    private static readonly string[] Tables =
    [
        "AOrder", "AOrderLine", "AConfirmedLineSnapshot", "TripManifestLine", "SaleDelivery",
        "ReceivableOpenItem", "PhysicalStockOpening", "PhysicalStockBalance", "PhysicalStockMovement",
        "C2CommercialPolicy", "F04PricePlan", "F04DeliveryPricing", "BusinessCommand", "BusinessSource",
        "LedgerEffect", "C1Command", "App02ActorRoleGrant", "F03LotOpening", "F03LotIssue", "F04PriceLine",
        "StockPool", "C1RegisteredShipToRevision", "LocalApp03Bootstrap", "F04PlanQuote", "C2OrderDraft", "Sku", "Customer", "App03GoodsReceipt", "App03GoodsReceiptLine", "F03Lot", "App03ReceiptReadiness", "App03SalesStockReady",
        "App03CommercialProposal", "App03CommercialApproval", "App03CommercialCheckerGrant", "C2LinePolicy"
    ];

    internal static async Task Run(string root, string source)
    {
        var run = new DemoRun(Guid.NewGuid().ToString("N"));
        var foreign = new DemoRun(Guid.NewGuid().ToString("N"));
        // Includes the 01B public API/SQL matrix and its live browser recovery journey.
        // Per-request transport deadlines and all pre-existing assertions are unchanged.
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = deadline.Token;
        Task? hostTask = null;
        var expectedAr = 20000m;
        var expectedCost = 6667m;
        bool foreignCreated = false;
        bool removed = false;
        try
        {
            var active = await Open("Start");
            string webOrigin = active.WebUrl;
            await Reject(() => RunOperation("Remove"), "in use");
            var catalog = await Read<C2Catalog>(active, C2 + "/catalog");
            var customer = catalog.Customers.Single(row => row.Label.StartsWith("C2-FIXTURE", StringComparison.Ordinal));
            Ensure(catalog.Trips.Count == 2, "APP-03.2 must prepare two trips on day one.");
            var trip = catalog.Trips.Single(row => row.Label == "DEV-20261123-A");
            var sku = catalog.Skus.Single(row => row.Label.StartsWith("R-05 ·", StringComparison.Ordinal));
            var warehouse = catalog.Warehouses.Single(row => row.Label == "C2-MAIN");
            var master = await Read<C1Detail>(active, C1 + $"/customers/{customer.Id}");
            var registered = master.RegisteredShipTos.Single();
            Ensure(master.Outlets.Single().Id == registered.OutletId, "The seeded ship-to is not linked to its outlet.");
            // Create real master data, never seed the expected result directly into SQL.
            var skuCommand = new App03SkuCreate(Guid.NewGuid(), " sku-lifecycle-01 ", " Nước uống   mẫu ", "Chai");
            var createdSku = await Read<C1Outcome>(active, SkuCatalog + "/create", skuCommand);
            Ensure(createdSku.Id is Guid && createdSku.Code == "APPLIED" && !createdSku.Replayed,
                "SKU create did not apply.");
            var expectedSku = new App03Sku(createdSku.Id!.Value, "SKU-LIFECYCLE-01", "Nước uống mẫu", "Chai", false);
            Ensure((await Read<App03Sku[]>(active, SkuCatalog)).Single(row => row.Id == expectedSku.Id) == expectedSku,
                "SKU catalog did not read the persisted normalized fields.");
            await Expect(active, SkuCatalog + "/create", HttpStatusCode.Conflict,
                skuCommand with { CommandId = Guid.NewGuid(), Code = "SKU-LIFECYCLE-01" });
            await Expect(active, SkuCatalog + "/create", HttpStatusCode.BadRequest,
                skuCommand with { CommandId = Guid.NewGuid(), Name = " " });
            await Expect(active, SkuCatalog + "/create", HttpStatusCode.Conflict, skuCommand with { Name = "Different" });
            await Expect(active, SkuCatalog, HttpStatusCode.Forbidden, token: active.ReceiverToken);
            await Expect(active, SkuCatalog + "/create", HttpStatusCode.Forbidden, skuCommand, active.ReceiverToken);
            var skuOutcomeUrl = SkuCatalog + $"/commands/{skuCommand.CommandId}";
            await Expect(active, skuOutcomeUrl, HttpStatusCode.NotFound, token: active.PeerToken);
            Ensure(!(await Read<App03Sku[]>(active, SkuCatalog, token: active.PeerToken)).Any(row => row.Code == expectedSku.Code),
                "SKU leaked to peer tenant.");
            Ensure(!(await Read<C2Catalog>(active, C2 + "/catalog")).Skus.Any(row => row.Id == expectedSku.Id),
                "An unactivated SKU is offered for sales.");
            // Exercise the existing C1 master, not a second catalog or seeded expectation.
            string[] customerEffectTables = ["LedgerEffect", "BusinessSource", "AOrder", "ReceivableOpenItem", "PhysicalStockBalance"];
            var customerEffectsBefore = await DevF01Evidence.Capture(run, customerEffectTables);
            var customerCommand = new C1CustomerInput(Guid.NewGuid(), null, null, " z-customer-lifecycle ", " Cửa hàng   mẫu ");
            const string customerSave = C1 + "/customers/save";
            var createdCustomer = await Read<C1Outcome>(active, customerSave, customerCommand);
            Ensure(createdCustomer.Code == "APPLIED" && createdCustomer.Id is Guid && !createdCustomer.Replayed,
                "Customer creation did not apply.");
            var customerId = createdCustomer.Id!.Value;
            var initialCustomer = (await Read<C1Detail>(active, C1 + $"/customers/{customerId}")).Customer;
            Ensure(initialCustomer.Id == customerId && initialCustomer.Code == "Z-CUSTOMER-LIFECYCLE"
                && initialCustomer.Name == "Cửa hàng mẫu" && initialCustomer.IsActive,
                "Customer normalization or existing active-state contract changed.");
            var editCustomer = new C1CustomerInput(Guid.NewGuid(), customerId, initialCustomer.Version,
                initialCustomer.Code, "Cửa hàng mẫu đã sửa");
            var edited = await Read<C1Outcome>(active, customerSave, editCustomer);
            Ensure(edited.Code == "APPLIED" && edited.Id == customerId && !edited.Replayed, "Customer edit did not apply.");
            var expectedCustomer = (await Read<C1Detail>(active, C1 + $"/customers/{customerId}")).Customer;
            Ensure(expectedCustomer.Name == "Cửa hàng mẫu đã sửa" && expectedCustomer.Id == customerId
                && expectedCustomer.Code == initialCustomer.Code && expectedCustomer.IsActive
                && expectedCustomer.Version != initialCustomer.Version, "Customer edit did not advance rowversion.");
            await Expect(active, customerSave, HttpStatusCode.Conflict, editCustomer with { CommandId = Guid.NewGuid() });
            await Expect(active, customerSave, HttpStatusCode.Conflict, customerCommand with { CommandId = Guid.NewGuid() });
            await Expect(active, customerSave, HttpStatusCode.BadRequest, customerCommand with { CommandId = Guid.NewGuid(), Name = " " });
            await Expect(active, customerSave, HttpStatusCode.Conflict, customerCommand with { Name = "Different" });
            await Expect(active, customerSave, HttpStatusCode.Forbidden, customerCommand, active.ReceiverToken);
            var customerOutcomeUrl = C1 + $"/commands/{customerCommand.CommandId}";
            await Expect(active, customerOutcomeUrl, HttpStatusCode.NotFound, token: active.PeerToken);
            await Expect(active, C1 + $"/customers/{customerId}", HttpStatusCode.NotFound, token: active.PeerToken);
            Ensure(!(await Read<C1Customer[]>(active, C1 + "/customers", token: active.PeerToken))
                .Any(row => row.Id == customerId || row.Code == expectedCustomer.Code), "Customer leaked to peer tenant.");
            var customerEffectsAfter = await DevF01Evidence.Capture(run, customerEffectTables);
            Ensure(customerEffectsBefore.SequenceEqual(customerEffectsAfter), "Master changes created business effects.");

            // StockLocation is the sole master, with no opening or allocation side effects.
            string[] warehouseEffectTables = ["StockPool", "StockRight", "PhysicalStockOpening", "PhysicalStockBalance",
                "PhysicalStockMovement", "AOrder", "BusinessCommand", "BusinessSource", "LedgerEffect", "ReceivableOpenItem"];
            var warehouseEffectsBefore = await DevF01Evidence.Capture(run, warehouseEffectTables);
            const string warehouseSave = WarehouseCatalog + "/save";
            var initialWarehouses = await Read<App03Warehouse[]>(active, WarehouseCatalog, token: active.ReceiverToken);
            var operational = initialWarehouses.Single(row => row.Id == warehouse.Id);
            Ensure(operational.IsActive && !operational.CanEdit, "Operational warehouse must be read-only.");
            Ensure(!initialWarehouses.Any(row => row.Code is "DEV-TRUCK-A" or "DEV-TRUCK-B" or "F05-QA"),
                "Non-warehouse location leaked into the warehouse catalog.");
            var warehouseCommand = new App03WarehouseSave(Guid.NewGuid(), null, null, " wh-lifecycle-01 ");
            var createdWarehouse = await Read<C1Outcome>(active, warehouseSave, warehouseCommand, active.ReceiverToken);
            Ensure(createdWarehouse.Code == "APPLIED" && createdWarehouse.Id is Guid && !createdWarehouse.Replayed,
                "Warehouse create did not apply.");
            Guid warehouseId = createdWarehouse.Id!.Value;
            var initialWarehouse = (await Read<App03Warehouse[]>(active, WarehouseCatalog, token: active.ReceiverToken))
                .Single(row => row.Id == warehouseId);
            Ensure(initialWarehouse.Code == "WH-LIFECYCLE-01" && !initialWarehouse.IsActive && initialWarehouse.CanEdit,
                "Warehouse normalization or inactive state differs.");
            var warehouseEdit = new App03WarehouseSave(Guid.NewGuid(), warehouseId, initialWarehouse.Version, "WH-LIFECYCLE-02");
            var editedWarehouse = await Read<C1Outcome>(active, warehouseSave, warehouseEdit, active.ReceiverToken);
            var expectedWarehouse = (await Read<App03Warehouse[]>(active, WarehouseCatalog, token: active.ReceiverToken))
                .Single(row => row.Id == warehouseId);
            Ensure(editedWarehouse.Code == "APPLIED" && editedWarehouse.Id == warehouseId && !editedWarehouse.Replayed
                && expectedWarehouse.Code == "WH-LIFECYCLE-02" && !expectedWarehouse.IsActive && expectedWarehouse.CanEdit
                && expectedWarehouse.Version != initialWarehouse.Version, "Warehouse edit did not preserve identity or advance version.");
            await ExpectWarehouseRejected(active, HttpStatusCode.Conflict, "STALE_VERSION",
                warehouseEdit with { CommandId = Guid.NewGuid() }, active.ReceiverToken);
            await ExpectWarehouseRejected(active, HttpStatusCode.Conflict, "WAREHOUSE_CODE_IN_USE", warehouseCommand with
                { CommandId = Guid.NewGuid(), Code = "wh-lifecycle-02" }, active.ReceiverToken);
            await ExpectWarehouseRejected(active, HttpStatusCode.Conflict, "WAREHOUSE_CODE_IN_USE", warehouseCommand with
                { CommandId = Guid.NewGuid(), Code = "DEV-TRUCK-A" }, active.ReceiverToken);
            await ExpectWarehouseRejected(active, HttpStatusCode.Conflict, "WAREHOUSE_CODE_IN_USE", warehouseCommand with
                { CommandId = Guid.NewGuid(), Code = "C2-MAIN" }, active.ReceiverToken);
            await ExpectWarehouseRejected(active, HttpStatusCode.BadRequest, "WAREHOUSE_FIELDS_INVALID", warehouseCommand with
                { CommandId = Guid.NewGuid(), Code = " " }, active.ReceiverToken);
            await ExpectWarehouseRejected(active, HttpStatusCode.Conflict, "COMMAND_PAYLOAD_CONFLICT",
                warehouseCommand with { Code = "OTHER" }, active.ReceiverToken);
            await ExpectWarehouseRejected(active, HttpStatusCode.Conflict, "WAREHOUSE_READ_ONLY",
                new App03WarehouseSave(Guid.NewGuid(), operational.Id, operational.Version, "MAIN-RENAMED"), active.ReceiverToken);
            await ExpectWarehouseRejected(active, HttpStatusCode.NotFound, "WAREHOUSE_NOT_FOUND",
                warehouseEdit with { CommandId = Guid.NewGuid(), Id = trip.Id }, active.ReceiverToken);
            await Expect(active, WarehouseCatalog, HttpStatusCode.Forbidden, token: active.FinanceToken);
            await Expect(active, warehouseSave, HttpStatusCode.Forbidden, warehouseCommand, active.FinanceToken);
            var warehouseOutcomeUrl = WarehouseCatalog + $"/commands/{warehouseCommand.CommandId}";
            await Expect(active, warehouseOutcomeUrl, HttpStatusCode.NotFound, token: active.SourceToken);
            await Expect(active, warehouseOutcomeUrl, HttpStatusCode.NotFound, token: active.PeerToken);
            await ExpectWarehouseRejected(active, HttpStatusCode.NotFound, "WAREHOUSE_NOT_FOUND",
                warehouseEdit with { CommandId = Guid.NewGuid(), Version = expectedWarehouse.Version }, active.PeerToken);
            Ensure(!(await Read<App03Warehouse[]>(active, WarehouseCatalog, token: active.PeerToken))
                .Any(row => row.Id == warehouseId || row.Code == expectedWarehouse.Code), "Warehouse leaked to peer tenant.");
            Ensure(!(await Read<C2Catalog>(active, C2 + "/catalog")).Warehouses.Any(row => row.Id == warehouseId),
                "An unactivated warehouse is offered for stock operations.");
            var warehouseEffectsAfter = await DevF01Evidence.Capture(run, warehouseEffectTables);
            Ensure(warehouseEffectsBefore.SequenceEqual(warehouseEffectsAfter), "Warehouse changes created business effects.");

            var (orderId, delivery) = await LoadOrder(trip.Id);

            // The transport observes completion, then discards the response before the caller learns the source ID.
            using (var droppedAck = await Send(active, C4 + "/deliver", delivery, ct))
                Ensure(droppedAck.StatusCode == HttpStatusCode.OK, "Delivery did not commit at the lost ACK checkpoint.");

            await using var db = new SqlConnection(run.Connection(Tenant));
            var skuSql = await db.QuerySingleAsync<App03Sku>(new CommandDefinition("""
                SELECT Id,Code,Name,BaseUom,IsActive FROM dbo.Sku WHERE TenantId=@Tenant AND Code=@Code
                """, new { Tenant, expectedSku.Code }, cancellationToken: ct));
            Ensure(skuSql == expectedSku, "Independent SKU SQL row differs from the expected fields.");
            await using (var peerDb = new SqlConnection(run.Connection("tenant-b")))
                Ensure(await peerDb.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT COUNT(*) FROM dbo.Sku WHERE Code=@Code OR Id=@Id
                    """, new { expectedSku.Code, expectedSku.Id }, cancellationToken: ct)) == 0,
                    "Peer SQL contains the new SKU.");
            const string customerSql = """
                SELECT Id,Code,Name,IsActive,CONVERT(varchar(16),CONVERT(binary(8),RowVersion),2) AS Version
                FROM dbo.Customer WHERE TenantId=@Tenant AND Code=@Code
                """;
            var persistedCustomer = await db.QuerySingleAsync<C1Customer>(new CommandDefinition(customerSql,
                new { Tenant, expectedCustomer.Code }, cancellationToken: ct));
            Ensure(persistedCustomer == expectedCustomer, "Independent Customer SQL row differs from the API result.");
            await using (var peerCustomerDb = new SqlConnection(run.Connection("tenant-b")))
                Ensure(await peerCustomerDb.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT COUNT(*) FROM dbo.Customer WHERE Code=@Code OR Id=@Id
                    """, new { expectedCustomer.Code, expectedCustomer.Id }, cancellationToken: ct)) == 0,
                    "Peer SQL contains the new customer.");
            // Independent SQL witness: both exact commands, actor, kind, result and
            // successful terminal outcome must exist; do not hard-code editability.
            const string warehouseSql = """
                SELECT l.Id,l.Code,l.IsActive,CONVERT(varchar(16),CONVERT(binary(8),l.RowVersion),2) AS Version,
                    CAST(CASE WHEN l.IsActive=0 AND (
                        SELECT COUNT(*) FROM dbo.C1Command c
                        WHERE c.TenantId=l.TenantId AND c.ActorId=@Actor AND c.Kind='WAREHOUSE_SAVE'
                            AND c.CommandId IN (@Create,@Edit) AND c.ResultId=l.Id
                            AND c.Code='APPLIED' AND c.HttpStatus=200
                    )=2 AND NOT EXISTS (SELECT 1 FROM dbo.App03ReceiptReadiness r WHERE r.TenantId=l.TenantId
                        AND r.LocationId=l.Id) THEN 1 ELSE 0 END AS bit) AS CanEdit
                FROM dbo.StockLocation l WHERE l.TenantId=@Tenant AND l.Id=@Id AND l.Kind='WAREHOUSE'
                """;
            var warehouseScope = new { Tenant, Id = warehouseId, Actor = DevF05Evidence.Receiver,
                Create = warehouseCommand.CommandId, Edit = warehouseEdit.CommandId };
            var persistedWarehouse = await db.QuerySingleAsync<App03Warehouse>(new CommandDefinition(warehouseSql,
                warehouseScope, cancellationToken: ct));
            Ensure(persistedWarehouse == expectedWarehouse, "Independent StockLocation SQL row differs from the API result.");
            var nonWarehouse = await db.QuerySingleAsync<(Guid Id, string Version)>(new CommandDefinition("""
                SELECT Id,CONVERT(varchar(16),CONVERT(binary(8),RowVersion),2) AS Version
                FROM dbo.StockLocation WHERE TenantId=@Tenant AND Code='DEV-TRUCK-A'
                """, new { Tenant }, cancellationToken: ct));
            await ExpectWarehouseRejected(active, HttpStatusCode.NotFound, "WAREHOUSE_NOT_FOUND",
                new App03WarehouseSave(Guid.NewGuid(), nonWarehouse.Id, nonWarehouse.Version, "VEHICLE-RENAMED"), active.ReceiverToken);
            await using (var peerWarehouseDb = new SqlConnection(run.Connection("tenant-b")))
                Ensure(await peerWarehouseDb.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT COUNT(*) FROM dbo.StockLocation WHERE Code=@Code OR Id=@Id
                    """, new { expectedWarehouse.Code, expectedWarehouse.Id }, cancellationToken: ct)) == 0,
                    "Peer SQL contains the new warehouse.");
            var before = await ReadDelivery(db);
            Ensure(before.OrderId == orderId && before.Outstanding == expectedAr && before.Cost == expectedCost
                && before.Quantity == 2 && before.Lot == "RET-ORIGIN", "Unexpected original sale/AR/lot.");
            var originalToken = active.SourceToken;
            var snapshot = await CapturePreservedRows(run);
            using (var api = Process.GetProcessById(active.ApiPid))
            using (var vite = Process.GetProcessById(active.VitePid))
            {
                var isolated = Directory.CreateTempSubdirectory("fmcg-app03-stop-");
                string script = Path.Combine(isolated.FullName, "Run-App03Dev.ps1");
                try
                {
                    File.Copy(Path.Combine(root, "scripts", "Run-App03Dev.ps1"), script);
                    await StopUsingScript(script, run.Id, ct);
                    await hostTask!.WaitAsync(ct);
                    Ensure(api.HasExited && vite.HasExited, "Stop without build outputs left a host running.");
                }
                finally
                {
                    File.Delete(script);
                    isolated.Delete(recursive: false);
                }
            }
            var afterStop = await CapturePreservedRows(run);
            Ensure(snapshot.SequenceEqual(afterStop), "Stop without build outputs changed database rows.");

            // Simulate a recoverable startup failure without changing either database.
            using (var occupied = new TcpListener(IPAddress.Loopback, App02c1Dev.ApiPort))
            {
                occupied.Start();
                await Reject(() => RunOperation("Resume"), $"port {App02c1Dev.ApiPort}");
            }
            var afterFailure = await CapturePreservedRows(run);
            Ensure(snapshot.SequenceEqual(afterFailure), "Failed Resume changed database rows.");

            active = await Open("Resume");
            Ensure(active.WebUrl == webOrigin, "Resume changed the origin used for browser pending commands.");
            await Expect(active, C1 + "/session", HttpStatusCode.Unauthorized, token: originalToken);
            var identity = await Read<C1Identity>(active, C1 + "/session");
            Ensure(identity.SessionId == run.Id && identity.TenantId == Tenant && identity.ActorId == "c1-dev-sales",
                "Resume changed the run, actor or binding.");
            var skuAfterResume = (await Read<App03Sku[]>(active, SkuCatalog)).Single(row => row.Id == expectedSku.Id);
            var skuRecovered = await Read<C1Outcome>(active, skuOutcomeUrl);
            var skuReplayed = await Read<C1Outcome>(active, SkuCatalog + "/create", skuCommand);
            Ensure(skuAfterResume == expectedSku && skuRecovered.Id == expectedSku.Id && skuRecovered.Replayed
                && skuReplayed.Id == expectedSku.Id && skuReplayed.Replayed,
                "SKU row or original command changed after Stop/Resume.");
            var customerAfterResume = (await Read<C1Customer[]>(active, C1 + "/customers"))
                .Single(row => row.Id == customerId);
            var customerRecovered = await Read<C1Outcome>(active, customerOutcomeUrl);
            var customerReplayed = await Read<C1Outcome>(active, customerSave, customerCommand);
            var editReplayed = await Read<C1Outcome>(active, customerSave, editCustomer);
            Ensure(customerAfterResume == expectedCustomer && customerRecovered.Id == customerId && customerRecovered.Replayed
                && customerReplayed.Id == customerId && customerReplayed.Replayed && editReplayed.Id == customerId
                && editReplayed.Replayed, "Customer or its original commands changed after Stop/Resume.");
            Ensure(await db.QuerySingleAsync<C1Customer>(new CommandDefinition(customerSql,
                new { Tenant, expectedCustomer.Code }, cancellationToken: ct)) == expectedCustomer,
                "Customer replay changed the row or its version.");
            var warehouseAfterResume = (await Read<App03Warehouse[]>(active, WarehouseCatalog, token: active.ReceiverToken))
                .Single(row => row.Id == warehouseId);
            var warehouseRecovered = await Read<C1Outcome>(active, warehouseOutcomeUrl, token: active.ReceiverToken);
            var warehouseReplayed = await Read<C1Outcome>(active, warehouseSave, warehouseCommand, active.ReceiverToken);
            var warehouseEditReplayed = await Read<C1Outcome>(active, warehouseSave, warehouseEdit, active.ReceiverToken);
            Ensure(warehouseAfterResume == expectedWarehouse && warehouseRecovered.Id == warehouseId && warehouseRecovered.Replayed
                && warehouseReplayed.Id == warehouseId && warehouseReplayed.Replayed
                && warehouseEditReplayed.Id == warehouseId && warehouseEditReplayed.Replayed,
                "Warehouse or its original commands changed after Stop/Resume.");
            Ensure(await db.QuerySingleAsync<App03Warehouse>(new CommandDefinition(warehouseSql,
                warehouseScope, cancellationToken: ct)) == expectedWarehouse,
                "Warehouse replay changed the row or its version.");
            var outcomeUrl = C4 + $"/trips/{trip.Id}/commands/{delivery.CommandId}";
            var recovered = await Read<JsonElement>(active, outcomeUrl);
            var replayed = await Post(C4 + "/deliver", delivery);
            var ar = (await Read<C4ArView[]>(active, C4 + $"/trips/{trip.Id}/ar")).Single();
            var order = (await Read<C2OrderView[]>(active, C2 + "/orders")).Single();
            Ensure(recovered.GetProperty("sourceId").GetGuid() == before.SourceId
                && replayed.GetProperty("sourceId").GetGuid() == before.SourceId
                && replayed.GetProperty("replayed").GetBoolean() && ar.SourceId == before.SourceId
                && order.Id == orderId && order.Lines.Single().Delivered == 2
                && ar.Outstanding == expectedAr && ar.Cost == expectedCost, "Source, delivery state or balance changed on recovery.");
            var afterReplay = await CapturePreservedRows(run);
            Ensure(snapshot.SequenceEqual(afterReplay), "Resume or replay changed seeded or posted rows.");

            // B01A independent peer fixture on day one. Promotion is the existing A stock
            // readiness command; no B writes. The short-dated lot expires naturally at NextDay.
            const string peerReceiptApi = "/api/synthetic/app03/goods-receipts";
            const string peerBApi = C3 + "/b-readiness";
            var peerBSku = (await Read<C1Outcome>(active, SkuCatalog + "/create",
                new App03SkuCreate(Guid.NewGuid(), "B01A-PEER-SKU", "B01A peer expiry witness", "EA"), active.PeerToken)).Id!.Value;
            var peerBWarehouse = (await Read<C1Outcome>(active, warehouseSave,
                new App03WarehouseSave(Guid.NewGuid(), null, null, "B01A-PEER-WH"), active.PeerToken)).Id!.Value;
            var peerBVersion = (await Read<App03Warehouse[]>(active, WarehouseCatalog, token: active.PeerToken))
                .Single(x => x.Id == peerBWarehouse).Version;
            var peerBReady = (await Read<C1Outcome>(active, peerReceiptApi + "/readiness",
                new App03PrepareReceipt(Guid.NewGuid(), peerBWarehouse, peerBVersion, peerBSku, "EA", "1", true), active.PeerToken)).Id!.Value;
            var peerBReceipt = await Read<App03ReceiptOutcome>(active, peerReceiptApi + "/post",
                new App03ReceiptInput(Guid.NewGuid(), peerBWarehouse, "B01A-PEER-IN", "", true,
                    [new(peerBSku, "2", "B01A-EXPIRES-TODAY", "2026-11-23", "10000"),
                     new(peerBSku, "3", "B01A-LATER", "2026-11-30", "10000")]), active.PeerToken);
            Ensure(peerBReceipt.Code == "APPLIED", "B01A peer receipt failed.");
            var peerBPromotion = await Read<C1Outcome>(active, peerReceiptApi + "/sales-readiness",
                new App03PromoteSalesStock(Guid.NewGuid(), peerBReady, peerBWarehouse, peerBSku, peerBVersion,
                    "5", "50000", true), active.PeerToken);
            Ensure(peerBPromotion.Code == "APPLIED" && peerBPromotion.Id.HasValue, "B01A peer promotion failed.");
            string peerBUrl = peerBApi + $"?warehouseId={peerBWarehouse}";
            var peerBDayOne = await Read<App03BReadinessCatalog>(active, peerBUrl, token: active.PeerToken);
            var peerBDayOneItem = peerBDayOne.Pairs.Single(x => x.ReadinessId == peerBReady);
            Ensure(!peerBDayOne.BWriteEnabled && peerBDayOne.BusinessDate.Date == new DateTime(2026, 11, 23)
                && peerBDayOneItem.PoolFree == 5 && peerBDayOneItem.EligibleFree == 5
                && peerBDayOneItem.Lots.Select(x => x.Code).SequenceEqual(["B01A-EXPIRES-TODAY", "B01A-LATER"]),
                "B01A expiry-day inclusion or FEFO order mismatch.");
            await Expect(active, peerBUrl, HttpStatusCode.NotFound, token: active.ReceiverToken);

            var date = new DateOnly(2026, 11, 24);
            await Reject(() => Advance(date), "in use");
            var (_, secondDelivery) = await LoadOrder(catalog.Trips.Single(t => t.Label == "DEV-20261123-B").Id);
            await Post(C4 + "/deliver", secondDelivery);
            var overnightDraft = await Post(C2 + "/drafts", new C2DraftInput(Guid.NewGuid(), customer.Id, trip.Id,
                await SelectShipTo(), [new(sku.Id, 2)]));
            await Stop();
            var beforeAdvance = await CapturePreservedRows(run);
            foreach (string tenant in DemoRun.Tenants) await App03DayBootstrap.Seed(run, tenant, ct);
            var afterSeed = await CapturePreservedRows(run);
            Ensure(beforeAdvance.SequenceEqual(afterSeed), "Reapplying seed changed live rows.");
            await Reject(() => Advance(date.AddDays(1)), "next date");

            // Fail after tenant A commits its next trip. Resume must finish preparation before serving either tenant.
            await using var nextDayPeer = new SqlConnection(run.Connection("tenant-b"));
            const string vehicle = "UPDATE dbo.StockLocation SET IsActive=@Enabled WHERE Code=N'DEV-TRUCK-A'";
            await nextDayPeer.ExecuteAsync(vehicle, new { Enabled = false });
            try
            {
                try { await Advance(date); throw new InvalidOperationException("Expected unavailable next-day vehicle."); }
                catch (SqlException ex) when (ex.Number == 51702) { }
                Ensure(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Trip WHERE BusinessDate='20261124'") == 1
                    && await nextDayPeer.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.Trip WHERE BusinessDate='20261124'") == 0,
                    "Expected an interrupted two-tenant preparation.");
            }
            finally { await nextDayPeer.ExecuteAsync(vehicle, new { Enabled = true }); }

            active = await Open("Resume");
            var afterAdvance = await CapturePreservedRows(run);
            Ensure(beforeAdvance.SequenceEqual(afterAdvance),
                "Preparing the next day changed opening, stock, policy or sales history.");
            var nextTrips = (await Read<C2Catalog>(active, C2 + "/catalog")).Trips;
            Ensure(nextTrips.Count == 1, "Day-two catalog must only offer trips for the current day.");
            var next = nextTrips.Single();
            Ensure(next.Label == "DEV-20261124-A", "Day-two catalog must offer the prepared trip for the current day.");
            var overnightReplay = await Post(C4 + "/deliver", delivery);
            Ensure(overnightReplay.GetProperty("sourceId").GetGuid() == before.SourceId
                && overnightReplay.GetProperty("replayed").GetBoolean(), "Original delivery replay changed after NextDay.");
            Guid selectionId = await SelectShipTo();
            await RejectStaleTrip(C2 + "/drafts", new C2DraftInput(Guid.NewGuid(), customer.Id, trip.Id,
                selectionId, [new(sku.Id, 2)]));
            await RejectStaleTrip(C2 + "/confirm", new C2ConfirmInput(Guid.NewGuid(),
                overnightDraft.GetProperty("sourceId").GetGuid()));
            var stillReadable = (await Read<C4ArView[]>(active, C4 + $"/trips/{trip.Id}/ar")).Single();
            Ensure(stillReadable == ar, "Original AR is no longer readable on the next day.");
            var (_, nextDelivery) = await LoadOrder(next.Id);
            await Post(C4 + "/deliver", nextDelivery);
            var businessDays = await ReadBusinessDays(db);
            var expectedDays = new[]
            {
                "DEV-20261123-A|2026-11-23|2026-11-23|2026-11-30|1|2|20000|6667|VND|RET-ORIGIN|2026-11-30|EA|1|0",
                "DEV-20261123-B|2026-11-23|2026-11-23|2026-11-30|1|2|20000|6667|VND|RET-ORIGIN|2026-11-30|EA|1|0",
                "DEV-20261124-A|2026-11-24|2026-11-24|2026-12-04|2|2|24000|6667|VND|RET-ORIGIN|2026-11-30|EA|1|0",
            };
            Ensure(businessDays.SequenceEqual(expectedDays), $"Unexpected dates or snapshots: {string.Join("; ", businessDays)}");
            var tenantA = await ReadBalances(db);
            var tenantB = await ReadBalances(nextDayPeer);
            Ensure(tenantA == new DayBalance(3, 0, 0, 64000, 3)
                && tenantB == new DayBalance(3, 6, 20001, 0, 0), "Incorrect shared MAIN balance or tenant isolation.");

            // Keep the three original delivery oracles unchanged. New independent
            // receipt cases begin only after their final Q/V and AR comparisons.
            const string receiptApi = "/api/synthetic/app03/goods-receipts";
            string receiptEvidence = Directory.CreateDirectory(Path.Combine(root, "TestResults", "app03-2", run.Id, "goods-receipt-sql")).FullName;
            // Emit bounded, individually named checkpoints before later stages can fail.
            // The complete session-review receipt remains the only lifecycle PASS.
            Task SaveReceiptCheckpoint(string stage, object proof) => File.WriteAllTextAsync(
                Path.Combine(receiptEvidence, stage + ".json"), JsonSerializer.Serialize(new
                {
                    schema = "APP03_GOODS_RECEIPT_CHECKPOINT_V1", stage, status = "CHECKPOINT_VERIFIED",
                    source, sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
                    runId = run.Id, tenant = Tenant,
                    workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    proof
                }, new JsonSerializerOptions { WriteIndented = true }), ct);
            // Query the peer's actual rows independently after natural business-day rollover.
            var peerBStock = await nextDayPeer.QuerySingleAsync<PeerBStockProof>("""
                SELECT b.OnHandBaseQuantity AS Quantity,b.OnHandCostAmount AS Value,
                    p.OnHandBaseQuantity AS Pool,p.AllocatedBaseQuantity AS Allocated
                FROM dbo.PhysicalStockBalance b JOIN dbo.StockPool p
                    ON p.TenantId=b.TenantId AND p.StockLocationId=b.StockLocationId AND p.SkuId=b.SkuId
                WHERE b.TenantId='tenant-b' AND b.StockLocationId=@Warehouse AND b.SkuId=@Sku
                """, new { Warehouse = peerBWarehouse, Sku = peerBSku });
            var peerBLots = (await nextDayPeer.QueryAsync<SalesLotProof>("""
                SELECT l.Code,l.ExpiresOn,SUM(i.Quantity) AS Quantity
                FROM dbo.App03GoodsReceiptLine i JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId
                WHERE i.TenantId='tenant-b' AND i.LocationId=@Warehouse AND l.SkuId=@Sku
                GROUP BY l.Code,l.ExpiresOn ORDER BY l.ExpiresOn,l.Code
                """, new { Warehouse = peerBWarehouse, Sku = peerBSku })).ToArray();
            Ensure(peerBStock == new PeerBStockProof(5, 50000, 5, 0)
                && peerBLots.SequenceEqual([new SalesLotProof("B01A-EXPIRES-TODAY", new DateTime(2026, 11, 23), 2),
                    new SalesLotProof("B01A-LATER", new DateTime(2026, 11, 30), 3)]),
                "B01A independent peer stock/receipt lots mismatch.");
            string[] peerBFence = ["C1Command", "BusinessCommand", "BusinessSource", "BusinessSourceLine",
                "LedgerEffect", "StockPool", "StockRight", "BQuota", "F03LotHold", "F03LotLoad",
                "F03LotIssue", "PhysicalStockBalance", "App03GoodsReceipt", "App03GoodsReceiptLine"];
            var peerBBeforeRead = await DevF01Evidence.Capture(run, peerBFence);
            var peerBDayTwo = await Read<App03BReadinessCatalog>(active, peerBUrl, token: active.PeerToken);
            var peerBDayTwoItem = peerBDayTwo.Pairs.Single(x => x.ReadinessId == peerBReady);
            Ensure(!peerBDayTwo.BWriteEnabled && peerBDayTwo.BusinessDate.Date == new DateTime(2026, 11, 24)
                && peerBDayTwoItem.Quantity == 5 && peerBDayTwoItem.Value == 50000
                && peerBDayTwoItem.PoolFree == 5 && peerBDayTwoItem.EligibleFree == 3
                && peerBDayTwoItem.Lots[0].FreeQuantity == 2 && peerBDayTwoItem.Lots[0].EligibleQuantity == 0
                && peerBDayTwoItem.Lots[1].EligibleQuantity == 3
                && peerBDayTwoItem.Reasons.SequenceEqual(["TRIP_NOT_SELECTED"]),
                "B01A expired physical lot must remain in pool but not FEFO eligibility.");
            await Expect(active, peerBUrl, HttpStatusCode.NotFound, token: active.ReceiverToken);
            Guid qaWarehouse = await nextDayPeer.QuerySingleAsync<Guid>("""
                SELECT Id FROM dbo.StockLocation WHERE TenantId='tenant-b' AND Code='F05-QA' AND Kind='QUARANTINE'
                """);
            await Expect(active, peerBApi + $"?warehouseId={qaWarehouse}", HttpStatusCode.NotFound, token: active.PeerToken);
            var peerBAfterRead = await DevF01Evidence.Capture(run, peerBFence);
            Ensure(peerBBeforeRead.SequenceEqual(peerBAfterRead), "B01A peer expiry/QA read changed rows.");
            await SaveReceiptCheckpoint("23-b01a-peer-expiry", new
            {
                peerTenant = "tenant-b", peerBReceipt, peerBPromotion, peerBDayOne, peerBDayTwo,
                peerBStock, peerBLots, qaWarehouse, qaReadStatus = 404, peerBBeforeRead, peerBAfterRead
            });

            var receiptCatalog = await Read<App03ReceiptCatalog>(active, receiptApi + "/catalog", token: active.ReceiverToken);
            Ensure(receiptCatalog.Pairs.Any(p => p.WarehouseId == warehouse.Id && p.SkuId == sku.Id),
                "Ready original warehouse/SKU pair missing.");
            Ensure(!receiptCatalog.Pairs.Any(p => p.WarehouseId == warehouseId || p.SkuId == expectedSku.Id),
                "Inactive catalog master was offered for receipt.");
            string[] receiptTables = ["PhysicalStockOpening", "F03LotOpening", "F03Lot", "PhysicalStockBalance", "StockPool",
                "StockRight", "BusinessSource", "BusinessSourceLine", "LedgerEffect", "App03GoodsReceipt", "App03GoodsReceiptLine",
                "ReceivableOpenItem", "SaleDelivery"];
            var beforeReceipt = await DevF01Evidence.Capture(run, receiptTables);
            var receipt = new App03ReceiptInput(Guid.NewGuid(), warehouse.Id, " gr-lifecycle-01 ", "Kiểm chứng nhập nhiều dòng", true,
                [new(sku.Id, "3", "RET-ORIGIN", "2026-11-30", "10000"),
                 new(sku.Id, "2", "GR-EARLY", "2026-11-29", "15000")]);
            var invalidReceipt = receipt with { CommandId = Guid.NewGuid(), SourceNumber = "GR-INVALID",
                Lines = [receipt.Lines![0], receipt.Lines[1]! with { Quantity = "0" }] };
            await Expect(active, receiptApi + "/post", HttpStatusCode.UnprocessableEntity, invalidReceipt, active.ReceiverToken);
            var afterInvalidReceipt = await DevF01Evidence.Capture(run, receiptTables);
            Ensure(beforeReceipt.SequenceEqual(afterInvalidReceipt), "Invalid second line left business effects.");
            await Expect(active, receiptApi + "/post", HttpStatusCode.Forbidden, receipt, active.FinanceToken);
            await Expect(active, receiptApi + "/post", HttpStatusCode.UnprocessableEntity,
                receipt with { CommandId = Guid.NewGuid(), WarehouseId = warehouseId }, active.ReceiverToken);
            await Expect(active, receiptApi + "/post", HttpStatusCode.UnprocessableEntity,
                receipt with { CommandId = Guid.NewGuid(), WarehouseId = warehouse.Id, Lines = [new(expectedSku.Id, "1", "GR-NOT-READY", "2026-11-30", "1000")] },
                active.ReceiverToken);
            var afterDeniedReceipt = await DevF01Evidence.Capture(run, receiptTables);
            Ensure(beforeReceipt.SequenceEqual(afterDeniedReceipt), "Unauthorized or unready receipt left business effects.");
            var appliedReceipt = await Read<App03ReceiptOutcome>(active, receiptApi + "/post", receipt);
            Ensure(appliedReceipt.Code == "APPLIED" && appliedReceipt.Id.HasValue && !appliedReceipt.Replayed, "Receipt was not applied.");
            var receiptHash = Convert.ToHexString(App03ReceiptPayload.Hash(Tenant, "c1-dev-sales", receipt));
            string receiptOutcomeUrl = receiptApi + $"/commands/{receipt.CommandId}?hash={receiptHash}";
            var receiptRecovered = await Read<App03ReceiptOutcome>(active, receiptOutcomeUrl);
            Ensure(receiptRecovered.Replayed && receiptRecovered.Id == appliedReceipt.Id, "Receipt lookup lost identity.");
            await Expect(active, receiptOutcomeUrl, HttpStatusCode.NotFound, token: active.ReceiverToken);
            await Expect(active, receiptApi + $"/{appliedReceipt.Id}", HttpStatusCode.NotFound, token: active.PeerToken);
            await Expect(active, receiptOutcomeUrl, HttpStatusCode.NotFound, token: active.PeerToken);
            await Expect(active, receiptApi + "/post", HttpStatusCode.Conflict, receipt with { Note = "Different payload" });
            await Expect(active, receiptApi + $"/commands/{receipt.CommandId}?hash={Convert.ToHexString(App03ReceiptPayload.Hash(Tenant, "c1-dev-sales", receipt with { Note = "Different payload" }))}",
                HttpStatusCode.Conflict);
            await Expect(active, receiptApi + "/post", HttpStatusCode.Conflict, receipt with { CommandId = Guid.NewGuid() }, active.ReceiverToken);
            var receiptReplay = await Read<App03ReceiptOutcome>(active, receiptApi + "/post", receipt);
            Ensure(receiptReplay.Replayed && receiptReplay.Id == appliedReceipt.Id, "Receipt replay did not return the original source.");
            var receiptDetail = await Read<App03ReceiptDetail>(active, receiptApi + $"/{appliedReceipt.Id}", token: active.ReceiverToken);
            Ensure(receiptDetail.Header.SourceNumber == "GR-LIFECYCLE-01" && receiptDetail.Header.Value == 60000
                && receiptDetail.Lines.Count == 2 && receiptDetail.Lines.All(l => l.CurrentQuantity == 5 && l.CurrentValue == 60000),
                "Receipt detail does not agree with expected inbound.");
            var receiptActual = await ReadBalances(db);
            Ensure(receiptActual == new DayBalance(3, 5, 60000, 64000, 3), "Receipt Q/V or unrelated AR/delivery differs.");
            Ensure(await db.QuerySingleAsync<decimal>("SELECT OnHandBaseQuantity FROM dbo.StockPool WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku",
                new { Tenant, Location = warehouse.Id, Sku = sku.Id }) == 5, "Receipt pool quantity differs.");
            Ensure(await db.QuerySingleAsync<int>("""
                SELECT COUNT(*) FROM dbo.LedgerEffect e JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                WHERE l.TenantId=@Tenant AND l.BusinessSourceId=@Source AND e.LedgerKind='PHYSICAL_STOCK'
                    AND e.EffectKey='RECEIPT-IN' AND e.StockLocationId=@Location AND e.QuantityDelta=l.BaseQuantity AND e.AmountDelta=l.Amount
                """, new { Tenant, Source = appliedReceipt.Id, Location = warehouse.Id }) == 2, "Receipt ledger line proof differs.");
            var afterReceipt = await DevF01Evidence.Capture(run, receiptTables);
            Ensure(beforeReceipt.Where(row => row.Tenant != Tenant).SequenceEqual(afterReceipt.Where(row => row.Tenant != Tenant)),
                "Receipt changed peer database effects.");
            Ensure(beforeReceipt.Where(row => row.Table is "PhysicalStockOpening" or "F03LotOpening" or "StockRight" or "ReceivableOpenItem" or "SaleDelivery")
                .SequenceEqual(afterReceipt.Where(row => row.Table is "PhysicalStockOpening" or "F03LotOpening" or "StockRight" or "ReceivableOpenItem" or "SaleDelivery")),
                "Receipt changed opening, rights, AR or delivery evidence.");
            await SaveReceiptCheckpoint("01-receipt", new
            {
                input = receipt, appliedReceipt, receiptRecovered, receiptReplay, receiptDetail,
                expected = new DayBalance(3, 5, 60000, 64000, 3), actual = receiptActual,
                beforeReceipt, afterInvalidReceipt, afterDeniedReceipt, afterReceipt
            });
            // A real transaction fault on line two, after line one has written its
            // source and ledger effect. The trigger is verifier-only in this nonce-owned DB.
            await run.Verify(Tenant, app03Session: true);
            string[] rollbackTables = [.. receiptTables, "BusinessCommand", "C2CommandScope"];
            var beforeFault = await DevF01Evidence.Capture(run, rollbackTables);
            DevF01Evidence.TableState[] afterFault;
            var faultReceipt = receipt with { CommandId = Guid.NewGuid(), SourceNumber = "GR-ROLLBACK",
                Lines = [new(sku.Id, "1", "GR-FAULT-FIRST", "2026-11-29", "12000"),
                         new(sku.Id, "1", "GR-FAULT-SECOND", "2026-11-29", "12000")] };
            await db.ExecuteAsync("""
                CREATE TRIGGER dbo.TR_App03GoodsReceipt_VerifierFault ON dbo.App03GoodsReceiptLine AFTER INSERT AS
                BEGIN
                    IF EXISTS(SELECT 1 FROM inserted WHERE LineNumber=2)
                        THROW 51291, 'GR verifier controlled second-line failure.', 1;
                END;
                """);
            try
            {
                await Expect(active, receiptApi + "/post", HttpStatusCode.InternalServerError, faultReceipt);
                afterFault = await DevF01Evidence.Capture(run, rollbackTables);
                Ensure(beforeFault.SequenceEqual(afterFault),
                    "Injected second-line fault did not roll back command/source/lot/effect/stock/pool.");
            }
            finally
            {
                await db.ExecuteAsync("DROP TRIGGER dbo.TR_App03GoodsReceipt_VerifierFault;");
            }
            var afterFaultRetry = await Read<App03ReceiptOutcome>(active, receiptApi + "/post", faultReceipt);
            Ensure(afterFaultRetry.Code == "APPLIED" && afterFaultRetry.Id.HasValue && !afterFaultRetry.Replayed,
                "The same command must apply once after the transaction was rolled back.");
            var faultReplay = await Read<App03ReceiptOutcome>(active, receiptApi + "/post", faultReceipt);
            Ensure(faultReplay.Replayed && faultReplay.Id == afterFaultRetry.Id, "Rollback retry duplicated the source.");
            await SaveReceiptCheckpoint("02-rollback", new
            {
                commandId = faultReceipt.CommandId, injectedSqlError = 51291,
                beforeFault, afterFault, afterFaultRetry, faultReplay
            });

            // Two independent HTTP submissions for the same existing lot and resource.
            var concurrentA = receipt with { CommandId = Guid.NewGuid(), SourceNumber = "GR-CONCURRENT-A",
                Lines = [new(sku.Id, "1", "GR-EARLY", "2026-11-29", "10000")] };
            var concurrentB = receipt with { CommandId = Guid.NewGuid(), SourceNumber = "GR-CONCURRENT-B",
                Lines = [new(sku.Id, "2", "GR-EARLY", "2026-11-29", "15000")] };
            var concurrentResults = await Task.WhenAll(
                Read<App03ReceiptOutcome>(active, receiptApi + "/post", concurrentA),
                Read<App03ReceiptOutcome>(active, receiptApi + "/post", concurrentB, active.ReceiverToken));
            Ensure(concurrentResults.All(o => o.Code == "APPLIED" && o.Id.HasValue && !o.Replayed)
                && concurrentResults[0].Id != concurrentResults[1].Id, "Concurrent receipt sources must be distinct.");
            var concurrentActual = await ReadBalances(db);
            Ensure(concurrentActual == new DayBalance(3, 10, 124000, 64000, 3), "Concurrent receipt Q/V lost update.");
            Ensure(await db.QuerySingleAsync<decimal>("""
                SELECT OnHandBaseQuantity FROM dbo.StockPool WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku
                """, new { Tenant, Location = warehouse.Id, Sku = sku.Id }) == 10, "Concurrent receipt pool lost update.");
            Ensure(await db.QuerySingleAsync<decimal>("""
                SELECT b.Quantity FROM dbo.App03LotReceiptBasis b JOIN dbo.F03Lot l ON l.TenantId=b.TenantId AND l.Id=b.LotId
                WHERE b.TenantId=@Tenant AND b.LocationId=@Location AND l.SkuId=@Sku AND l.Code='GR-EARLY'
                """, new { Tenant, Location = warehouse.Id, Sku = sku.Id }) == 5, "Concurrent lot basis lost or duplicated receipt facts.");
            var afterConcurrent = await DevF01Evidence.Capture(run, receiptTables);
            Ensure(afterReceipt.Where(row => row.Tenant != Tenant || row.Table is "PhysicalStockOpening" or "F03LotOpening" or "StockRight" or "ReceivableOpenItem" or "SaleDelivery")
                .SequenceEqual(afterConcurrent.Where(row => row.Tenant != Tenant || row.Table is "PhysicalStockOpening" or "F03LotOpening" or "StockRight" or "ReceivableOpenItem" or "SaleDelivery")),
                "Rollback retry or concurrent receipts changed peer or unrelated business facts.");
            await SaveReceiptCheckpoint("03-concurrent-receipt", new
            {
                commandIds = new[] { concurrentA.CommandId, concurrentB.CommandId }, concurrentResults,
                expected = new DayBalance(3, 10, 124000, 64000, 3), actual = concurrentActual, afterConcurrent
            });
            // Reserve and Load consume the newly received stock. Equal incremental
            // unit cost (12,400) makes the Q/V oracle independent of commit order.
            // Submit two independent HTTP requests per pair; no automatic retry.
            var inboundDraft = await Post(C2 + "/drafts", new C2DraftInput(Guid.NewGuid(), customer.Id, next.Id,
                await SelectShipTo(), [new(sku.Id, 2)]));
            Guid inboundOrder = inboundDraft.GetProperty("sourceId").GetGuid();
            await Post(C2 + "/confirm", new C2ConfirmInput(Guid.NewGuid(), inboundOrder));
            var inboundConfirmed = (await Read<C2OrderView[]>(active, C2 + "/orders")).Single(row => row.Id == inboundOrder);
            var reserveInput = new C2ReserveInput(Guid.NewGuid(), inboundOrder, inboundConfirmed.Lines.Single().LineId!.Value,
                warehouse.Id, 2, inboundConfirmed.ConfirmSourceId!.Value);
            var reserveReceipt = receipt with { CommandId = Guid.NewGuid(), SourceNumber = "GR-WITH-RESERVE",
                Lines = [new(sku.Id, "2", "GR-LATE", "2026-11-30", "12400")] };
            var reserveTask = Read<JsonElement>(active, C2 + "/reserve", reserveInput, active.ReceiverToken);
            var reserveReceiptTask = Read<App03ReceiptOutcome>(active, receiptApi + "/post", reserveReceipt);
            await Task.WhenAll(reserveTask, reserveReceiptTask);
            var reserveResult = await reserveTask;
            var reserveReceiptResult = await reserveReceiptTask;
            Ensure(reserveResult.GetProperty("status").GetString() == "APPLIED" &&
                reserveReceiptResult.Code == "APPLIED", "Receipt/Reserve did not both apply.");
            var inboundRight = (await Read<C3RightView[]>(active, C3 + $"/trips/{next.Id}/rights", token: active.ReceiverToken))
                .Single(r => r.OrderId == inboundOrder);
            var heldLots = (await db.QueryAsync<(string Code, decimal Quantity)>("""
                SELECT l.Code,h.Quantity FROM dbo.F03LotHold h JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                WHERE h.TenantId=@Tenant AND h.StockRightId=@Right
                """, new { Tenant, Right = inboundRight.Id })).ToArray();
            Ensure(heldLots.Length == 1 && heldLots[0] == ("GR-EARLY", 2m), "Reserve did not pick the newly received earliest lot.");
            var afterReserve = await ReadBalances(db);
            Ensure(afterReserve == new DayBalance(3, 12, 148800, 64000, 3), "Receipt/Reserve changed custody incorrectly.");
            var reservedPool = await db.QuerySingleAsync<(decimal OnHand, decimal Allocated)>("""
                SELECT OnHandBaseQuantity,AllocatedBaseQuantity FROM dbo.StockPool
                WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku
                """, new { Tenant, Location = warehouse.Id, Sku = sku.Id });
            Ensure(reservedPool == (12m, 2m), "Receipt/Reserve pool or allocation differs.");
            Ensure(inboundRight.Lots is { Count: 1 } && inboundRight.Lots[0].Code == "GR-EARLY"
                && inboundRight.Lots[0].Quantity == 2m && inboundRight.EligibleWarehouseHeld == 2m,
                "C3 rights wire projection differs from independent SQL.");
            await SaveReceiptCheckpoint("04-reserve", new
            {
                reserveInput, receiptCommandId = reserveReceipt.CommandId, reserveReceiptResult, reserveResult, inboundRight,
                heldLots = heldLots.Select(lot => new { lot.Code, lot.Quantity }).ToArray(),
                expected = new DayBalance(3, 12, 148800, 64000, 3), actual = afterReserve,
                pool = new { reservedPool.OnHand, reservedPool.Allocated }
            });

            var loadInput = new C3LoadInput(Guid.NewGuid(), next.Id, [new(inboundRight.Id, 2, 2)]);
            var loadReceipt = receipt with { CommandId = Guid.NewGuid(), SourceNumber = "GR-WITH-LOAD",
                Lines = [new(sku.Id, "1", "GR-LATE", "2026-11-30", "12400")] };
            // F221-06: prove both independent HTTP requests actually wait on
            // the shared transaction gate. The holder owns only that lock.
            // Release by rollback, then retain every original Q/V assertion.
            await run.Verify(Tenant, app03Session: true);
            const string receiptLoadGate = "APP03:GR:WRITE:tenant-a";
            Task<JsonElement>? loadTask = null;
            Task<App03ReceiptOutcome>? loadReceiptTask = null;
            int holderSpid;
            int[] waiterSpids = [];
            var started = new List<Task>();
            await using (var holderDb = new SqlConnection(run.Connection(Tenant)))
            await using (var observerDb = new SqlConnection(run.Connection(Tenant)))
            {
                await holderDb.OpenAsync(ct);
                await observerDb.OpenAsync(ct);
                await using var holder = (SqlTransaction)await holderDb.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
                holderSpid = await holderDb.ExecuteScalarAsync<int>(new CommandDefinition("SELECT @@SPID", transaction: holder, cancellationToken: ct));
                int acquired = await holderDb.ExecuteScalarAsync<int>(new CommandDefinition("""
                    DECLARE @result int;
                    EXEC @result=sys.sp_getapplock @Resource=@Key,@LockMode='Exclusive',
                        @LockOwner='Transaction',@LockTimeout=10000;
                    SELECT @result;
                    """, new { Key = receiptLoadGate }, holder, cancellationToken: ct));
                Ensure(acquired >= 0, "GR receipt/load verifier could not acquire shared gate.");
                try
                {
                    loadTask = Read<JsonElement>(active, C3 + "/load", loadInput, active.ReceiverToken);
                    started.Add(loadTask);
                    loadReceiptTask = Read<App03ReceiptOutcome>(active, receiptApi + "/post", loadReceipt);
                    started.Add(loadReceiptTask);
                    // Only read DMV samples; no business request or assertion retry.
                    // Keep the existing 3-second HTTP timeout unchanged.
                    var watch = Stopwatch.StartNew();
                    while (watch.Elapsed < TimeSpan.FromMilliseconds(1500))
                    {
                        waiterSpids = (await observerDb.QueryAsync<int>(new CommandDefinition("""
                            SELECT DISTINCT CONVERT(int,w.request_session_id)
                            FROM sys.dm_tran_locks w
                            JOIN sys.dm_tran_locks g ON g.resource_type=w.resource_type
                                AND g.resource_database_id=w.resource_database_id
                                AND g.resource_associated_entity_id=w.resource_associated_entity_id
                                AND g.resource_description=w.resource_description
                            WHERE g.request_session_id=@Owner AND w.request_session_id<>@Owner
                                AND w.resource_type=N'APPLICATION' AND w.resource_database_id=DB_ID()
                                AND CHARINDEX(@Key,w.resource_description)>0
                                AND w.request_owner_type=N'TRANSACTION' AND w.request_mode=N'X'
                                AND w.request_status=N'WAIT'
                                AND g.request_owner_type=N'TRANSACTION' AND g.request_mode=N'X'
                                AND g.request_status=N'GRANT'
                            ORDER BY CONVERT(int,w.request_session_id)
                            """, new { Owner = holderSpid, Key = receiptLoadGate }, commandTimeout: 2, cancellationToken: ct))).ToArray();
                        if (waiterSpids.Length == 2) break;
                        if (loadTask.IsCompleted || loadReceiptTask.IsCompleted) break;
                        await Task.Delay(50, ct);
                    }
                    Ensure(waiterSpids.Length == 2 && !loadTask.IsCompleted && !loadReceiptTask.IsCompleted,
                        "GR receipt/load must both wait on the exact shared transaction gate.");
                    await SaveReceiptCheckpoint("04a-load-gate", new
                    {
                        gate = receiptLoadGate, holderSpid, waiterSpids, mode = "Exclusive",
                        owner = "Transaction", state = "TWO_WAITERS", loadCommandId = loadInput.CommandId,
                        receiptCommandId = loadReceipt.CommandId, observationMs = watch.Elapsed.TotalMilliseconds
                    });
                }
                finally
                {
                    await holder.RollbackAsync(CancellationToken.None);
                    // Drain both started requests before scratch cleanup, even
                    // when the directed-wait assertion fails. Never resubmit.
                    try { await Task.WhenAll(started); }
                    catch { /* Original tasks are awaited below on the success path. */ }
                }
            }
            var loadResult = await loadTask!;
            var loadReceiptResult = await loadReceiptTask!;
            Ensure(loadResult.GetProperty("status").GetString() == "APPLIED" &&
                loadReceiptResult.Code == "APPLIED", "Receipt/Load did not both apply.");
            var loaded = (await db.QueryAsync<(string Code, decimal Quantity, decimal Cost)>("""
                SELECT l.Code,f.Quantity,m.CostAmount
                FROM dbo.F03LotLoad f
                JOIN dbo.F03Lot l ON l.TenantId=f.TenantId AND l.Id=f.LotId
                JOIN dbo.TripManifestLine t ON t.TenantId=f.TenantId AND t.Id=f.ManifestLineId
                JOIN dbo.PhysicalStockMovement m ON m.TenantId=t.TenantId AND m.TripManifestLineId=t.Id
                WHERE t.TenantId=@Tenant AND t.StockRightId=@Right
                """, new { Tenant, Right = inboundRight.Id })).ToArray();
            Ensure(loaded.Length == 1 && loaded[0] == ("GR-EARLY", 2m, 24800m), "Load lot or moving-average cost differs.");
            var afterLoad = await ReadBalances(db);
            Ensure(afterLoad == new DayBalance(3, 11, 136400, 64000, 3), "Receipt/Load changed warehouse Q/V or unrelated posting.");
            var loadedPool = await db.QuerySingleAsync<(decimal OnHand, decimal Allocated)>("""
                SELECT OnHandBaseQuantity,AllocatedBaseQuantity FROM dbo.StockPool
                WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku
                """, new { Tenant, Location = warehouse.Id, Sku = sku.Id });
            Ensure(loadedPool == (11m, 0m), "Receipt/Load pool lost or double-counted stock.");
            var vehicleStock = await db.QuerySingleAsync<(decimal Quantity, decimal Cost)>("""
                SELECT b.OnHandBaseQuantity,b.OnHandCostAmount FROM dbo.PhysicalStockBalance b
                JOIN dbo.Trip t ON t.TenantId=b.TenantId AND t.VehicleLocationId=b.StockLocationId
                WHERE b.TenantId=@Tenant AND t.Id=@Trip AND b.SkuId=@Sku
                """, new { Tenant, Trip = next.Id, Sku = sku.Id });
            Ensure(vehicleStock == (2m, 24800m), "Load did not transfer the exact received-stock carrying value to the vehicle.");
            var ownerReport = await Read<JsonElement>(active, "/api/synthetic/app03/owner-overview",
                token: active.FinanceCredentials!["OWNER"]);
            decimal OwnerValue(string metric, Guid id, Guid related)
            {
                var row = ownerReport.GetProperty("metrics").EnumerateArray()
                    .Where(m => m.GetProperty("metric").GetString() == metric)
                    .SelectMany(m => m.GetProperty("sources").EnumerateArray().ToArray())
                    .Single(s => s.GetProperty("id").GetGuid() == id && s.GetProperty("relatedId").GetGuid() == related);
                var value = row.GetProperty("value");
                return decimal.Parse(value.GetString()!, System.Globalization.CultureInfo.InvariantCulture);
            }
            var earlyLot = await db.QuerySingleAsync<Guid>("""
                SELECT Id FROM dbo.F03Lot WHERE TenantId=@Tenant AND SkuId=@Sku AND Code='GR-EARLY'
                """, new { Tenant, Sku = sku.Id });
            var nextVehicle = await db.QuerySingleAsync<Guid>("SELECT VehicleLocationId FROM dbo.Trip WHERE TenantId=@Tenant AND Id=@Trip",
                new { Tenant, Trip = next.Id });
            var ownerStock = new { quantity = OwnerValue("main-qty", warehouse.Id, sku.Id),
                value = OwnerValue("main-value", warehouse.Id, sku.Id),
                mainEarly = OwnerValue("main-lots", earlyLot, warehouse.Id),
                vehicleEarly = OwnerValue("vehicle-lots", earlyLot, nextVehicle) };
            Ensure(ownerStock.quantity == 11m && ownerStock.value == 136400m &&
                ownerStock.mainEarly == 3m && ownerStock.vehicleEarly == 2m, "Owner report lost or double-counted inbound lot facts.");
            var peerAfterLoad = await DevF01Evidence.Capture(run, receiptTables);
            Ensure(beforeReceipt.Where(row => row.Tenant != Tenant).SequenceEqual(peerAfterLoad.Where(row => row.Tenant != Tenant)),
                "Receipt/Reserve/Load changed peer effects.");
            await SaveReceiptCheckpoint("05-load-owner", new
            {
                loadInput, receiptCommandId = loadReceipt.CommandId, loadReceiptResult, loadResult,
                lockProof = new { gate = receiptLoadGate, holderSpid, waiterSpids, releasedBy = "ROLLBACK" },
                loaded = loaded.Select(lot => new { lot.Code, lot.Quantity, lot.Cost }).ToArray(),
                expected = new DayBalance(3, 11, 136400, 64000, 3), actual = afterLoad,
                pool = new { loadedPool.OnHand, loadedPool.Allocated },
                vehicleStock = new { vehicleStock.Quantity, vehicleStock.Cost }, ownerStock, peerAfterLoad
            });

            // Verify the 01B preparation rejects invalid, stale, foreign and unauthorized requests
            // before the browser makes the first valid preparation.
            var prepareInput = new App03PrepareReceipt(Guid.NewGuid(), warehouseId, expectedWarehouse.Version,
                expectedSku.Id, expectedSku.BaseUom, "0.5", true);
            string[] readinessTables = [.. receiptTables, "App03ReceiptReadiness", "F03Unit", "BQuota"];
            var beforeReadiness = await DevF01Evidence.Capture(run, readinessTables);
            await Expect(active, receiptApi + "/readiness", HttpStatusCode.Forbidden, prepareInput, active.FinanceToken);
            await Expect(active, receiptApi + "/readiness", HttpStatusCode.NotFound,
                prepareInput with { CommandId = Guid.NewGuid() }, active.PeerToken);
            await Expect(active, receiptApi + "/readiness", HttpStatusCode.BadRequest,
                prepareInput with { CommandId = Guid.NewGuid(), ConfirmedEmpty = false }, active.ReceiverToken);
            await Expect(active, receiptApi + "/readiness", HttpStatusCode.Conflict,
                prepareInput with { CommandId = Guid.NewGuid(), WarehouseVersion = initialWarehouse.Version }, active.ReceiverToken);
            await Expect(active, receiptApi + "/readiness", HttpStatusCode.NotFound,
                prepareInput with { CommandId = Guid.NewGuid(), WarehouseId = warehouse.Id }, active.ReceiverToken);
            var afterReadinessDenials = await DevF01Evidence.Capture(run, readinessTables);
            Ensure(beforeReadiness.SequenceEqual(afterReadinessDenials), "Denied readiness changed stock or commercial facts.");
            // Browser submits once through the real Vite/API/SQL path, drops only
            // the committed response, then recovers by payload hash after reload.
            var browserFolder = Directory.CreateDirectory(Path.Combine(root, "TestResults", "app03-2", run.Id, "goods-receipt-browser")).FullName;
            var browserStart = new ProcessStartInfo("node")
            {
                WorkingDirectory = Path.Combine(root, "web"), UseShellExecute = false, CreateNoWindow = true
            };
            foreach (string arg in new[] { "node_modules/@playwright/test/cli.js", "test", "--config", "playwright.app03-goods-receipt.config.ts" })
                browserStart.ArgumentList.Add(arg);
            browserStart.Environment["APP02C1_WEB_URL"] = active.WebUrl;
            browserStart.Environment["APP02C1_RUN_ID"] = run.Id;
            browserStart.Environment["APP03_RECEIVER_TOKEN"] = active.ReceiverToken;
            browserStart.Environment["APP03_EVIDENCE_DIR"] = browserFolder;
            using (var browser = Process.Start(browserStart) ?? throw new InvalidOperationException("Cannot start receipt browser verification."))
            {
                try
                {
                    await browser.WaitForExitAsync(ct);
                    Ensure(browser.ExitCode == 0, $"Receipt browser verification exited {browser.ExitCode}.");
                }
                finally
                {
                    if (!browser.HasExited)
                    {
                        browser.Kill(entireProcessTree: true);
                        await browser.WaitForExitAsync(CancellationToken.None);
                    }
                }
            }
            var browserProof = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(Path.Combine(browserFolder, "receipt-browser.json"), ct));
            var browserSource = browserProof.GetProperty("sourceId").GetGuid();
            Ensure(await db.QuerySingleAsync<int>("""
                SELECT COUNT(*) FROM dbo.BusinessSource s
                JOIN dbo.BusinessSourceLine l ON l.TenantId=s.TenantId AND l.BusinessSourceId=s.Id
                JOIN dbo.LedgerEffect e ON e.TenantId=l.TenantId AND e.BusinessSourceLineId=l.Id
                WHERE s.TenantId=@Tenant AND s.Id=@Source AND s.SourceNumber='GR-BROWSER-ACK' AND s.SourceKind='GOODS_RECEIPT'
                    AND e.EffectKey='RECEIPT-IN' AND e.QuantityDelta=1 AND e.AmountDelta=12400
                """, new { Tenant, Source = browserSource }) == 1, "Browser recovery did not prove exactly one source-bound effect.");
            var afterBrowser = await ReadBalances(db);
            Ensure(afterBrowser == new DayBalance(3, 12, 148800, 64000, 3), "Browser lost-ACK recovery duplicated or lost receipt Q/V.");
            await SaveReceiptCheckpoint("06-browser", new
            {
                browserProof, expected = new DayBalance(3, 12, 148800, 64000, 3), actual = afterBrowser
            });
            var readyBrowser = JsonSerializer.Deserialize<JsonElement>(
                await File.ReadAllTextAsync(Path.Combine(browserFolder, "receipt-readiness-browser.json"), ct));
            Guid readyId = readyBrowser.GetProperty("readyId").GetGuid();
            Guid firstSelfSource = readyBrowser.GetProperty("sourceId").GetGuid();
            var readyCommand = readyBrowser.GetProperty("original").Deserialize<App03PrepareReceipt>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Ensure(readyCommand.WarehouseId == warehouseId && readyCommand.SkuId == expectedSku.Id &&
                readyBrowser.GetProperty("preparePosts").GetInt32() == 2, "Browser readiness did not use the original catalog identities.");
            var readyScope = new { Tenant, Location = warehouseId, Sku = expectedSku.Id };
            const string readySql = """
                SELECT r.Id,r.ActorId,r.CommandId,o.SnapshotCode,o.BaseQuantity AS OpeningQuantity,o.CostAmount AS OpeningValue,
                    r.BaseStep,b.OnHandBaseQuantity AS Quantity,b.OnHandCostAmount AS Value,
                    w.IsActive AS WarehouseActive,k.IsActive AS SkuActive,
                    (SELECT COUNT(*) FROM dbo.StockPool WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku) AS Pools,
                    (SELECT COUNT(*) FROM dbo.StockRight WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku) AS Rights,
                    (SELECT COUNT(*) FROM dbo.F03Unit WHERE TenantId=@Tenant AND SkuId=@Sku) AS SaleUnits,
                    (SELECT COUNT(*) FROM dbo.C1Command c WHERE c.TenantId=r.TenantId AND c.ActorId=r.ActorId
                        AND c.CommandId=r.CommandId AND c.Kind='GR_RECEIVE_READY' AND c.Code='APPLIED' AND c.ResultId=r.Id) AS Commands,
                    (SELECT COUNT(*) FROM dbo.LedgerEffect WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku
                        AND LedgerKind='PHYSICAL_STOCK' AND EffectKey='RECEIPT-IN') AS Effects,
                    (SELECT COALESCE(SUM(x.Quantity),0) FROM dbo.App03LotReceiptBasis x JOIN dbo.F03Lot l ON l.TenantId=x.TenantId AND l.Id=x.LotId
                        WHERE x.TenantId=@Tenant AND x.LocationId=@Location AND l.SkuId=@Sku AND l.Code='GR-SELF-LOT') AS LotQuantity
                FROM dbo.App03ReceiptReadiness r
                JOIN dbo.PhysicalStockOpening o ON o.TenantId=r.TenantId AND o.StockLocationId=r.LocationId AND o.SkuId=r.SkuId
                JOIN dbo.PhysicalStockBalance b ON b.TenantId=r.TenantId AND b.StockLocationId=r.LocationId AND b.SkuId=r.SkuId
                JOIN dbo.Sku k ON k.TenantId=r.TenantId AND k.Id=r.SkuId
                JOIN dbo.StockLocation w ON w.TenantId=r.TenantId AND w.Id=r.LocationId
                WHERE r.TenantId=@Tenant AND r.LocationId=@Location AND r.SkuId=@Sku
                """;
            var firstReady = await db.QuerySingleAsync<ReceiveOnlyProof>(readySql, readyScope);
            Ensure(firstReady == new ReceiveOnlyProof(readyId, DevF05Evidence.Receiver, readyCommand.CommandId,
                "GR-READY:" + readyId.ToString("N"), 0, 0, 0.5m, 2.5m, 30000m, false, false, 0, 0, 0, 1, 1, 2.5m),
                "01B first receipt, opening, audit, or sale fence differs from independent expected values.");
            await Expect(active, receiptApi + "/readiness", HttpStatusCode.Conflict,
                readyCommand with { Step = "1" }, active.ReceiverToken);
            await Expect(active, receiptApi + "/readiness", HttpStatusCode.Conflict,
                readyCommand with { CommandId = Guid.NewGuid() }, active.ReceiverToken);
            await ExpectWarehouseRejected(active, HttpStatusCode.Conflict, "WAREHOUSE_READ_ONLY",
                warehouseEdit with { CommandId = Guid.NewGuid(), Version = expectedWarehouse.Version }, active.ReceiverToken);
            var afterPrepareReplay = await db.QuerySingleAsync<ReceiveOnlyProof>(readySql, readyScope);
            Ensure(afterPrepareReplay == firstReady, "Duplicate preparation or edit changed the original opening.");
            var selfReceipt = new App03ReceiptInput(Guid.NewGuid(), warehouseId, "GR-SELF-CATALOG-02", "", true,
                [new(expectedSku.Id, "1.5", "GR-SELF-LOT", "2026-11-30", "16000")]);
            await Expect(active, receiptApi + "/post", HttpStatusCode.UnprocessableEntity,
                selfReceipt with { CommandId = Guid.NewGuid(), SourceNumber = "GR-SELF-INVALID", Lines = [selfReceipt.Lines![0]! with { Quantity = "1.25" }] },
                active.ReceiverToken);
            var selfApplied = await Read<App03ReceiptOutcome>(active, receiptApi + "/post", selfReceipt, active.ReceiverToken);
            var selfReplay = await Read<App03ReceiptOutcome>(active, receiptApi + "/post", selfReceipt, active.ReceiverToken);
            Ensure(selfApplied.Code == "APPLIED" && selfApplied.Id.HasValue && !selfApplied.Replayed &&
                selfReplay.Replayed && selfReplay.Id == selfApplied.Id, "01B second receipt lost its source identity.");
            var secondReady = await db.QuerySingleAsync<ReceiveOnlyProof>(readySql, readyScope);
            Ensure(secondReady == (firstReady with { Quantity = 4m, Value = 54000m, Effects = 2, LotQuantity = 4m }),
                "Second receipt created a new opening, commercial rights, or incorrect Q/V/lot.");
            var salesAfterReadiness = await Read<C2Catalog>(active, C2 + "/catalog");
            Ensure(!salesAfterReadiness.Skus.Any(s => s.Id == expectedSku.Id) &&
                !salesAfterReadiness.Warehouses.Any(w => w.Id == warehouseId), "Receive-only masters leaked into Sales catalog.");
            using (var deniedSale = await Send(active, C2 + "/drafts",
                new C2DraftInput(Guid.NewGuid(), customer.Id, next.Id, await SelectShipTo(), [new(expectedSku.Id, 1)]), ct))
            {
                var result = await deniedSale.Content.ReadFromJsonAsync<BusinessCommandOutcome>(cancellationToken: ct);
                Ensure(deniedSale.StatusCode == HttpStatusCode.UnprocessableEntity && result?.ReasonCode == "C2_SKU_INVALID",
                    "Direct Sales draft did not reject receive-only SKU.");
            }
            await Expect(active, receiptApi + $"/{firstSelfSource}", HttpStatusCode.NotFound, token: active.PeerToken);
            var peerReady = await Read<App03ReceiptCatalog>(active, receiptApi + "/catalog", token: active.PeerToken);
            Ensure(!peerReady.Pairs.Any(p => p.SkuId == expectedSku.Id || p.WarehouseId == warehouseId), "Peer catalog leaked readiness.");
            Ensure(await ReadBalances(db) == afterBrowser, "Receive-only flow changed original day balances.");
            Ensure(await db.QuerySingleAsync<(decimal OnHand, decimal Allocated)>("""
                SELECT OnHandBaseQuantity,AllocatedBaseQuantity FROM dbo.StockPool
                WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku
                """, new { Tenant, Location = warehouse.Id, Sku = sku.Id }) == (12m, 0m),
                "Original browser receipt pool or receive-only effect differs.");
            var afterReadiness = await DevF01Evidence.Capture(run, readinessTables);
            Ensure(beforeReadiness.Where(row => row.Tenant != Tenant || row.Table is "StockRight" or "F03Unit" or "BQuota"
                    or "F03LotOpening" or "ReceivableOpenItem" or "SaleDelivery")
                .SequenceEqual(afterReadiness.Where(row => row.Tenant != Tenant || row.Table is "StockRight" or "F03Unit" or "BQuota"
                    or "F03LotOpening" or "ReceivableOpenItem" or "SaleDelivery")), "01B changed peer or allocation/sales facts.");
            await SaveReceiptCheckpoint("08-receive-only", new { readyBrowser, firstReady, secondReady, selfApplied, selfReplay,
                expected = new { quantity = 4m, value = 54000m, openings = 1, pools = 0, rights = 0 }, beforeReadiness, afterReadiness });
            // Use a genuine confirmed order with an unreserved line and a current
            // prepared trip. Target the receive-only warehouse, not an invalid
            // order/line/actor, so the rejection reaches the stock/lot fence.
            var fenceDraft = await Post(C2 + "/drafts", new C2DraftInput(Guid.NewGuid(), customer.Id, next.Id,
                await SelectShipTo(), [new(sku.Id, 1)]));
            Guid fenceOrder = fenceDraft.GetProperty("sourceId").GetGuid();
            await Post(C2 + "/confirm", new C2ConfirmInput(Guid.NewGuid(), fenceOrder));
            var fenceConfirmed = (await Read<C2OrderView[]>(active, C2 + "/orders")).Single(row => row.Id == fenceOrder);
            var reserveDenied = new C2ReserveInput(Guid.NewGuid(), fenceOrder, fenceConfirmed.Lines.Single().LineId!.Value,
                warehouseId, 1, fenceConfirmed.ConfirmSourceId!.Value);
            Guid fieldSku = salesAfterReadiness.Skus.Single(s => s.Label.StartsWith("Z-FIELD-EA ·", StringComparison.Ordinal)).Id;
            const string quotaPath = "/api/synthetic/app02d1/quota";
            string quotaId = Guid.NewGuid().ToString("N");
            string quotaWarehouseId = Guid.NewGuid().ToString("N");
            var quotaDenied = new GrantBQuotaCommand("warehouse", quotaId, quotaId, next.Id, warehouseId, expectedSku.Id, 1);
            var quotaWarehouseDenied = new GrantBQuotaCommand("warehouse", quotaWarehouseId, quotaWarehouseId,
                next.Id, warehouseId, fieldSku, 1);
            string[] fenceTables = [.. readinessTables, "AReservation", "F03LotHold"];
            var beforeFence = await DevF01Evidence.Capture(run, fenceTables);
            async Task<BusinessCommandOutcome> RequireFence(string path, object input, string reason)
            {
                using var response = await Send(active, path, input, ct, active.ReceiverToken);
                var outcome = await response.Content.ReadFromJsonAsync<BusinessCommandOutcome>(cancellationToken: ct);
                Ensure(response.StatusCode == HttpStatusCode.UnprocessableEntity && outcome?.ReasonCode == reason,
                    $"Expected stock eligibility rejection {reason}, got {(int)response.StatusCode}/{outcome?.ReasonCode}.");
                return outcome!;
            }
            var deniedReserveOutcome = await RequireFence(C2 + "/reserve", reserveDenied, "F03_LOT_STOCK_INSUFFICIENT");
            var deniedQuotaOutcome = await RequireFence(quotaPath, quotaDenied, "APP03_B_SKU_OR_QUANTITY_UNSUPPORTED");
            var deniedQuotaWarehouseOutcome = await RequireFence(quotaPath, quotaWarehouseDenied, "STOCK_LOCATION_OR_SKU_NOT_ELIGIBLE");
            var afterFence = await DevF01Evidence.Capture(run, fenceTables);
            Ensure(beforeFence.SequenceEqual(afterFence), "Direct Reserve/Quota denial changed stock, rights, source or peer facts.");
            Ensure(await db.QuerySingleAsync<ReceiveOnlyProof>(readySql, readyScope) == secondReady,
                "Direct allocation commands changed the receive-only opening or custody.");
            await SaveReceiptCheckpoint("10-receive-only-allocation-fence", new
            {
                reserveDenied, deniedReserveOutcome, quotaDenied, deniedQuotaOutcome, quotaWarehouseDenied,
                deniedQuotaWarehouseOutcome, beforeFence, afterFence
            });
            // Separate pair: keep the original GR-07 receive-only witness unchanged.
            const string salesReadyApi = receiptApi + "/sales-readiness";
            var srSku = (await Read<C1Outcome>(active, SkuCatalog + "/create",
                new App03SkuCreate(Guid.NewGuid(), "SR-LIFECYCLE-SKU", "Hàng chuẩn bị A", "EA"))).Id!.Value;
            var srWarehouse = (await Read<C1Outcome>(active, warehouseSave,
                new App03WarehouseSave(Guid.NewGuid(), null, null, "SR-LIFECYCLE-WH"), active.ReceiverToken)).Id!.Value;
            var srMaster = (await Read<App03Warehouse[]>(active, WarehouseCatalog, token: active.ReceiverToken)).Single(w => w.Id == srWarehouse);
            var srReadiness = (await Read<C1Outcome>(active, receiptApi + "/readiness",
                new App03PrepareReceipt(Guid.NewGuid(), srWarehouse, srMaster.Version, srSku, "EA", "0.5", true),
                active.ReceiverToken)).Id!.Value;
            var srCommand = new App03PromoteSalesStock(Guid.NewGuid(), srReadiness, srWarehouse, srSku,
                srMaster.Version, "4", "54000", true);
            await Expect(active, salesReadyApi, HttpStatusCode.Forbidden, srCommand, active.FinanceToken);
            await Expect(active, salesReadyApi, HttpStatusCode.NotFound, srCommand, active.PeerToken);
            await Expect(active, salesReadyApi, HttpStatusCode.Conflict, srCommand with { CommandId = Guid.NewGuid() }, active.ReceiverToken);
            var srReceipt = new App03ReceiptInput(Guid.NewGuid(), srWarehouse, "SR-RECEIPT-01", "", true,
                [new(srSku, "2.5", "SR-LOT", "2026-11-30", "12000")]);
            var srFirst = await Read<App03ReceiptOutcome>(active, receiptApi + "/post", srReceipt, active.ReceiverToken);
            Ensure(srFirst.Code == "APPLIED", "SR first receipt failed.");
            var srSecond = await Read<App03ReceiptOutcome>(active, receiptApi + "/post", srReceipt with
            {
                CommandId = Guid.NewGuid(), SourceNumber = "SR-RECEIPT-02",
                Lines = [new(srSku, "1.5", "SR-LATER-LOT", "2026-12-10", "16000")]
            }, active.ReceiverToken);
            Ensure(srSecond.Code == "APPLIED", "SR second receipt failed.");
            var srPrecheck = (await Read<App03SalesReadinessCatalog>(active, salesReadyApi, token: active.ReceiverToken))
                .Pairs.Single(p => p.ReadinessId == srReadiness);
            Ensure(srPrecheck.Status == "PRECHECK_PASSED" && srPrecheck.Quantity == 4m && srPrecheck.Value == 54000m,
                "SR precheck mismatch.");
            var srPeer = await Read<App03SalesReadinessCatalog>(active, salesReadyApi, token: active.PeerToken);
            Ensure(!srPeer.Pairs.Any(p => p.ReadinessId == srReadiness), "SR peer catalog leak.");
            string[] srTables = [.. fenceTables, "App03SalesStockReady", "Sku", "StockLocation", "C2CommercialPolicy", "F04PricePlan", "F04PlanQuote"];
            var srBefore = await DevF01Evidence.Capture(run, srTables);
            const string bReadinessApi = C3 + "/b-readiness";
            string bReadOnlyUrl = bReadinessApi + $"?warehouseId={srWarehouse}";
            var bReceiveOnly = await Read<App03BReadinessCatalog>(active, bReadOnlyUrl, token: active.ReceiverToken);
            var bReceiveItem = bReceiveOnly.Pairs.Single(x => x.ReadinessId == srReadiness);
            Ensure(!bReceiveOnly.BWriteEnabled && bReceiveOnly.TripState == "TRIP_NOT_SELECTED"
                && bReceiveItem.Status == "BLOCKED" && bReceiveItem.Reasons.Contains("COMMITTED_PAIR_REQUIRED")
                && bReceiveItem.Quantity == 4 && bReceiveItem.Value == 54000
                && bReceiveItem.PoolQuantity is null && bReceiveItem.EligibleFree is null,
                "B01A receive-only stock must not admit B or invent pool/lot availability.");
            await Expect(active, bReadOnlyUrl, HttpStatusCode.Forbidden, token: active.FinanceToken);
            await Expect(active, bReadOnlyUrl, HttpStatusCode.NotFound, token: active.PeerToken);
            await Expect(active, bReadinessApi + $"?warehouseId={Guid.Empty}", HttpStatusCode.NotFound, token: active.ReceiverToken);
            var bReceiveAfter = await DevF01Evidence.Capture(run, srTables);
            Ensure(srBefore.SequenceEqual(bReceiveAfter), "B01A precheck or denied read changed domain rows.");
            await Expect(active, salesReadyApi, HttpStatusCode.Conflict,
                srCommand with { CommandId = Guid.NewGuid(), ExpectedQuantity = "3" }, active.ReceiverToken);
            await Expect(active, salesReadyApi, HttpStatusCode.Conflict,
                srCommand with { CommandId = Guid.NewGuid(), WarehouseVersion = "0000000000000000" }, active.ReceiverToken);
            var srAfterStale = await DevF01Evidence.Capture(run, srTables);
            Ensure(srBefore.SequenceEqual(srAfterStale), "SR stale request changed domain rows.");
            // Failure after unit/pool insert: SQL rolls back command, transition, flags and counters.
            await db.ExecuteAsync("""
                CREATE TRIGGER dbo.TR_SalesReady_VerifierFault ON dbo.StockPool AFTER INSERT AS
                BEGIN
                    IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Sku k ON k.TenantId=i.TenantId AND k.Id=i.SkuId
                        WHERE k.Code='SR-LIFECYCLE-SKU') THROW 51296, 'SR controlled rollback.', 1;
                END;
                """);
            try
            {
                await Expect(active, salesReadyApi, HttpStatusCode.InternalServerError, srCommand, active.ReceiverToken);
                var srAfterFault = await DevF01Evidence.Capture(run, [.. srTables, "C1Command"]);
                // Compare all domain rows and independently ensure no command from the failed transaction survived.
                Ensure(srBefore.SequenceEqual(srAfterFault.Where(x => x.Table != "C1Command")),
                    "SR injected rollback left domain effects.");
                Ensure(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.C1Command WHERE TenantId=@Tenant AND CommandId=@CommandId",
                    new { Tenant, srCommand.CommandId }) == 0, "SR injected rollback retained command.");
            }
            finally { await db.ExecuteAsync("DROP TRIGGER dbo.TR_SalesReady_VerifierFault;"); }

            // Competing actor uses identical resource with a different ID; one promotion wins.
            var srOther = srCommand with { CommandId = Guid.NewGuid() };
            async Task<C1Outcome> SubmitPromotion(App03PromoteSalesStock cmd, string token)
            {
                using var response = await Send(active, salesReadyApi, cmd, ct, token);
                var outcome = await response.Content.ReadFromJsonAsync<C1Outcome>(cancellationToken: ct);
                Ensure(outcome is not null && (int)response.StatusCode == outcome.HttpStatus, "SR inconsistent outcome.");
                return outcome!;
            }
            var srConcurrent = await Task.WhenAll(SubmitPromotion(srCommand, active.ReceiverToken),
                SubmitPromotion(srOther, active.SourceToken));
            Ensure(srConcurrent.Count(x => x.Code == "APPLIED" && x.Id.HasValue && !x.Replayed) == 1 &&
                srConcurrent.Count(x => x.Code == "SALES_READY_ALREADY_APPLIED") == 1, "SR competing promotions did not serialize.");
            var srWinner = srConcurrent[0].Code == "APPLIED" ? srCommand : srOther;
            var srWinnerToken = srConcurrent[0].Code == "APPLIED" ? active.ReceiverToken : active.SourceToken;
            var srApplied = srConcurrent.Single(x => x.Code == "APPLIED");
            var srReplay = await Read<C1Outcome>(active, salesReadyApi, srWinner, srWinnerToken);
            Ensure(srReplay.Replayed && srReplay.Id == srApplied.Id, "SR same payload replay lost transition identity.");
            await Expect(active, salesReadyApi, HttpStatusCode.Conflict, srWinner with { ExpectedValue = "54001" }, srWinnerToken);
            var srScope = new { Tenant, Location = srWarehouse, Sku = srSku, Id = srApplied.Id };
            const string srSql = """
                SELECT b.OnHandBaseQuantity AS Quantity,b.OnHandCostAmount AS Value,p.OnHandBaseQuantity AS Pool,
                    p.AllocatedBaseQuantity AS Allocated, o.BaseQuantity AS OpeningQuantity,o.CostAmount AS OpeningValue,
                    k.IsActive AS SkuActive,w.IsActive AS WarehouseActive,u.Factor,u.Step,
                    sr.Quantity AS InitialQuantity,sr.CostAmount AS InitialValue,
                    (SELECT COUNT(*) FROM dbo.StockRight WHERE TenantId=@Tenant AND SkuId=@Sku) AS Rights,
                    (SELECT COUNT(*) FROM dbo.F03LotOpening o2 JOIN dbo.F03Lot l
                        ON l.TenantId=o2.TenantId AND l.Id=o2.LotId WHERE l.TenantId=@Tenant AND l.SkuId=@Sku) AS FakeLotOpenings
                FROM dbo.App03SalesStockReady sr
                JOIN dbo.PhysicalStockBalance b ON b.TenantId=sr.TenantId AND b.StockLocationId=sr.LocationId AND b.SkuId=sr.SkuId
                JOIN dbo.PhysicalStockOpening o ON o.TenantId=sr.TenantId AND o.StockLocationId=sr.LocationId AND o.SkuId=sr.SkuId
                JOIN dbo.StockPool p ON p.TenantId=sr.TenantId AND p.StockLocationId=sr.LocationId AND p.SkuId=sr.SkuId
                JOIN dbo.Sku k ON k.TenantId=sr.TenantId AND k.Id=sr.SkuId
                JOIN dbo.StockLocation w ON w.TenantId=sr.TenantId AND w.Id=sr.LocationId
                JOIN dbo.F03Unit u ON u.TenantId=sr.TenantId AND u.SkuId=sr.SkuId
                WHERE sr.TenantId=@Tenant AND sr.Id=@Id AND sr.LocationId=@Location AND sr.SkuId=@Sku
                """;
            var srStock = await db.QuerySingleAsync<SalesStockProof>(srSql, srScope);
            Ensure(srStock == new SalesStockProof(4, 54000, 4, 0, 0, 0, true, true, 1, 0.5m, 4, 54000, 0, 0),
                "SR atomic transition changed custody or allocated rights.");
            var srAfter = await DevF01Evidence.Capture(run, srTables);
            Ensure(srBefore.Where(x => x.Tenant != Tenant || x.Table is not ("Sku" or "StockLocation" or "F03Unit" or "StockPool" or "App03SalesStockReady"))
                .SequenceEqual(srAfter.Where(x => x.Tenant != Tenant || x.Table is not ("Sku" or "StockLocation" or "F03Unit" or "StockPool" or "App03SalesStockReady"))),
                "SR promotion changed original source, ledger, peer or commercial rows.");
            var srMore = await Read<App03ReceiptOutcome>(active, receiptApi + "/post", srReceipt with
            {
                CommandId = Guid.NewGuid(), SourceNumber = "SR-RECEIPT-03",
                Lines = [new(srSku, "1", "SR-LOT", "2026-11-30", "16000")]
            }, active.ReceiverToken);
            Ensure(srMore.Code == "APPLIED", "SR promoted pair stopped receiving.");
            var srFinal = await db.QuerySingleAsync<SalesStockProof>(srSql, srScope);
            Ensure(srFinal == (srStock with { Quantity = 5m, Value = 70000m, Pool = 5m }), "SR post-promotion Q/V/pool mismatch.");
            var srCatalog = await Read<C2Catalog>(active, C2 + "/catalog");
            Ensure(srCatalog.Skus.Any(x => x.Id == srSku) && srCatalog.Warehouses.Any(x => x.Id == srWarehouse),
                "SR active catalog was not exposed to Sales A.");
            var srDraft = await Post(C2 + "/drafts", new C2DraftInput(Guid.NewGuid(), customer.Id, next.Id,
                await SelectShipTo(), [new(srSku, 1)]));
            Guid srOrder = srDraft.GetProperty("sourceId").GetGuid();
            using (var srConfirm = await Send(active, C2 + "/confirm", new C2ConfirmInput(Guid.NewGuid(), srOrder), ct))
            {
                var outcome = await srConfirm.Content.ReadFromJsonAsync<BusinessCommandOutcome>(cancellationToken: ct);
                Ensure(srConfirm.StatusCode == HttpStatusCode.UnprocessableEntity && outcome?.ReasonCode == "C2_POLICY_REQUIRED",
                    "SR missing commercial policy did not deny Confirm.");
            }
            string srQuotaId = Guid.NewGuid().ToString("N");
            var srQuota = await RequireFence(quotaPath, new GrantBQuotaCommand("warehouse", srQuotaId, srQuotaId,
                next.Id, srWarehouse, srSku, 1), "APP03_B_SKU_OR_QUANTITY_UNSUPPORTED");
            Ensure(srQuota.SourceId is null && await db.QuerySingleAsync<SalesStockProof>(srSql, srScope) == srFinal,
                "SR negative B quota changed custody or rights.");
            await SaveReceiptCheckpoint("11-sales-readiness", new { srPrecheck, srCommand, srOther, srConcurrent,
                srReplay, srStock, srFinal, srMore, srOrder, srQuota, srBefore, srAfter, bReceiveOnly, bReceiveAfter });

            // Drive the existing C2/F04 contract through the 01B public write path, not a SQL price fixture.
            await run.Verify(Tenant, app03Session: true);
            Guid srCustomer = (await Read<C1Outcome>(active, customerSave,
                new C1CustomerInput(Guid.NewGuid(), null, null, "SR-FIXTURE", "Kiểm chứng riêng A"))).Id!.Value;
            const string commercialApi = "/api/synthetic/app03/commercial-a";
            string commercialChecker = active.CommercialCheckerToken ?? throw new InvalidOperationException("Missing checker credential.");
            string peerCommercialChecker = active.PeerCommercialCheckerToken ?? throw new InvalidOperationException("Missing peer checker credential.");
            var commercialCatalog = await Read<App03CommercialCatalog>(active, commercialApi);
            Ensure(commercialCatalog.Customers.Single(x => x.Id == srCustomer).Version == 0 &&
                commercialCatalog.Skus.Any(x => x.Id == srSku), "Commercial catalog excludes eligible new masters.");
            var commercialFrom = new DateTimeOffset(commercialCatalog.AsOf, TimeSpan.Zero);
            var commercialInput = new App03CommercialProposalInput(Guid.NewGuid(), srCustomer, 0,
                commercialFrom, commercialFrom.AddDays(7), "EXCLUSIVE", "0", 7, "100000", [new(srSku, "20000", "0")], true);
            string[] commercialTables = ["C2CommercialPolicy", "F04PricePlan", "F04PlanQuote", "PhysicalStockBalance",
                "StockPool", "StockRight", "LedgerEffect", "ReceivableOpenItem", "SaleDelivery"];
            var commercialBefore = await DevF01Evidence.Capture(run, commercialTables);
            await Expect(active, commercialApi + "/propose", HttpStatusCode.BadRequest,
                commercialInput with { CommandId = Guid.NewGuid(), TermsDays = null });
            await Expect(active, commercialApi + "/propose", HttpStatusCode.Forbidden, commercialInput, commercialChecker);
            var commercialProposed = await Read<C1Outcome>(active, commercialApi + "/propose", commercialInput);
            var commercialReplay = await Read<C1Outcome>(active, commercialApi + "/propose", commercialInput);
            Ensure(commercialProposed.Code == "APPLIED" && commercialProposed.Id.HasValue &&
                commercialReplay.Id == commercialProposed.Id && commercialReplay.Replayed, "Commercial proposal replay failed.");
            await Expect(active, commercialApi + "/propose", HttpStatusCode.Conflict,
                commercialInput with { TermsDays = 8 });
            var commercialCheckerCatalog = await Read<App03CommercialCatalog>(active, commercialApi, token: commercialChecker);
            var commercialView = commercialCheckerCatalog.Proposals.Single(p => p.Id == commercialProposed.Id);
            Ensure(commercialView.PlanId is null && commercialView.Input.Quotes.SequenceEqual(commercialInput.Quotes!) &&
                commercialView.Input.CustomerId == srCustomer && commercialView.Input.TermsDays == 7,
                "Pending proposal is not the original commercial input.");
            var commercialPending = await DevF01Evidence.Capture(run, commercialTables);
            Ensure(commercialBefore.SequenceEqual(commercialPending), "Pending commercial proposal changed price or posting facts.");
            var commercialApproval = new App03CommercialApproveInput(Guid.NewGuid(), commercialView.Id, commercialView.Hash, true);
            await Expect(active, commercialApi + "/approve", HttpStatusCode.Forbidden, commercialApproval);
            await Expect(active, commercialApi + "/approve", HttpStatusCode.NotFound, commercialApproval, peerCommercialChecker);
            await Expect(active, commercialApi + "/approve", HttpStatusCode.Conflict,
                commercialApproval with { CommandId = Guid.NewGuid(), ProposalHash = new string('0', 64) }, commercialChecker);
            var commercialApproved = await Read<C1Outcome>(active, commercialApi + "/approve", commercialApproval, commercialChecker);
            var commercialApproveReplay = await Read<C1Outcome>(active, commercialApi + "/approve", commercialApproval, commercialChecker);
            Ensure(commercialApproved.Code == "APPLIED" && commercialApproved.Id.HasValue &&
                commercialApproveReplay.Replayed && commercialApproveReplay.Id == commercialApproved.Id,
                "Commercial approval was not durable/idempotent.");
            Guid srPlan = commercialApproved.Id!.Value;
            Guid srPolicy = await db.QuerySingleAsync<Guid>("""
                SELECT q.Id FROM dbo.F04PlanQuote pq JOIN dbo.C2CommercialPolicy q
                    ON q.TenantId=pq.TenantId AND q.Id=pq.PolicyId
                JOIN dbo.F04PricePlan p ON p.TenantId=pq.TenantId AND p.Id=pq.PlanId
                WHERE p.TenantId=@Tenant AND p.Id=@Plan AND p.CustomerId=@Customer AND p.Version=1
                    AND p.TaxMode='EXCLUSIVE' AND p.OrderDiscount=0 AND p.Maker<>p.Checker
                    AND q.CustomerId=@Customer AND q.SkuId=@Sku AND q.Decision='APPROVED'
                    AND q.Version=1 AND q.UnitPrice=20000 AND q.DiscountPerUnit=0 AND q.TaxRate=0
                    AND q.TermsDays=7 AND q.CreditCap=100000 AND q.SellerTimeZone='Asia/Ho_Chi_Minh'
                    AND q.Maker=p.Maker AND q.Checker=p.Checker
                """, new { Tenant, Plan = srPlan, Customer = srCustomer, Sku = srSku });
            var commercialAfter = await DevF01Evidence.Capture(run, commercialTables);
            Ensure(commercialBefore.Where(x => x.Tenant != Tenant || x.Table is not ("C2CommercialPolicy" or "F04PricePlan" or "F04PlanQuote"))
                .SequenceEqual(commercialAfter.Where(x => x.Tenant != Tenant || x.Table is not ("C2CommercialPolicy" or "F04PricePlan" or "F04PlanQuote"))),
                "Commercial approval changed stock, posting, or peer facts.");
            await SaveReceiptCheckpoint("16-commercial-a", new { commercialInput, commercialProposed, commercialView,
                commercialApproved, commercialApproveReplay, srPlan, srPolicy, commercialBefore, commercialPending, commercialAfter });
            var srSelection = await Read<C1Outcome>(active, C1 + "/ship-to-selections",
                new C1SelectionInput(Guid.NewGuid(), srCustomer, null, null, null, registered.Address));
            var srApprovedDraft = await Post(C2 + "/drafts", new C2DraftInput(Guid.NewGuid(), srCustomer, next.Id,
                srSelection.Id!.Value, [new(srSku, 1)]));
            Guid srApprovedOrder = srApprovedDraft.GetProperty("sourceId").GetGuid();
            await Post(C2 + "/confirm", new C2ConfirmInput(Guid.NewGuid(), srApprovedOrder));
            var srApproved = (await Read<C2OrderView[]>(active, C2 + "/orders")).Single(x => x.Id == srApprovedOrder);
            var srReserve = new C2ReserveInput(Guid.NewGuid(), srApprovedOrder, srApproved.Lines.Single().LineId!.Value,
                srWarehouse, 1, srApproved.ConfirmSourceId!.Value);
            var srReserveOutcome = await Read<BusinessCommandOutcome>(active, C2 + "/reserve", srReserve, active.ReceiverToken);
            Ensure(srReserveOutcome.SourceId.HasValue, "SR approved A Reserve did not allocate.");
            var srRight = (await Read<C3RightView[]>(active, C3 + $"/trips/{next.Id}/rights", token: active.ReceiverToken))
                .Single(x => x.OrderId == srApprovedOrder);
            var srInboundLots = (await db.QueryAsync<SalesLotProof>("""
                SELECT l.Code,l.ExpiresOn,b.Quantity FROM dbo.App03LotReceiptBasis b
                JOIN dbo.F03Lot l ON l.TenantId=b.TenantId AND l.Id=b.LotId
                WHERE b.TenantId=@Tenant AND b.LocationId=@Location AND l.SkuId=@Sku
                ORDER BY l.ExpiresOn,l.Code
                """, srScope)).ToArray();
            var srHeldLots = (await db.QueryAsync<SalesLotProof>("""
                SELECT l.Code,l.ExpiresOn,h.Quantity FROM dbo.F03LotHold h
                JOIN dbo.F03Lot l ON l.TenantId=h.TenantId AND l.Id=h.LotId
                WHERE h.TenantId=@Tenant AND h.StockRightId=@Right AND l.SkuId=@Sku
                ORDER BY l.ExpiresOn,l.Code
                """, new { Tenant, Right = srRight.Id, Sku = srSku })).ToArray();
            Ensure(srInboundLots.SequenceEqual(new[] { new SalesLotProof("SR-LOT", new DateTime(2026, 11, 30), 3.5m),
                    new SalesLotProof("SR-LATER-LOT", new DateTime(2026, 12, 10), 1.5m) }) &&
                srHeldLots.SequenceEqual(new[] { new SalesLotProof("SR-LOT", new DateTime(2026, 11, 30), 1m) }),
                "SR FEFO did not choose the earlier eligible lot over the later lot.");
            var srReserved = await db.QuerySingleAsync<SalesStockProof>(srSql, srScope);
            Ensure(srReserved == (srFinal with { Allocated = 1, Rights = 1 }), "SR Reserve changed physical custody or wrong pool.");
            var srLoadDenied = await RequireFence(C3 + "/load", new C3LoadInput(Guid.NewGuid(), next.Id,
                [new(srRight.Id, 1, 1)]), "PHYSICAL_OPENING_REQUIRED");
            Ensure(srLoadDenied.SourceId is null && await db.QuerySingleAsync<SalesStockProof>(srSql, srScope) == srReserved,
                "SR missing vehicle opening did not fence Load.");
            await SaveReceiptCheckpoint("13-sales-readiness-eligible-A", new { srCustomer, srPolicy, srPlan,
                srApprovedOrder, srReserveOutcome, srRight, srInboundLots, srHeldLots, srReserved, srLoadDenied });

            // Two additional isolated pairs: true lost ACK through UI, and simultaneous
            // receipt/promotion without assuming which HTTP request commits first.
            async Task<(App03PromoteSalesStock Command, App03ReceiptInput Receipt)> NewSalesPair(string suffix)
            {
                var id = (await Read<C1Outcome>(active, SkuCatalog + "/create",
                    new App03SkuCreate(Guid.NewGuid(), "SR-" + suffix + "-SKU", "Kiểm chứng " + suffix, "EA"))).Id!.Value;
                var location = (await Read<C1Outcome>(active, warehouseSave,
                    new App03WarehouseSave(Guid.NewGuid(), null, null, "SR-" + suffix + "-WH"), active.ReceiverToken)).Id!.Value;
                var version = (await Read<App03Warehouse[]>(active, WarehouseCatalog, token: active.ReceiverToken))
                    .Single(x => x.Id == location).Version;
                var ready = (await Read<C1Outcome>(active, receiptApi + "/readiness",
                    new App03PrepareReceipt(Guid.NewGuid(), location, version, id, "EA", "1", true), active.ReceiverToken)).Id!.Value;
                var inbound = new App03ReceiptInput(Guid.NewGuid(), location, "SR-" + suffix + "-IN", "", true,
                    [new(id, "2", "SR-" + suffix + "-LOT", "2026-11-30", "10000")]);
                var posted = await Read<App03ReceiptOutcome>(active, receiptApi + "/post", inbound, active.ReceiverToken);
                Ensure(posted.Code == "APPLIED", "SR fixture inbound failed.");
                return (new App03PromoteSalesStock(Guid.NewGuid(), ready, location, id, version, "2", "20000", true), inbound);
            }
            var srBrowserPair = await NewSalesPair("BROWSER");
            var srBrowserFolder = Directory.CreateDirectory(Path.Combine(root, "TestResults", "app03-2", run.Id, "sales-readiness-browser")).FullName;
            var srBrowserStart = new ProcessStartInfo("node")
            {
                WorkingDirectory = Path.Combine(root, "web"), UseShellExecute = false, CreateNoWindow = true
            };
            foreach (string arg in new[] { "node_modules/@playwright/test/cli.js", "test", "--config", "playwright.app03-sales-readiness.config.ts" })
                srBrowserStart.ArgumentList.Add(arg);
            srBrowserStart.Environment["APP02C1_WEB_URL"] = active.WebUrl;
            srBrowserStart.Environment["APP02C1_RUN_ID"] = run.Id;
            srBrowserStart.Environment["APP03_RECEIVER_TOKEN"] = active.ReceiverToken;
            srBrowserStart.Environment["APP03_EVIDENCE_DIR"] = srBrowserFolder;
            srBrowserStart.Environment["APP03_SR_READINESS_ID"] = srBrowserPair.Command.ReadinessId.ToString("D");
            srBrowserStart.Environment["APP03_B01A_TRIP_ID"] = next.Id.ToString("D");
            using (var browser = Process.Start(srBrowserStart) ?? throw new InvalidOperationException("Cannot start SR browser verification."))
            {
                try
                {
                    await browser.WaitForExitAsync(ct);
                    Ensure(browser.ExitCode == 0, $"SR browser verification exited {browser.ExitCode}.");
                }
                finally
                {
                    if (!browser.HasExited)
                    {
                        browser.Kill(entireProcessTree: true);
                        await browser.WaitForExitAsync(CancellationToken.None);
                    }
                }
            }
            var srBrowserProof = JsonSerializer.Deserialize<JsonElement>(
                await File.ReadAllTextAsync(Path.Combine(srBrowserFolder, "sales-readiness-browser.json"), ct));
            var srBrowserId = srBrowserProof.GetProperty("id").GetGuid();
            var srBrowserCommand = srBrowserProof.GetProperty("original").Deserialize<App03PromoteSalesStock>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Ensure(srBrowserCommand.ReadinessId == srBrowserPair.Command.ReadinessId &&
                srBrowserProof.GetProperty("posts").GetInt32() == 2, "SR browser did not recover its original payload.");
            var srBrowserSql = await db.QuerySingleAsync<SalesStockProof>(srSql, new
            {
                Tenant, Location = srBrowserPair.Command.WarehouseId, Sku = srBrowserPair.Command.SkuId, Id = srBrowserId
            });
            Ensure(srBrowserSql == new SalesStockProof(2, 20000, 2, 0, 0, 0, true, true, 1, 1, 2, 20000, 0, 0),
                "SR lost ACK changed custody or allocated stock twice.");
            await SaveReceiptCheckpoint("14-sales-readiness-browser", new { srBrowserProof, srBrowserSql });

            await App03CommercialEvidence.Run(root, source, run, active, srSku, srBrowserPair.Command.SkuId,
                next.Id, srCustomer, srPlan, srApprovedOrder, ct);
            var bCommercialBrowser = await App03CommercialBrowserEvidence.Run(root, source, run, active, srSku, next.Id,
                srBrowserPair.Command.SkuId, ct);

            var srRacePair = await NewSalesPair("RACE");
            var srRaceReceipt = srRacePair.Receipt with { CommandId = Guid.NewGuid(), SourceNumber = "SR-RACE-IN-02",
                Lines = [new(srRacePair.Command.SkuId, "1", "SR-RACE-LOT", "2026-11-30", "16000")] };
            var srRacePromotionTask = SubmitPromotion(srRacePair.Command, active.ReceiverToken);
            var srRaceReceiptTask = Read<App03ReceiptOutcome>(active, receiptApi + "/post", srRaceReceipt);
            await Task.WhenAll(srRacePromotionTask, srRaceReceiptTask);
            var srRacePromotion = await srRacePromotionTask;
            var srRaceReceived = await srRaceReceiptTask;
            Ensure(srRaceReceived.Code == "APPLIED" && srRacePromotion.Code is "APPLIED" or "SALES_READY_STALE",
                "SR paired receipt/promotion produced an invalid outcome.");
            var srRaceWinner = srRacePromotion;
            // A stale result is a terminal rejection, not a retry. A new explicit request
            // with the newly observed exact stock is only used in the receipt-first branch.
            if (srRacePromotion.Code == "SALES_READY_STALE")
            {
                var row = (await Read<App03SalesReadinessCatalog>(active, salesReadyApi, token: active.ReceiverToken))
                    .Pairs.Single(x => x.ReadinessId == srRacePair.Command.ReadinessId);
                Ensure(row.Status == "PRECHECK_PASSED" && row.Quantity == 3m && row.Value == 36000m, "SR race stale snapshot mismatch.");
                srRaceWinner = await Read<C1Outcome>(active, salesReadyApi, srRacePair.Command with
                {
                    CommandId = Guid.NewGuid(), ExpectedQuantity = "3", ExpectedValue = "36000"
                }, active.ReceiverToken);
            }
            Ensure(srRaceWinner.Code == "APPLIED" && srRaceWinner.Id.HasValue, "SR race transition missing.");
            var srRaceSql = await db.QuerySingleAsync<SalesStockProof>(srSql, new
            {
                Tenant, Location = srRacePair.Command.WarehouseId, Sku = srRacePair.Command.SkuId, Id = srRaceWinner.Id
            });
            var expectedRace = new SalesStockProof(3, 36000, 3, 0, 0, 0, true, true, 1, 1,
                srRacePromotion.Code == "APPLIED" ? 2 : 3, srRacePromotion.Code == "APPLIED" ? 20000 : 36000, 0, 0);
            Ensure(srRaceSql == expectedRace, "SR receipt/promotion race lost or duplicated quantity/value.");
            await SaveReceiptCheckpoint("15-sales-readiness-receipt-race", new
            {
                srRacePair.Command, srRaceReceipt.CommandId, srRacePromotion, srRaceReceived, srRaceWinner,
                expected = expectedRace, actual = srRaceSql
            });
            // 01C uses the separately created/promoted RACE pair; retain the original
            // SR-01A/01B reserve, missing-opening and Resume observations unchanged.
            Guid journeySku = srRacePair.Command.SkuId;
            Guid journeyWarehouse = srRacePair.Command.WarehouseId;
            Guid journeyVehicle = await db.QuerySingleAsync<Guid>("SELECT VehicleLocationId FROM dbo.Trip WHERE TenantId=@Tenant AND Id=@Trip",
                new { Tenant, Trip = next.Id });
            var journeyScope = new { Tenant, Warehouse = journeyWarehouse, Sku = journeySku, Vehicle = journeyVehicle };
            const string journeyCustodySql = """
                SELECT w.OnHandBaseQuantity AS WarehouseQuantity,w.OnHandCostAmount AS WarehouseValue,
                    p.OnHandBaseQuantity AS Pool,p.AllocatedBaseQuantity AS Allocated,
                    v.OnHandBaseQuantity AS VehicleQuantity,v.OnHandCostAmount AS VehicleValue,
                    o.BaseQuantity AS OpeningQuantity,o.CostAmount AS OpeningValue,
                    (SELECT COUNT(*) FROM dbo.F03LotOpening lo JOIN dbo.F03Lot l
                        ON l.TenantId=lo.TenantId AND l.Id=lo.LotId WHERE l.TenantId=@Tenant AND l.SkuId=@Sku) AS LotOpenings
                FROM dbo.PhysicalStockBalance w
                JOIN dbo.StockPool p ON p.TenantId=w.TenantId AND p.StockLocationId=w.StockLocationId AND p.SkuId=w.SkuId
                LEFT JOIN dbo.PhysicalStockBalance v ON v.TenantId=w.TenantId AND v.StockLocationId=@Vehicle AND v.SkuId=w.SkuId
                LEFT JOIN dbo.PhysicalStockOpening o ON o.TenantId=w.TenantId AND o.StockLocationId=@Vehicle AND o.SkuId=w.SkuId
                WHERE w.TenantId=@Tenant AND w.StockLocationId=@Warehouse AND w.SkuId=@Sku
                """;
            Task<JourneyCustody> JourneyCustodyRead() => db.QuerySingleAsync<JourneyCustody>(journeyCustodySql, journeyScope);
            string[] journeyTables = [.. Tables, "AReservation", "StockRight", "C2CommandScope", "BQuota",
                "F03LotHold", "F03LotLoad", "DeliveryStockIssue", "TripManifest"];
            var journeyPeerBefore = (await DevF01Evidence.Capture(run, journeyTables)).Where(x => x.Tenant != Tenant).ToArray();
            Guid journeyCustomer = (await Read<C1Outcome>(active, customerSave,
                new C1CustomerInput(Guid.NewGuid(), null, null, "SR-01C-CUSTOMER", "Khách bán A tự tạo"))).Id!.Value;
            var journeyCatalog = await Read<App03CommercialCatalog>(active, commercialApi);
            var journeyFrom = new DateTimeOffset(journeyCatalog.AsOf, TimeSpan.Zero);
            var journeyProposalInput = new App03CommercialProposalInput(Guid.NewGuid(), journeyCustomer, 0,
                journeyFrom, journeyFrom.AddDays(7), "EXCLUSIVE", "0", 7, "100000", [new(journeySku, "20000", "0")], true);
            var journeyProposal = await Read<C1Outcome>(active, commercialApi + "/propose", journeyProposalInput);
            var journeyCheckerCatalog = await Read<App03CommercialCatalog>(active, commercialApi, token: commercialChecker);
            var journeyProposalView = journeyCheckerCatalog.Proposals.Single(x => x.Id == journeyProposal.Id);
            var journeyApproval = new App03CommercialApproveInput(Guid.NewGuid(), journeyProposalView.Id, journeyProposalView.Hash, true);
            var journeyPlan = await Read<C1Outcome>(active, commercialApi + "/approve", journeyApproval, commercialChecker);
            Ensure(journeyPlan.Code == "APPLIED" && journeyPlan.Id.HasValue, "01C explicit commercial approval missing.");
            var journeySelection = await Read<C1Outcome>(active, C1 + "/ship-to-selections",
                new C1SelectionInput(Guid.NewGuid(), journeyCustomer, null, null, null, registered.Address));
            var journeyDraft = await Post(C2 + "/drafts", new C2DraftInput(Guid.NewGuid(), journeyCustomer,
                next.Id, journeySelection.Id!.Value, [new(journeySku, 1)]));
            Guid journeyOrder = journeyDraft.GetProperty("sourceId").GetGuid();
            var journeyConfirm = await Post(C2 + "/confirm", new C2ConfirmInput(Guid.NewGuid(), journeyOrder));
            var journeyConfirmed = (await Read<C2OrderView[]>(active, C2 + "/orders")).Single(x => x.Id == journeyOrder);
            var journeyReserve = new C2ReserveInput(Guid.NewGuid(), journeyOrder, journeyConfirmed.Lines.Single().LineId!.Value,
                journeyWarehouse, 1, journeyConfirmed.ConfirmSourceId!.Value);
            var journeyReserved = await Read<BusinessCommandOutcome>(active, C2 + "/reserve", journeyReserve, active.ReceiverToken);
            Ensure(journeyReserved.Status == "APPLIED" && journeyReserved.SourceId.HasValue, "01C Reserve missing.");
            var journeyRight = (await Read<C3RightView[]>(active, C3 + $"/trips/{next.Id}/rights", token: active.ReceiverToken))
                .Single(x => x.OrderId == journeyOrder);
            Ensure(journeyRight.VehicleOpeningRequired == true && journeyRight.WarehouseHeld == 1,
                "01C read must expose unopened promoted SKU only.");
            var expectedBeforeOpen = new JourneyCustody(3, 36000, 3, 1, null, null, null, null, 0);
            var journeyBeforeOpen = await JourneyCustodyRead();
            Ensure(journeyBeforeOpen == expectedBeforeOpen, "01C initial physical/held balance mismatch.");
            string bJourneyUrl = bReadinessApi + $"?warehouseId={journeyWarehouse}&tripId={next.Id}";
            string[] bReadTables = [.. journeyTables, "C1Command", "App03SalesStockReady", "F03LotIssue",
                "F03LotOpening", "App03ReceiptReadiness", "App03GoodsReceiptLine"];
            var bHeldBefore = await DevF01Evidence.Capture(run, bReadTables);
            var bHeld = await Read<App03BReadinessCatalog>(active, bJourneyUrl, token: active.ReceiverToken);
            var bHeldItem = bHeld.Pairs.Single(x => x.SkuId == journeySku);
            Ensure(!bHeld.BWriteEnabled && bHeld.TripState == "CURRENT_PREPARED"
                && bHeldItem.Quantity == 3 && bHeldItem.Value == 36000 && bHeldItem.PoolQuantity == 3
                && bHeldItem.Allocated == 1 && bHeldItem.PoolFree == 2 && bHeldItem.EligibleFree == 2
                && bHeldItem.VehicleOpening == "MISSING" && bHeldItem.Reasons.SequenceEqual(["VEHICLE_OPENING_REQUIRED"])
                && bHeldItem.Lots.Single().EligibleQuantity == 2,
                "B01A precheck must exclude existing A-held quantity and require vehicle opening.");
            await Expect(active, bJourneyUrl, HttpStatusCode.Forbidden, token: active.PeerToken);
            await Expect(active, bJourneyUrl, HttpStatusCode.Forbidden, token: active.FinanceToken);
            var bHeldAfter = await DevF01Evidence.Capture(run, bReadTables);
            Ensure(bHeldBefore.SequenceEqual(bHeldAfter), "B01A held-lot precheck changed domain rows.");
            var journeyMissingOpening = await RequireFence(C3 + "/load",
                new C3LoadInput(Guid.NewGuid(), next.Id, [new(journeyRight.Id, 1, 1)]), "PHYSICAL_OPENING_REQUIRED");
            var journeyOpening = new C3OpenAVehicleInput(Guid.NewGuid(), next.Id, journeyRight.Id, true);
            var journeyUnconfirmed = await RequireFence(C3 + "/open-a-vehicle", journeyOpening with { Confirmed = false },
                "A_VEHICLE_CONFIRMATION_REQUIRED");
            var journeyWrongRight = await RequireFence(C3 + "/open-a-vehicle",
                journeyOpening with { CommandId = Guid.NewGuid(), RightId = Guid.NewGuid() }, "C3_RESERVATION_NOT_ELIGIBLE");
            async Task<int> ExpectOpeningStatus(string path, HttpStatusCode expected, object? input, string token)
            {
                using var response = await Send(active, path, input, ct, token);
                Ensure(response.StatusCode == expected,
                    $"01C expected HTTP {(int)expected}, observed {(int)response.StatusCode}.");
                return (int)response.StatusCode;
            }
            int journeyWrongRoleStatus = await ExpectOpeningStatus(C3 + "/open-a-vehicle", HttpStatusCode.Forbidden,
                journeyOpening with { CommandId = Guid.NewGuid() }, commercialChecker);
            int journeyPeerStatus = await ExpectOpeningStatus(C3 + "/open-a-vehicle", HttpStatusCode.Forbidden,
                journeyOpening with { CommandId = Guid.NewGuid() }, active.PeerToken);
            Ensure(await JourneyCustodyRead() == expectedBeforeOpen, "01C rejected requests changed custody.");
            string[] openingFences = ["PhysicalStockOpening", "PhysicalStockBalance", "PhysicalStockMovement",
                "StockPool", "StockRight", "BQuota", "F03LotOpening", "F03LotHold", "F03LotLoad",
                "LedgerEffect", "BusinessSource", "SaleDelivery", "ReceivableOpenItem"];
            var journeyOpenBefore = await DevF01Evidence.Capture(run, openingFences);
            string journeyBrowserFolder = Directory.CreateDirectory(Path.Combine(root, "TestResults", "app03-2", run.Id,
                "sales-ready-01c-browser")).FullName;
            var journeyBrowserStart = new ProcessStartInfo("node")
            {
                WorkingDirectory = Path.Combine(root, "web"), UseShellExecute = false, CreateNoWindow = true
            };
            foreach (string arg in new[] { "node_modules/@playwright/test/cli.js", "test", "--config", "playwright.app03-sales-delivery.config.ts" })
                journeyBrowserStart.ArgumentList.Add(arg);
            journeyBrowserStart.Environment["APP02C1_WEB_URL"] = active.WebUrl;
            journeyBrowserStart.Environment["APP02C1_RUN_ID"] = run.Id;
            journeyBrowserStart.Environment["APP03_RECEIVER_TOKEN"] = active.ReceiverToken;
            journeyBrowserStart.Environment["APP03_EVIDENCE_DIR"] = journeyBrowserFolder;
            journeyBrowserStart.Environment["APP03_01C_ORDER_ID"] = journeyOrder.ToString("D");
            journeyBrowserStart.Environment["APP03_01C_TRIP_ID"] = next.Id.ToString("D");
            journeyBrowserStart.Environment["APP03_01C_RIGHT_ID"] = journeyRight.Id.ToString("D");
            using (var browser = Process.Start(journeyBrowserStart) ?? throw new InvalidOperationException("Cannot start 01C browser verification."))
            {
                try
                {
                    await browser.WaitForExitAsync(ct);
                    Ensure(browser.ExitCode == 0, $"01C browser verification exited {browser.ExitCode}.");
                }
                finally
                {
                    if (!browser.HasExited)
                    {
                        browser.Kill(entireProcessTree: true);
                        await browser.WaitForExitAsync(CancellationToken.None);
                    }
                }
            }
            var journeyBrowser = JsonSerializer.Deserialize<JsonElement>(
                await File.ReadAllTextAsync(Path.Combine(journeyBrowserFolder, "vehicle-opening.json"), ct));
            var journeyOriginal = journeyBrowser.GetProperty("original").Deserialize<C3OpenAVehicleInput>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Ensure(journeyOriginal.TripId == next.Id && journeyOriginal.RightId == journeyRight.Id && journeyOriginal.Confirmed
                && journeyBrowser.GetProperty("posts").GetInt32() == 1
                && journeyBrowser.GetProperty("loadPosts").GetInt32() == 0
                && journeyBrowser.GetProperty("recovered").GetBoolean()
                && journeyBrowser.GetProperty("offlineBlocked").GetBoolean(), "01C browser command identity/ACK witness differs.");
            var journeyOpened = await Read<BusinessCommandOutcome>(active,
                C3 + $"/trips/{next.Id}/commands/{journeyOriginal.CommandId}", token: active.ReceiverToken);
            var journeyOpenReplay = await Read<BusinessCommandOutcome>(active, C3 + "/open-a-vehicle", journeyOriginal, active.ReceiverToken);
            Ensure(journeyOpened.Status == "APPLIED" && journeyOpened.OutcomeCode == "A_VEHICLE_OPENED" && journeyOpened.Replayed
                && journeyOpenReplay.Replayed && journeyOpenReplay.OutcomeCode == journeyOpened.OutcomeCode
                && journeyOpened.SourceId is null && journeyOpenReplay.SourceId is null,
                "01C durable opening lookup/replay differs.");
            int journeyConflictStatus = await ExpectOpeningStatus(C3 + "/open-a-vehicle", HttpStatusCode.Conflict,
                journeyOriginal with { Confirmed = false }, active.ReceiverToken);
            string journeyLookupPath = C3 + $"/trips/{next.Id}/commands/{journeyOriginal.CommandId}";
            int journeyPeerLookupStatus = await ExpectOpeningStatus(journeyLookupPath, HttpStatusCode.Forbidden, null, active.PeerToken);
            int journeyWrongRoleLookupStatus = await ExpectOpeningStatus(journeyLookupPath, HttpStatusCode.Forbidden, null, commercialChecker);

            // Prove assignment authorization independently of the JWT and current SQL role.
            // Only this verifier's nonce-owned scratch trip assignment is temporarily removed.
            var assignmentScope = new { Tenant, Trip = next.Id, Actor = DevF05Evidence.Receiver };
            int activeWarehouseRole = await db.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM dbo.App02ActorRoleGrant
                WHERE TenantId=@Tenant AND ActorId=@Actor AND RoleCode='warehouse' AND IsActive=1
                """, assignmentScope);
            Ensure(activeWarehouseRole == 1, "01C assignment fence needs an independently active warehouse role.");
            var assignmentFenceTables = new[] { "BusinessCommand", "C2CommandScope" }.Concat(openingFences).ToArray();
            var assignmentBefore = await DevF01Evidence.Capture(run, assignmentFenceTables);
            Ensure(await db.ExecuteAsync("""
                DELETE dbo.C3TripWriter WHERE TenantId=@Tenant AND TripId=@Trip AND ActorId=@Actor
                """, assignmentScope) == 1, "01C expected one current trip assignment.");
            int unassignedNewStatus, unassignedReplayStatus, unassignedLookupStatus;
            try
            {
                unassignedNewStatus = await ExpectOpeningStatus(C3 + "/open-a-vehicle", HttpStatusCode.Forbidden,
                    journeyOriginal with { CommandId = Guid.NewGuid() }, active.ReceiverToken);
                unassignedReplayStatus = await ExpectOpeningStatus(C3 + "/open-a-vehicle", HttpStatusCode.Forbidden,
                    journeyOriginal, active.ReceiverToken);
                unassignedLookupStatus = await ExpectOpeningStatus(journeyLookupPath, HttpStatusCode.Forbidden, null, active.ReceiverToken);
                await Expect(active, bJourneyUrl, HttpStatusCode.Forbidden, token: active.ReceiverToken);
            }
            finally
            {
                Ensure(await db.ExecuteAsync("""
                    INSERT dbo.C3TripWriter(TenantId,TripId,ActorId) VALUES(@Tenant,@Trip,@Actor)
                    """, assignmentScope) == 1, "01C could not restore the exact scratch trip assignment.");
            }
            var assignmentAfter = await DevF01Evidence.Capture(run, assignmentFenceTables);
            Ensure(assignmentBefore.SequenceEqual(assignmentAfter),
                "01C unassigned new/replay/lookup changed command or business rows.");
            var journeyDuplicate = await RequireFence(C3 + "/open-a-vehicle", journeyOriginal with { CommandId = Guid.NewGuid() },
                "A_VEHICLE_OPENING_NOT_ELIGIBLE");
            var expectedOpened = expectedBeforeOpen with { VehicleQuantity = 0, VehicleValue = 0, OpeningQuantity = 0, OpeningValue = 0 };
            var journeyAfterOpen = await JourneyCustodyRead();
            Ensure(journeyAfterOpen == expectedOpened, "01C opening was not exactly 0/0.");
            var journeyOpenAfter = await DevF01Evidence.Capture(run, openingFences);
            Ensure(journeyOpenBefore.Where(x => x.Tenant != Tenant || x.Table is not ("PhysicalStockOpening" or "PhysicalStockBalance"))
                .SequenceEqual(journeyOpenAfter.Where(x => x.Tenant != Tenant || x.Table is not ("PhysicalStockOpening" or "PhysicalStockBalance"))),
                "01C preparation posted or changed unrelated domain rows.");
            foreach (string table in new[] { "PhysicalStockOpening", "PhysicalStockBalance" })
                Ensure(journeyOpenAfter.Single(x => x.Tenant == Tenant && x.Table == table).Rows ==
                    journeyOpenBefore.Single(x => x.Tenant == Tenant && x.Table == table).Rows + 1,
                    $"01C preparation must add exactly one {table} row.");
            Task<JourneyOpeningRow> JourneyOpeningRead() => db.QuerySingleAsync<JourneyOpeningRow>("""
                SELECT o.SnapshotCode,o.BaseQuantity,o.CostAmount,c.Id AS CommandRowId,c.ActorId,c.Status,c.OutcomeCode,
                    s.LoadTripId AS TripId,s.RoleCode
                FROM dbo.PhysicalStockOpening o
                JOIN dbo.BusinessCommand c ON c.TenantId=o.TenantId
                    AND o.SnapshotCode='APP03-A-VEHICLE-'+LOWER(REPLACE(CONVERT(varchar(36),c.Id),'-',''))
                JOIN dbo.C2CommandScope s ON s.TenantId=c.TenantId AND s.CommandRowId=c.Id
                WHERE o.TenantId=@Tenant AND o.StockLocationId=@Vehicle AND o.SkuId=@Sku
                    AND c.CommandId=@CommandId AND s.LoadTripId=@Trip
                """, new { Tenant, Vehicle = journeyVehicle, Sku = journeySku, CommandId = journeyOriginal.CommandId.ToString("N"), Trip = next.Id });
            var journeyOpeningRow = await JourneyOpeningRead();
            Ensure(journeyOpeningRow.BaseQuantity == 0 && journeyOpeningRow.CostAmount == 0
                && journeyOpeningRow.Status == "APPLIED" && journeyOpeningRow.OutcomeCode == "A_VEHICLE_OPENED"
                && journeyOpeningRow.RoleCode == "warehouse" && journeyOpeningRow.ActorId == DevF05Evidence.Receiver,
                "01C immutable opening is not bound to original actor/command/scope.");
            await SaveReceiptCheckpoint("19-01c-vehicle-opening", new { journeySku, journeyWarehouse, journeyVehicle,
                journeyCustomer, journeyProposalInput, journeyPlan, journeyOrder, journeyConfirm, journeyReserved, journeyRight,
                journeyBeforeOpen, expectedBeforeOpen, journeyMissingOpening, journeyUnconfirmed, journeyWrongRight,
                journeyBrowser, journeyOriginal, journeyOpened, journeyOpenReplay, journeyDuplicate,
                expectedOpened, journeyAfterOpen, journeyOpeningRow, journeyOpenBefore, journeyOpenAfter,
                journeyWrongRoleStatus, journeyPeerStatus, journeyConflictStatus, journeyPeerLookupStatus, journeyWrongRoleLookupStatus,
                activeWarehouseRole, unassignedNewStatus, unassignedReplayStatus, unassignedLookupStatus, assignmentBefore, assignmentAfter });

            var journeyLoadCommand = new C3LoadInput(Guid.NewGuid(), next.Id, [new(journeyRight.Id, 1, 1)]);
            var financialBeforeLoad = await DevF01Evidence.Capture(run, ["SaleDelivery", "ReceivableOpenItem", "BQuota"]);
            var journeyLoaded = await Read<BusinessCommandOutcome>(active, C3 + "/load", journeyLoadCommand, active.ReceiverToken);
            var journeyLoadReplay = await Read<BusinessCommandOutcome>(active, C3 + "/load", journeyLoadCommand, active.ReceiverToken);
            Ensure(journeyLoaded.Status == "APPLIED" && journeyLoaded.SourceId.HasValue && journeyLoadReplay.Replayed
                && journeyLoadReplay.SourceId == journeyLoaded.SourceId, "01C Load/replay missing.");
            var expectedLoad = new JourneyCustody(2, 24000, 2, 0, 1, 12000, 0, 0, 0);
            var journeyLoadActual = await JourneyCustodyRead();
            Ensure(journeyLoadActual == expectedLoad, "01C Load changed custody/cost incorrectly.");
            var bLoadedBefore = await DevF01Evidence.Capture(run, bReadTables);
            var bLoaded = await Read<App03BReadinessCatalog>(active, bJourneyUrl, token: active.ReceiverToken);
            var bLoadedItem = bLoaded.Pairs.Single(x => x.SkuId == journeySku);
            Ensure(!bLoaded.BWriteEnabled && bLoadedItem.Status == "PRECHECK_PASSED" && bLoadedItem.Reasons.Count == 0
                && bLoadedItem.VehicleOpening == "PRESENT" && bLoadedItem.Quantity == 2 && bLoadedItem.Value == 24000
                && bLoadedItem.PoolQuantity == 2 && bLoadedItem.Allocated == 0 && bLoadedItem.PoolFree == 2
                && bLoadedItem.EligibleFree == 2 && bLoadedItem.Lots.Single().EligibleQuantity == 2,
                "B01A precheck after A load must match physical and free stock, not admit B.");
            var bLoadedAfter = await DevF01Evidence.Capture(run, bReadTables);
            Ensure(bLoadedBefore.SequenceEqual(bLoadedAfter), "B01A post-load precheck changed domain rows.");
            var financialAfterLoad = await DevF01Evidence.Capture(run, ["SaleDelivery", "ReceivableOpenItem", "BQuota"]);
            Ensure(financialBeforeLoad.SequenceEqual(financialAfterLoad), "01C Load posted AR, delivery or B quota.");
            var journeyManifest = await db.QuerySingleAsync<JourneyManifest>("""
                SELECT m.Id AS ManifestLineId,m.LoadedBaseQuantity AS Quantity,m.LoadedCostAmount AS Cost,
                    l.Code AS Lot,f.Quantity AS LotQuantity
                FROM dbo.TripManifestLine m JOIN dbo.PhysicalStockMovement v ON v.TenantId=m.TenantId AND v.TripManifestLineId=m.Id
                    AND v.BaseQuantity=m.LoadedBaseQuantity AND v.CostAmount=m.LoadedCostAmount
                JOIN dbo.F03LotLoad f ON f.TenantId=m.TenantId AND f.ManifestLineId=m.Id
                JOIN dbo.F03Lot l ON l.TenantId=f.TenantId AND l.Id=f.LotId
                WHERE m.TenantId=@Tenant AND m.StockRightId=@Right AND m.LoadBusinessSourceId=@Source
                """, new { Tenant, Right = journeyRight.Id, Source = journeyLoaded.SourceId });
            Ensure(journeyManifest.Quantity == 1 && journeyManifest.Cost == 12000 && journeyManifest.Lot == "SR-RACE-LOT"
                && journeyManifest.LotQuantity == 1, "01C Load lost movement/lot source.");
            const string journeyEffectsSql = """
                SELECT e.EffectKey,e.LedgerKind,e.QuantityDelta,e.AmountDelta
                FROM dbo.LedgerEffect e JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                WHERE e.TenantId=@Tenant AND l.BusinessSourceId=@Source ORDER BY e.EffectKey
                """;
            async Task<JourneyEffect[]> JourneyEffects(Guid? id) =>
                (await db.QueryAsync<JourneyEffect>(journeyEffectsSql, new { Tenant, Source = id })).ToArray();
            JourneyEffect[] expectedLoadEffects = [new("PHYSICAL-IN", "PHYSICAL_STOCK", 1, 12000),
                new("PHYSICAL-OUT", "PHYSICAL_STOCK", -1, -12000)];
            var journeyLoadEffects = await JourneyEffects(journeyLoaded.SourceId);
            Ensure(journeyLoadEffects.SequenceEqual(expectedLoadEffects), "01C Load ledger is not exclusively paired custody.");
            await SaveReceiptCheckpoint("20-01c-load", new { journeyLoadCommand, journeyLoaded, journeyLoadReplay,
                expectedLoad, journeyLoadActual, journeyManifest, expectedLoadEffects, journeyLoadEffects, financialBeforeLoad, financialAfterLoad,
                bHeld, bHeldBefore, bHeldAfter, bLoaded, bLoadedBefore, bLoadedAfter });

            var journeyDeliveryLine = (await Read<C4WorkspaceLine[]>(active, C4 + $"/trips/{next.Id}/lines"))
                .Single(x => x.Id == journeyManifest.ManifestLineId && x.OrderId == journeyOrder);
            var journeyDelivery = new C4DeliveryInput(Guid.NewGuid(), next.Id, journeyDeliveryLine.Id, journeyDeliveryLine.ShipToVersion, 1);
            var journeyDelivered = await Read<BusinessCommandOutcome>(active, C4 + "/deliver", journeyDelivery);
            var journeyDeliveryReplay = await Read<BusinessCommandOutcome>(active, C4 + "/deliver", journeyDelivery);
            Ensure(journeyDelivered.Status == "APPLIED" && journeyDelivered.SourceId.HasValue && journeyDeliveryReplay.Replayed
                && journeyDeliveryReplay.SourceId == journeyDelivered.SourceId, "01C delivery/replay missing.");
            var expectedDelivery = expectedLoad with { VehicleQuantity = 0, VehicleValue = 0 };
            var journeyFinalCustody = await JourneyCustodyRead();
            Ensure(journeyFinalCustody == expectedDelivery, "01C Delivery failed physical conservation.");
            const string journeyPostingSql = """
                SELECT d.Id AS DeliveryId,d.BusinessSourceId AS SourceId,d.BaseQuantity AS Quantity,d.PayableAmount AS Payable,
                    d.CostAmount AS Cost,a.OriginalAmount AS OriginalAr,a.OutstandingAmount AS Outstanding,
                    d.BusinessDate,a.DueBusinessDate AS DueDate,o.Status,l.Code AS Lot,i.Quantity AS LotQuantity,f.GrossAmount
                FROM dbo.SaleDelivery d JOIN dbo.ReceivableOpenItem a ON a.TenantId=d.TenantId AND a.SaleDeliveryId=d.Id
                JOIN dbo.AOrder o ON o.TenantId=d.TenantId AND o.Id=d.AOrderId
                JOIN dbo.F03LotIssue i ON i.TenantId=d.TenantId AND i.DeliveryId=d.Id
                JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId
                JOIN dbo.F04DeliveryPricing f ON f.TenantId=d.TenantId AND f.DeliveryId=d.Id
                WHERE d.TenantId=@Tenant AND d.AOrderId=@Order AND d.CustomerId=@Customer AND d.SkuId=@Sku
                """;
            Task<JourneyPosting> JourneyPostingRead() => db.QuerySingleAsync<JourneyPosting>(journeyPostingSql,
                new { Tenant, Order = journeyOrder, Customer = journeyCustomer, Sku = journeySku });
            var journeyPosting = await JourneyPostingRead();
            Ensure(journeyPosting.SourceId == journeyDelivered.SourceId && journeyPosting.Quantity == 1
                && journeyPosting.Payable == 20000 && journeyPosting.Cost == 12000 && journeyPosting.OriginalAr == 20000
                && journeyPosting.Outstanding == 20000 && journeyPosting.DueDate == journeyPosting.BusinessDate.AddDays(7)
                && journeyPosting.Status == "FULFILLED" && journeyPosting.Lot == "SR-RACE-LOT" && journeyPosting.LotQuantity == 1
                && journeyPosting.GrossAmount == 20000, "01C raw Delivery/AR/lot/pricing oracle differs.");
            JourneyEffect[] expectedDeliveryEffects = [new("AR-GROSS", "AR", 0, 20000), new("COGS", "COGS", 0, 12000),
                new("PHYSICAL-OUT", "PHYSICAL_STOCK", -1, -12000), new("RIGHT-A-USED", "RIGHT_A_CONSUMED", -1, 0)];
            var journeyDeliveryEffects = await JourneyEffects(journeyDelivered.SourceId);
            Ensure(journeyDeliveryEffects.SequenceEqual(expectedDeliveryEffects), "01C delivery source-ledger oracle differs.");
            var journeyAr = (await Read<C4ArView[]>(active, C4 + $"/trips/{next.Id}/ar")).Single(x => x.SourceId == journeyDelivered.SourceId);
            Ensure(journeyAr.Amount == 20000 && journeyAr.Outstanding == 20000 && journeyAr.Cost == 12000 &&
                journeyAr.DueBusinessDate == journeyPosting.DueDate, "01C public AR differs from raw SQL.");
            var journeyPeerAfter = (await DevF01Evidence.Capture(run, journeyTables)).Where(x => x.Tenant != Tenant).ToArray();
            Ensure(journeyPeerBefore.SequenceEqual(journeyPeerAfter), "01C changed peer tenant.");
            // Attempt a new opening with the same actual right after delivery: never reset a used vehicle.
            var journeyReopenAfterDelivery = await RequireFence(C3 + "/open-a-vehicle", journeyOriginal with { CommandId = Guid.NewGuid() },
                "C3_RESERVATION_NOT_ELIGIBLE");
            var journeyAfterReopenCustody = await JourneyCustodyRead();
            var journeyAfterReopenPosting = await JourneyPostingRead();
            var journeyAfterReopenOpening = await JourneyOpeningRead();
            Ensure(journeyAfterReopenCustody == expectedDelivery && journeyAfterReopenPosting == journeyPosting
                && journeyAfterReopenOpening == journeyOpeningRow && journeyReopenAfterDelivery.SourceId is null,
                "01C reopening attempt changed delivered facts.");
            await SaveReceiptCheckpoint("21-01c-delivery", new { journeyDelivery, journeyDelivered, journeyDeliveryReplay,
                expectedDelivery, journeyFinalCustody, journeyPosting, journeyAr, expectedDeliveryEffects, journeyDeliveryEffects,
                journeyPeerBefore, journeyPeerAfter, journeyReopenAfterDelivery, journeyAfterReopenCustody, journeyAfterReopenPosting,
                journeyAfterReopenOpening });

            // 01C's original delivery checkpoint above remains unchanged. B01A
            // exercises the existing A customer return on this actual promoted SKU.
            // Explicit scratch-only zero QA opening and scoped QA grant are infrastructure
            // fixtures (not business receipts or a new application preparation path).
            await run.Verify(Tenant, app03Session: true);
            Guid bQaLocation = await db.QuerySingleAsync<Guid>("""
                SELECT Id FROM dbo.StockLocation WHERE TenantId=@Tenant AND Code='F05-QA' AND Kind='QUARANTINE'
                """, new { Tenant });
            var bQaSetup = new { Tenant, Qa = bQaLocation, Sku = journeySku, Warehouse = journeyWarehouse, Actor = DevF05Evidence.Qa };
            await db.ExecuteAsync("""
                INSERT dbo.PhysicalStockOpening(TenantId,StockLocationId,SkuId,SnapshotCode,BaseQuantity,CostAmount)
                VALUES(@Tenant,@Qa,@Sku,'B01A-VERIFIER-QA-ZERO',0,0);
                INSERT dbo.PhysicalStockBalance(TenantId,StockLocationId,SkuId,OnHandBaseQuantity,OnHandCostAmount)
                VALUES(@Tenant,@Qa,@Sku,0,0);
                INSERT dbo.F05QaScope(TenantId,ActorId,WarehouseId) VALUES(@Tenant,@Actor,@Warehouse);
                """, bQaSetup);
            Guid bQaLot = await db.QuerySingleAsync<Guid>("""
                SELECT LotId FROM dbo.F03LotIssue WHERE TenantId=@Tenant AND DeliveryId=@Delivery
                """, new { Tenant, Delivery = journeyPosting.DeliveryId });
            string[] qaFence = [.. journeyTables, "F05ReturnCase", "F05ReturnStage", "F05QaScope", "BusinessSourceLine"];
            var qaPeerBefore = (await DevF01Evidence.Capture(run, qaFence)).Where(x => x.Tenant != Tenant).ToArray();
            const string returnApi = "/api/synthetic/dev-f05/commands";
            var bRequest = await Read<BusinessCommandOutcome>(active, returnApi,
                new F05Command(Guid.NewGuid(), "REQUEST", null, journeyPosting.DeliveryId, bQaLot, 1,
                    "B01A kiểm chứng cách ly", null));
            Ensure(bRequest.Status == "APPLIED" && bRequest.SourceId.HasValue, "B01A return request failed.");
            Guid bQaCase = bRequest.SourceId!.Value;
            var bReceiveCommand = new F05Command(Guid.NewGuid(), "RECEIVE", bQaCase, null, null, 1,
                "B01A thực nhận QA", "B01A-QA-RECEIVE");
            var bQaReceive = await Read<BusinessCommandOutcome>(active, returnApi, bReceiveCommand, active.ReceiverToken);
            Ensure(bQaReceive.Status == "APPLIED" && bQaReceive.SourceId.HasValue, "B01A QA receive failed.");
            var bQaApprove = await Read<BusinessCommandOutcome>(active, returnApi,
                new F05Command(Guid.NewGuid(), "APPROVE", bQaCase, null, null, null,
                    "B01A finance approval", "B01A-QA-APPROVE"), active.FinanceToken);
            Ensure(bQaApprove.Status == "APPLIED" && bQaApprove.SourceId.HasValue, "B01A QA approval failed.");
            Task<QaLotProof> ReadQaLot() => db.QuerySingleAsync<QaLotProof>("""
                SELECT b.OnHandBaseQuantity AS MainQuantity,b.OnHandCostAmount AS MainValue,
                    p.OnHandBaseQuantity AS Pool,p.AllocatedBaseQuantity AS Allocated,
                    q.OnHandBaseQuantity AS QaQuantity,q.OnHandCostAmount AS QaValue,
                    (SELECT COUNT(*) FROM dbo.F05ReturnStage WHERE TenantId=@Tenant AND CaseId=@Case AND Stage='RECEIVE') AS Received,
                    (SELECT COUNT(*) FROM dbo.F05ReturnStage WHERE TenantId=@Tenant AND CaseId=@Case AND Stage='APPROVE') AS Approved,
                    (SELECT COUNT(*) FROM dbo.F05ReturnStage WHERE TenantId=@Tenant AND CaseId=@Case AND Stage='RELEASE') AS Released,
                    (SELECT AcceptedCost FROM dbo.F05ReturnStage WHERE TenantId=@Tenant AND CaseId=@Case AND Stage='RELEASE') AS ReleasedCost
                FROM dbo.PhysicalStockBalance b
                JOIN dbo.StockPool p ON p.TenantId=b.TenantId AND p.StockLocationId=b.StockLocationId AND p.SkuId=b.SkuId
                JOIN dbo.PhysicalStockBalance q ON q.TenantId=b.TenantId AND q.StockLocationId=@Qa AND q.SkuId=b.SkuId
                WHERE b.TenantId=@Tenant AND b.StockLocationId=@Warehouse AND b.SkuId=@Sku
                """, new { Tenant, Warehouse = journeyWarehouse, Sku = journeySku, Qa = bQaLocation, Case = bQaCase });
            var bQaExpectedHeld = new QaLotProof(2, 24000, 2, 0, 1, 0, 1, 1, 0, null);
            var bQaHeld = await ReadQaLot();
            var qaReadBefore = await DevF01Evidence.Capture(run, qaFence);
            var bQaPrecheckHeld = await Read<App03BReadinessCatalog>(active, bJourneyUrl, token: active.ReceiverToken);
            var bQaHeldItem = bQaPrecheckHeld.Pairs.Single(x => x.SkuId == journeySku);
            Ensure(bQaHeld == bQaExpectedHeld && !bQaPrecheckHeld.BWriteEnabled
                && bQaHeldItem.Status == "PRECHECK_PASSED" && bQaHeldItem.Quantity == 2 && bQaHeldItem.PoolFree == 2
                && bQaHeldItem.EligibleFree == 2 && bQaHeldItem.Lots.Single().EligibleQuantity == 2,
                "B01A unreleased QA quantity leaked into FEFO availability.");
            var qaReadAfter = await DevF01Evidence.Capture(run, qaFence);
            Ensure(qaReadBefore.SequenceEqual(qaReadAfter), "B01A QA held read changed rows.");
            var bReleaseCommand = new F05Command(Guid.NewGuid(), "RELEASE", bQaCase, null, null, null,
                "B01A QA release", "B01A-QA-RELEASE");
            var bQaRelease = await Read<BusinessCommandOutcome>(active, returnApi, bReleaseCommand, active.QaToken);
            Ensure(bQaRelease.Status == "APPLIED" && bQaRelease.SourceId.HasValue, "B01A QA release failed.");
            var bQaExpectedReleased = new QaLotProof(3, 36000, 3, 0, 0, 0, 1, 1, 1, 12000);
            var bQaReleased = await ReadQaLot();
            JourneyEffect[] bQaExpectedReleaseEffects = [new("RETURN-COGS", "COGS", 0, -12000),
                new("RETURN-MAIN-IN", "PHYSICAL_STOCK", 1, 12000), new("RETURN-QA-OUT", "PHYSICAL_STOCK", -1, 0)];
            var bQaReleaseEffects = await JourneyEffects(bQaRelease.SourceId);
            var bQaReplay = await Read<BusinessCommandOutcome>(active, returnApi, bReleaseCommand, active.QaToken);
            var qaReleasedReadBefore = await DevF01Evidence.Capture(run, qaFence);
            var bQaPrecheckReleased = await Read<App03BReadinessCatalog>(active, bJourneyUrl, token: active.ReceiverToken);
            var bQaReleasedItem = bQaPrecheckReleased.Pairs.Single(x => x.SkuId == journeySku);
            Ensure(bQaReleased == bQaExpectedReleased && bQaReleaseEffects.SequenceEqual(bQaExpectedReleaseEffects)
                && bQaReplay.Replayed && bQaReplay.SourceId == bQaRelease.SourceId
                && await ReadQaLot() == bQaExpectedReleased && !bQaPrecheckReleased.BWriteEnabled
                && bQaReleasedItem.Status == "PRECHECK_PASSED" && bQaReleasedItem.Quantity == 3
                && bQaReleasedItem.PoolFree == 3 && bQaReleasedItem.EligibleFree == 3
                && bQaReleasedItem.Lots.Single().EligibleQuantity == 3,
                "B01A released QA lot not available exactly once.");
            var qaReleasedReadAfter = await DevF01Evidence.Capture(run, qaFence);
            Ensure(qaReleasedReadBefore.SequenceEqual(qaReleasedReadAfter), "B01A QA released read changed rows.");
            var qaPeerAfter = qaReleasedReadAfter.Where(x => x.Tenant != Tenant).ToArray();
            Ensure(qaPeerBefore.SequenceEqual(qaPeerAfter), "B01A QA witness changed peer rows.");
            var expectedPostQaCustody = expectedDelivery with { WarehouseQuantity = 3, WarehouseValue = 36000, Pool = 3 };
            Ensure(await JourneyCustodyRead() == expectedPostQaCustody && await JourneyPostingRead() == journeyPosting,
                "B01A QA return changed original delivery/AR or wrong physical balance.");
            await SaveReceiptCheckpoint("24-b01a-qa-release", new
            {
                bQaSetup, bQaCase, bQaLot, bRequest, bQaReceive, bQaApprove, bQaRelease, bQaReplay,
                bQaExpectedHeld, bQaHeld, bQaPrecheckHeld, bQaExpectedReleased, bQaReleased, bQaPrecheckReleased,
                bQaExpectedReleaseEffects, bQaReleaseEffects, qaReadBefore, qaReadAfter,
                qaReleasedReadBefore, qaReleasedReadAfter, qaPeerBefore, qaPeerAfter, expectedPostQaCustody
            });

            await Stop();
            string[] rolloverTables = [.. Tables, "Trip", "C3TripWriter", "C4DeliveryWriter",
                "D3CashierTrip", "App03SettlementDay", "F06Period", "F08Treasury"];
            var beforeRetry = await CapturePreservedRows(run, rolloverTables);
            await RunScript(Path.Combine(root, "scripts", "Run-App03Dev.ps1"), run.Id, ct,
                "NextDay", "-BusinessDate", "2026-11-24");
            var afterRetry = await CapturePreservedRows(run, rolloverTables);
            Ensure(beforeRetry.SequenceEqual(afterRetry),
                "Retrying the completed date changed trips or business rows.");
            await Reject(() => Advance(date.AddDays(-1)), "next date");

            Ensure(await db.ExecuteAsync("""
                UPDATE dbo.App02ActorRoleGrant SET IsActive=0,ChangedBy=N'app03-1b-verifier'
                WHERE TenantId=N'tenant-a' AND ActorId=N'c1-dev-sales' AND RoleCode=N'sales' AND IsActive=1
                """) == 1, "Expected one active Sales grant.");
            Ensure(await db.ExecuteAsync("""
                UPDATE dbo.App02ActorRoleGrant SET IsActive=0,ChangedBy=N'app03-1b-verifier'
                WHERE TenantId=@Tenant AND ActorId=@Actor AND RoleCode=N'warehouse' AND IsActive=1
                """, new { Tenant, Actor = DevF05Evidence.Receiver }) == 1, "Expected one active warehouse grant.");
            var revokedSnapshot = await CapturePreservedRows(run);
            active = await Open("Resume");
            await Expect(active, C1 + "/customers", HttpStatusCode.Forbidden);
            await Expect(active, C1 + $"/customers/{customerId}", HttpStatusCode.Forbidden);
            await Expect(active, customerOutcomeUrl, HttpStatusCode.Forbidden);
            await Expect(active, customerSave, HttpStatusCode.Forbidden, customerCommand);
            await Expect(active, SkuCatalog, HttpStatusCode.Forbidden);
            await Expect(active, skuOutcomeUrl, HttpStatusCode.Forbidden);
            await Expect(active, SkuCatalog + "/create", HttpStatusCode.Forbidden, skuCommand);
            await Expect(active, WarehouseCatalog, HttpStatusCode.Forbidden, token: active.ReceiverToken);
            await Expect(active, warehouseOutcomeUrl, HttpStatusCode.Forbidden, token: active.ReceiverToken);
            await Expect(active, warehouseSave, HttpStatusCode.Forbidden, warehouseCommand, active.ReceiverToken);
            await Expect(active, receiptApi + "/readiness", HttpStatusCode.Forbidden, token: active.ReceiverToken);
            await Expect(active, receiptApi + "/readiness", HttpStatusCode.Forbidden, readyCommand, active.ReceiverToken);
            await Expect(active, receiptApi + "/catalog", HttpStatusCode.Forbidden, token: active.ReceiverToken);
            await Expect(active, bJourneyUrl, HttpStatusCode.Forbidden, token: active.ReceiverToken);
            await Expect(active, receiptApi + "/post", HttpStatusCode.Forbidden, receipt, active.ReceiverToken);
            await Expect(active, receiptOutcomeUrl, HttpStatusCode.Forbidden, token: active.ReceiverToken);
            var receiptAfterResume = await Read<App03ReceiptOutcome>(active, receiptOutcomeUrl);
            Ensure(receiptAfterResume.Replayed && receiptAfterResume.Id == appliedReceipt.Id, "Receipt did not survive Stop/Resume.");
            await SaveReceiptCheckpoint("07-resume", new
            {
                receipt.CommandId, original = appliedReceipt, recovered = receiptAfterResume,
                deniedReceiverStatus = 403
            });
            var selfAfterResume = await Read<App03ReceiptDetail>(active, receiptApi + $"/{selfApplied.Id}");
            Ensure(selfAfterResume.Lines.Single().CurrentQuantity == 4m && selfAfterResume.Lines.Single().CurrentValue == 54000m &&
                await db.QuerySingleAsync<ReceiveOnlyProof>(readySql, readyScope) == secondReady,
                "Receive-only stock/source changed on Stop/Resume.");
            await SaveReceiptCheckpoint("09-receive-only-resume", new { selfAfterResume, secondReady, readyId, runId = run.Id });
            await Expect(active, salesReadyApi, HttpStatusCode.Forbidden, srCommand, active.ReceiverToken);
            if (srWinner.CommandId == srOther.CommandId)
            {
                var replayAfterResume = await Read<C1Outcome>(active, salesReadyApi, srWinner);
                Ensure(replayAfterResume.Replayed && replayAfterResume.Id == srApplied.Id, "SR source actor replay after Resume differs.");
            }
            var srAfterResume = (await Read<App03SalesReadinessCatalog>(active, salesReadyApi)).Pairs.Single(p => p.ReadinessId == srReadiness);
            Ensure(srAfterResume.Status == "A_STOCK_READY" && srAfterResume.TransitionId == srApplied.Id
                && srAfterResume.Quantity == 5m && srAfterResume.Value == 70000m &&
                await db.QuerySingleAsync<SalesStockProof>(srSql, srScope) == srReserved, "SR state did not survive Stop/Resume.");
            await SaveReceiptCheckpoint("12-sales-readiness-resume", new { srAfterResume, srReserved, runId = run.Id });
            var commercialAfterResume = await Read<App03CommercialCatalog>(active, commercialApi,
                token: active.CommercialCheckerToken ?? throw new InvalidOperationException("Missing resumed checker credential."));
            var commercialResumed = commercialAfterResume.Proposals.Single(x => x.Id == commercialView.Id);
            var commercialRecovered = await Read<C1Outcome>(active, commercialApi + "/commands/" + commercialApproval.CommandId,
                token: active.CommercialCheckerToken);
            Ensure(commercialResumed.PlanId == srPlan && commercialResumed.Hash == commercialView.Hash &&
                commercialRecovered.Id == srPlan && commercialRecovered.Replayed, "Commercial approval did not survive Stop/Resume.");
            await SaveReceiptCheckpoint("17-commercial-resume", new { commercialResumed, commercialRecovered, runId = run.Id });
            const string bCommercialApi = "/api/synthetic/app03/commercial-b";
            var bCommercialApproval = bCommercialBrowser.GetProperty("approvalCommand").Deserialize<App03CommercialApproveInput>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var bCommercialCatalog = await Read<App03CommercialCatalog>(active, bCommercialApi, token: active.CommercialCheckerToken);
            var bCommercialResumed = bCommercialCatalog.Proposals.Single(x => x.Id == bCommercialBrowser.GetProperty("proposalId").GetGuid());
            var bCommercialRecovered = await Read<C1Outcome>(active, bCommercialApi + "/commands/" + bCommercialApproval.CommandId,
                token: active.CommercialCheckerToken);
            var bCommercialReplay = await Read<C1Outcome>(active, bCommercialApi + "/approve", bCommercialApproval, active.CommercialCheckerToken);
            Ensure(bCommercialResumed.PlanId == bCommercialBrowser.GetProperty("planId").GetGuid()
                && bCommercialResumed.Hash == bCommercialBrowser.GetProperty("proposalHash").GetString()
                && bCommercialRecovered.Id == bCommercialResumed.PlanId && bCommercialRecovered.Replayed
                && bCommercialReplay.Id == bCommercialRecovered.Id && bCommercialReplay.Replayed,
                "B commercial approval or original command changed on Stop/Resume.");
            await SaveReceiptCheckpoint("24-b01c-commercial-resume", new { bCommercialResumed, bCommercialRecovered, bCommercialReplay, runId = run.Id });
            var journeyResumedCustody = await JourneyCustodyRead();
            var journeyResumedPosting = await JourneyPostingRead();
            var journeyResumedOpening = await JourneyOpeningRead();
            var journeyResumedLoadEffects = await JourneyEffects(journeyLoaded.SourceId);
            var journeyResumedDeliveryEffects = await JourneyEffects(journeyDelivered.SourceId);
            Ensure(journeyResumedCustody == expectedPostQaCustody && journeyResumedPosting == journeyPosting
                && journeyResumedOpening == journeyOpeningRow
                && journeyResumedLoadEffects.SequenceEqual(expectedLoadEffects)
                && journeyResumedDeliveryEffects.SequenceEqual(expectedDeliveryEffects),
                "01C opening, delivery, custody, AR or ledger changed after Stop/Resume.");
            int openingReplayDeniedAfterRevocation = await ExpectOpeningStatus(C3 + "/open-a-vehicle", HttpStatusCode.Forbidden,
                journeyOriginal, active.ReceiverToken);
            int openingLookupDeniedAfterRevocation = await ExpectOpeningStatus(journeyLookupPath, HttpStatusCode.Forbidden, null, active.ReceiverToken);
            await SaveReceiptCheckpoint("22-01c-resume", new { journeyResumedCustody, journeyResumedPosting, journeyResumedOpening,
                journeyResumedLoadEffects, journeyResumedDeliveryEffects, expectedPostQaCustody,
                openingReplayDeniedAfterRevocation, openingLookupDeniedAfterRevocation, runId = run.Id });
            Ensure(await db.QuerySingleAsync<App03Warehouse>(new CommandDefinition(warehouseSql,
                warehouseScope, cancellationToken: ct)) == (expectedWarehouse with { CanEdit = false }),
                "Denied warehouse command changed the master or reopened editing.");
            await Expect(active, outcomeUrl, HttpStatusCode.Forbidden);
            await Expect(active, C4 + "/deliver", HttpStatusCode.Forbidden, delivery);
            await Expect(active, C1 + "/customers/save", HttpStatusCode.Forbidden,
                new C1CustomerInput(Guid.NewGuid(), null, null, "APP03-DENIED", "Denied"));
            var afterRevocation = await CapturePreservedRows(run);
            Ensure(revokedSnapshot.SequenceEqual(afterRevocation), "Resume or denied operations changed rows or grants.");

            Ensure(await db.ExecuteAsync("""
                UPDATE dbo.App03CommercialCheckerGrant SET IsActive=0
                WHERE TenantId=@Tenant AND ActorId=@Actor AND IsActive=1
                """, new { Tenant, Actor = App03CommercialRules.CheckerActor }) == 1,
                "Expected one active commercial checker grant.");
            await Expect(active, commercialApi, HttpStatusCode.Forbidden, token: active.CommercialCheckerToken);
            await Expect(active, commercialApi + "/commands/" + commercialApproval.CommandId,
                HttpStatusCode.Forbidden, token: active.CommercialCheckerToken);
            await Expect(active, commercialApi + "/approve", HttpStatusCode.Forbidden,
                commercialApproval, active.CommercialCheckerToken);
            revokedSnapshot = await CapturePreservedRows(run);
            await Stop();
            active = await Open("Resume");
            bool checkerGrant = await db.QuerySingleAsync<bool>("""
                SELECT IsActive FROM dbo.App03CommercialCheckerGrant WHERE TenantId=@Tenant AND ActorId=@Actor
                """, new { Tenant, Actor = App03CommercialRules.CheckerActor });
            Ensure(!checkerGrant, "Resume re-enabled a revoked commercial checker grant.");
            await Expect(active, commercialApi, HttpStatusCode.Forbidden, token: active.CommercialCheckerToken);
            await Expect(active, commercialApi + "/commands/" + commercialApproval.CommandId,
                HttpStatusCode.Forbidden, token: active.CommercialCheckerToken);
            await Expect(active, commercialApi + "/approve", HttpStatusCode.Forbidden,
                commercialApproval, active.CommercialCheckerToken);
            await Expect(active, bCommercialApi, HttpStatusCode.Forbidden, token: active.CommercialCheckerToken);
            await Expect(active, bCommercialApi + "/commands/" + bCommercialApproval.CommandId,
                HttpStatusCode.Forbidden, token: active.CommercialCheckerToken);
            await Expect(active, bCommercialApi + "/approve", HttpStatusCode.Forbidden,
                bCommercialApproval, active.CommercialCheckerToken);
            var afterCheckerResume = await CapturePreservedRows(run);
            Ensure(revokedSnapshot.SequenceEqual(afterCheckerResume), "Revoked checker Resume changed rows or grants.");
            await SaveReceiptCheckpoint("18-commercial-revoked-resume", new
            {
                commercialApproval.CommandId, checker = App03CommercialRules.CheckerActor,
                sqlGrantActive = checkerGrant, readStatus = 403, lookupStatus = 403, replayStatus = 403,
                before = revokedSnapshot, after = afterCheckerResume,
                bCommandId = bCommercialApproval.CommandId, bReadStatus = 403, bLookupStatus = 403, bReplayStatus = 403
            });
            await Stop();

            await VerifyAbruptExit(root, source, run.Id, ct);
            await Stop();
            var afterAbruptExit = await CapturePreservedRows(run);
            Ensure(revokedSnapshot.SequenceEqual(afterAbruptExit), "Abrupt launcher exit changed rows or grants.");
            await Reject(() => run.Remove(), "requires the APP-03 Remove");

            await foreign.Create(Tenant);
            foreignCreated = true;
            await Reject(() => App03DevSession.Run("Remove", root, source, foreign.Id), "manifest");
            await foreign.Verify(Tenant);
            await using var peer = new SqlConnection(run.Connection("tenant-b"));
            await peer.ExecuteAsync("UPDATE dbo.LocalApp03Session SET RunId=@Id", new { foreign.Id });
            try
            {
                await Reject(() => RunOperation("Remove"), "ownership");
                foreach (string tenant in DemoRun.Tenants) await run.Verify(tenant);
            }
            finally { await peer.ExecuteAsync("UPDATE dbo.LocalApp03Session SET RunId=@Id", new { run.Id }); }
            await VerifyMissingReadyTenant(run, () => RunOperation("Remove"));
            await RunOperation("Remove");
            removed = true;
            Ensure(!await run.Exists("tenant-a") && !await run.Exists("tenant-b") && !App03DevSession.HasManifest(run.Id),
                "Remove left an owned database or manifest.");
            await foreign.Verify(Tenant);
            await foreign.Remove();
            foreignCreated = false;

            string dir = Directory.CreateDirectory(Path.Combine(root, "TestResults", "app03-2", run.Id)).FullName;
            await File.WriteAllTextAsync(Path.Combine(dir, "session-review.json"), JsonSerializer.Serialize(new
            {
                status = "PASS", source, runId = run.Id, foreignRunId = foreign.Id, webOrigin, original = before,
                expectedAr, expectedCost, recovered, replayed, ar, orderStatus = order.Status,
                sku = new { expected = expectedSku, sql = skuSql, afterResume = skuAfterResume,
                    commandId = skuCommand.CommandId, recovered = skuRecovered, replayed = skuReplayed, peerRows = 0 },
                customerCatalog = new { expected = expectedCustomer, sql = persistedCustomer, afterResume = customerAfterResume,
                    commandId = customerCommand.CommandId, editCommandId = editCustomer.CommandId, recovered = customerRecovered,
                    replayed = customerReplayed, editReplayed, peerRows = 0, customerEffectsBefore, customerEffectsAfter },
                warehouseCatalog = new { expected = expectedWarehouse, sql = persistedWarehouse, afterResume = warehouseAfterResume,
                    commandId = warehouseCommand.CommandId, editCommandId = warehouseEdit.CommandId, recovered = warehouseRecovered,
                    replayed = warehouseReplayed, editReplayed = warehouseEditReplayed, peerRows = 0,
                    warehouseEffectsBefore, warehouseEffectsAfter },
                goodsReceipt = new { input = receipt, expected = new { quantity = 5, value = 60000 }, actual = receiptActual,
                    appliedReceipt, receiptRecovered, receiptReplay, receiptAfterResume, beforeReceipt, afterReceipt,
                    rollback = new { faultReceipt.CommandId, beforeFault, afterFault, afterFaultRetry, faultReplay },
                    concurrency = new { commands = new[] { concurrentA.CommandId, concurrentB.CommandId }, concurrentResults,
                        expected = new { quantity = 10, value = 124000, earlyLot = 5 }, actual = concurrentActual, afterConcurrent },
                    reserveLoad = new { inboundOrder, right = inboundRight.Id, reserveInput.CommandId, reserveReceiptResult,
                        reserveResult, heldLots = heldLots.Select(lot => new { lot.Code, lot.Quantity }).ToArray(),
                        afterReserve, reservedPool = new { reservedPool.OnHand, reservedPool.Allocated },
                        loadCommandId = loadInput.CommandId, loadResult, loadReceiptResult,
                        loaded = loaded.Select(lot => new { lot.Code, lot.Quantity, lot.Cost }).ToArray(),
                        afterLoad, loadedPool = new { loadedPool.OnHand, loadedPool.Allocated },
                        vehicleStock = new { vehicleStock.Quantity, vehicleStock.Cost }, ownerStock },
                    browser = new { proof = browserProof, actual = afterBrowser } },
                receiveOnly = new { readyBrowser, firstReady, secondReady, selfApplied, selfReplay, selfAfterResume },
                expectedDays, businessDays, tenantA, tenantB, seedVersion = App03DayBootstrap.Version,
                preservedRows = snapshot, revokedRows = revokedSnapshot,
                verified = new[] { "Stop and Resume at the same browser origin", "startup failure preserves rows", "old credential rejected",
                    "lost ACK lookup and replay", "revoked read/write/replay", "parent-only termination reaps both hosts",
                    "Stop from a standalone script without a checkout or build outputs",
                    "active, missing, or mismatched removal rejected", "isolated removal" }
            }, new JsonSerializerOptions { WriteIndented = true }), ct);
            Console.WriteLine($"APP-03.2 and APP-03.1b lifecycle PASS: {dir}");

            async Task<(Guid Order, C4DeliveryInput Delivery)> LoadOrder(Guid tripId)
            {
                var draft = await Post(C2 + "/drafts", new C2DraftInput(Guid.NewGuid(), customer.Id, tripId,
                    await SelectShipTo(), [new(sku.Id, 2)]));
                Guid id = draft.GetProperty("sourceId").GetGuid();
                await Post(C2 + "/confirm", new C2ConfirmInput(Guid.NewGuid(), id));
                var confirmed = (await Read<C2OrderView[]>(active, C2 + "/orders")).Single(row => row.Id == id);
                await Post(C2 + "/reserve", new C2ReserveInput(Guid.NewGuid(), id, confirmed.Lines.Single().LineId!.Value,
                    warehouse.Id, 2, confirmed.ConfirmSourceId!.Value));
                var right = (await Read<IdView[]>(active, C3 + $"/trips/{tripId}/rights", token: active.ReceiverToken)).Single();
                await Read<JsonElement>(active, C3 + "/load", new C3LoadInput(Guid.NewGuid(), tripId, [new(right.Id, 2, 2)]),
                    active.ReceiverToken);
                var line = (await Read<DeliveryLine[]>(active, C4 + $"/trips/{tripId}/lines")).Single();
                return (id, new C4DeliveryInput(Guid.NewGuid(), tripId, line.Id, line.ShipToVersion, 2));
            }

            async Task<Guid> SelectShipTo()
            {
                var selection = await Post(C1 + "/ship-to-selections", new C1SelectionInput(Guid.NewGuid(),
                    customer.Id, null, registered.Id, registered.Revision, null));
                return selection.GetProperty("id").GetGuid();
            }

            async Task RejectStaleTrip(string path, object input)
            {
                using var response = await Send(active, path, input, ct);
                var rejected = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
                Ensure(response.StatusCode == HttpStatusCode.UnprocessableEntity
                    && rejected.GetProperty("reasonCode").GetString() == "TRIP_BUSINESS_DATE_MISMATCH",
                    $"{path} used the previous business day's trip.");
            }

            async Task<JsonElement> Post(string path, object input) =>
                await Read<JsonElement>(active, path, input);
        }
        finally
        {
            try
            {
                if (hostTask is { IsCompleted: false }) await Stop();
                if (!removed && App03DevSession.HasManifest(run.Id)) await RunOperation("Remove");
                else if (!removed && await run.Exists("tenant-b"))
                    await run.Remove(app03Session: true, allowUnbound: true);
            }
            finally
            {
                if (foreignCreated) await foreign.Remove();
            }
        }

        Task RunOperation(string operation) => App03DevSession.Run(operation, root, source, run.Id);
        Task Advance(DateOnly date) =>
            App03DevSession.Run("NextDay", root, source, run.Id, businessDate: date, settlement: true, finance: true);

        async Task<App03DevHost> Open(string operation)
        {
            var ready = new TaskCompletionSource<App03DevHost>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostTask = App03DevSession.Run(operation, root, source, run.Id, host =>
            {
                ready.SetResult(host);
                return Task.CompletedTask;
            }, settlement: true, finance: true);
            if (await Task.WhenAny(ready.Task, hostTask).WaitAsync(ct) == hostTask) await hostTask;
            return await ready.Task.WaitAsync(ct);
        }

        async Task Stop()
        {
            await StopUsingScript(Path.Combine(root, "scripts", "Run-App03Dev.ps1"), run.Id, ct);
            if (hostTask is not null) await hostTask;
        }

        async Task<T> Read<T>(App03DevHost host, string path, object? input = null, string? token = null)
        {
            using var response = await Send(host, path, input, ct, token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"{path} returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(ct)}");
            return (await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct))!;
        }

        async Task ExpectWarehouseRejected(App03DevHost host, HttpStatusCode status, string code,
            App03WarehouseSave input, string token)
        {
            using var response = await Send(host, WarehouseCatalog + "/save", input, ct, token);
            Ensure(response.StatusCode == status,
                $"Warehouse {code} expected {(int)status}, actual {(int)response.StatusCode}.");
            var outcome = await response.Content.ReadFromJsonAsync<C1Outcome>(cancellationToken: ct);
            Ensure(outcome is not null && outcome.HttpStatus == (int)status && outcome.Code == code
                && outcome.Id is null && !outcome.Replayed, $"Warehouse rejection differs: {code}.");
        }

        async Task Expect(App03DevHost host, string path, HttpStatusCode status, object? input = null, string? token = null)
        {
            using var response = await Send(host, path, input, ct, token);
            Ensure(response.StatusCode == status, $"{path} expected {(int)status}, actual {(int)response.StatusCode}.");
        }
    }

    private sealed record ReceiveOnlyProof(Guid Id, string ActorId, Guid CommandId, string SnapshotCode,
        decimal OpeningQuantity, decimal OpeningValue, decimal BaseStep, decimal Quantity, decimal Value,
        bool WarehouseActive, bool SkuActive, int Pools, int Rights, int SaleUnits, int Commands, int Effects, decimal LotQuantity);

    // The interrupted NextDay exercise deliberately toggles a peer VEHICLE,
    // advancing its RowVersion. Snapshot the complete WAREHOUSE subset instead
    // of dropping StockLocation coverage or ignoring warehouse RowVersion.
    private static async Task<DevF01Evidence.TableState[]> CapturePreservedRows(
        DemoRun run, IReadOnlyList<string>? tables = null)
    {
        var result = (await DevF01Evidence.Capture(run, tables ?? Tables)).ToList();
        foreach (string tenant in DemoRun.Tenants)
        {
            await using var db = new SqlConnection(run.Connection(tenant));
            string[] images = (await db.QueryAsync<string>("""
                SELECT (SELECT l.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES)
                FROM dbo.StockLocation l WHERE l.Kind='WAREHOUSE'
                """)).Order(StringComparer.Ordinal).ToArray();
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(images))));
            result.Add(new(tenant, "StockLocation:WAREHOUSE", images.LongLength, hash));
        }
        return result.ToArray();
    }

    private static Task StopUsingScript(string script, string runId, CancellationToken ct) =>
        RunScript(script, runId, ct, "Stop");

    internal static async Task RunScript(string script, string runId, CancellationToken ct, string action, params string[] arguments)
    {
        var start = new ProcessStartInfo("pwsh")
        {
            WorkingDirectory = Path.GetDirectoryName(script)!, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "-NoProfile", "-File", script, "-Action", action, "-RunId", runId }.Concat(arguments))
            start.ArgumentList.Add(arg);
        using var stop = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {action}.");
        var output = stop.StandardOutput.ReadToEndAsync(ct);
        var error = stop.StandardError.ReadToEndAsync(ct);
        try
        {
            await stop.WaitForExitAsync(ct);
            if (stop.ExitCode != 0)
                throw new InvalidOperationException($"{action} exited {stop.ExitCode}: {await output}\n{await error}");
            Console.Write(await output);
        }
        finally
        {
            if (!stop.HasExited)
            {
                stop.Kill(entireProcessTree: true);
                await stop.WaitForExitAsync();
            }
        }
    }

    private static async Task VerifyMissingReadyTenant(DemoRun run, Func<Task> remove)
    {
        const string tenant = "tenant-b";
        string original = run.Name(tenant);
        string temporary = new DemoRun(Guid.NewGuid().ToString("N")).Name(tenant);
        string manifest = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FmcgDms", "App03Dev", run.Id, "session.json");
        byte[] before = await File.ReadAllBytesAsync(manifest);
        var beforeRows = (await CapturePreservedRows(run)).Where(row => row.Tenant == Tenant).ToArray();
        await run.Verify(tenant, app03Session: true);
        await using var master = new SqlConnection(run.Connection());
        int databaseId = await master.QuerySingleAsync<int>("SELECT DB_ID(@original)", new { original });
        Ensure(await master.ExecuteScalarAsync<int?>("SELECT DB_ID(@temporary)", new { temporary }) is null,
            "Temporary scratch name already exists.");
        await master.ExecuteAsync($"ALTER DATABASE [{original}] MODIFY NAME = [{temporary}];");
        try
        {
            await Reject(remove, "missing tenant-b");
            await run.Verify(Tenant, app03Session: true);
            byte[] after = await File.ReadAllBytesAsync(manifest);
            Ensure(before.SequenceEqual(after), "Missing tenant changed the Ready manifest.");
        }
        finally
        {
            Ensure(await master.ExecuteScalarAsync<int?>("SELECT DB_ID(@temporary)", new { temporary }) == databaseId
                && !await run.Exists(tenant), "Cannot restore the verified tenant-b scratch name.");
            await master.ExecuteAsync($"ALTER DATABASE [{temporary}] MODIFY NAME = [{original}];");
        }
        await run.Verify(tenant, app03Session: true);
        var afterRows = (await CapturePreservedRows(run)).Where(row => row.Tenant == Tenant).ToArray();
        Ensure(beforeRows.SequenceEqual(afterRows), "Missing tenant changed tenant-a business rows.");
    }

    private static async Task VerifyAbruptExit(string root, string source, string runId, CancellationToken ct)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        };
        foreach (string arg in new[] { typeof(App03DevSessionEvidence).Assembly.Location, "App03SessionProbe", root, source, runId })
            start.ArgumentList.Add(arg);
        using var launcher = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the APP-03 host probe.");
        Process? api = null;
        Process? vite = null;
        try
        {
            const string marker = "APP-03 probe ready ";
            string? line;
            do { line = await launcher.StandardOutput.ReadLineAsync(ct); }
            while (line is not null && !line.StartsWith(marker, StringComparison.Ordinal));
            if (line is null) throw new InvalidOperationException("Probe exited before both hosts became ready.");
            var ids = line[marker.Length..].Split(' ');
            api = Process.GetProcessById(int.Parse(ids[0]));
            vite = Process.GetProcessById(int.Parse(ids[1]));
            launcher.Kill(entireProcessTree: false);
            await launcher.WaitForExitAsync(ct);
            await Task.WhenAll(api.WaitForExitAsync(ct), vite.WaitForExitAsync(ct)).WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        finally
        {
            await Reap(launcher);
            await Reap(api);
            await Reap(vite);
            api?.Dispose();
            vite?.Dispose();
        }

        static async Task Reap(Process? child)
        {
            if (child is null || child.HasExited) return;
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static Task<DeliveryState> ReadDelivery(SqlConnection db) => db.QuerySingleAsync<DeliveryState>("""
        SELECT d.Id AS DeliveryId,d.BusinessSourceId AS SourceId,d.AOrderId AS OrderId,d.BaseQuantity AS Quantity,a.OutstandingAmount AS Outstanding,
               d.CostAmount AS Cost,l.Code AS Lot
        FROM dbo.SaleDelivery d
        JOIN dbo.ReceivableOpenItem a ON a.TenantId=d.TenantId AND a.SaleDeliveryId=d.Id
        JOIN dbo.F03LotIssue i ON i.TenantId=d.TenantId AND i.DeliveryId=d.Id
        JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId
        """);

    private static async Task<string[]> ReadBusinessDays(SqlConnection db) => (await db.QueryAsync<string>("""
        SELECT CONCAT(t.Code,'|',CONVERT(char(10),t.BusinessDate,23),'|',CONVERT(char(10),d.BusinessDate,23),'|',
            CONVERT(char(10),a.DueBusinessDate,23),'|',p.PolicyVersion,'|',CONVERT(int,d.BaseQuantity),'|',
            f.GrossAmount,'|',CONVERT(int,d.CostAmount),'|',f.Currency,'|',l.Code,'|',CONVERT(char(10),l.ExpiresOn,23),
            '|',u.UomCode,'|',CONVERT(int,u.Factor),'|',d.InvoiceEligible)
        FROM dbo.SaleDelivery d
        JOIN dbo.Trip t ON t.TenantId=d.TenantId AND t.Id=d.TripId
        JOIN dbo.ReceivableOpenItem a ON a.TenantId=d.TenantId AND a.SaleDeliveryId=d.Id
        JOIN dbo.F03LotIssue i ON i.TenantId=d.TenantId AND i.DeliveryId=d.Id
        JOIN dbo.F03Lot l ON l.TenantId=i.TenantId AND l.Id=i.LotId
        JOIN dbo.F04DeliveryPricing f ON f.TenantId=d.TenantId AND f.DeliveryId=d.Id
        JOIN dbo.C2LinePolicy p ON p.TenantId=d.TenantId AND p.OrderLineId=d.AOrderLineId
        JOIN dbo.F03DraftQuantity u ON u.TenantId=d.TenantId AND u.DraftId=d.AOrderId AND u.LineNumber=1
        ORDER BY t.Code
        """)).ToArray();

    private static Task<DayBalance> ReadBalances(SqlConnection db) => db.QuerySingleAsync<DayBalance>("""
        SELECT (SELECT COUNT(*) FROM dbo.Trip) AS Trips, b.OnHandBaseQuantity AS Main, b.OnHandCostAmount AS MainCost,
               COALESCE((SELECT SUM(OutstandingAmount) FROM dbo.ReceivableOpenItem),0) AS Ar,
               (SELECT COUNT(*) FROM dbo.SaleDelivery) AS Deliveries
        FROM dbo.PhysicalStockBalance b
        JOIN dbo.StockLocation l ON l.TenantId=b.TenantId AND l.Id=b.StockLocationId
        JOIN dbo.Sku s ON s.TenantId=b.TenantId AND s.Id=b.SkuId
        WHERE l.Code=N'C2-MAIN' AND s.Code=N'R-05'
        """);

    private static async Task<HttpResponseMessage> Send(App03DevHost host, string path, object? input, CancellationToken ct, string? token = null)
    {
        using var request = new HttpRequestMessage(input is null ? HttpMethod.Get : HttpMethod.Post, host.WebUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? host.SourceToken);
        if (input is not null) request.Content = JsonContent.Create(input);
        return await host.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static async Task Reject(Func<Task> action, string message)
    {
        try { await action(); }
        catch (InvalidOperationException ex) when (ex.Message.Contains(message, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidOperationException($"Expected rejection mentioning {message}.");
    }

    private static void Ensure(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private sealed record DeliveryState(Guid DeliveryId, Guid SourceId, Guid OrderId, decimal Quantity, decimal Outstanding, decimal Cost, string Lot);
    private sealed record DayBalance(int Trips, decimal Main, decimal MainCost, decimal Ar, int Deliveries);
    private sealed record IdView(Guid Id);
    private sealed record DeliveryLine(Guid Id, int ShipToVersion);
    private sealed record JourneyCustody(decimal WarehouseQuantity, decimal WarehouseValue, decimal Pool, decimal Allocated,
        decimal? VehicleQuantity, decimal? VehicleValue, decimal? OpeningQuantity, decimal? OpeningValue, int LotOpenings);
    private sealed record JourneyOpeningRow(string SnapshotCode, decimal BaseQuantity, decimal CostAmount, Guid CommandRowId,
        string ActorId, string Status, string OutcomeCode, Guid TripId, string RoleCode);
    private sealed record JourneyManifest(Guid ManifestLineId, decimal Quantity, decimal Cost, string Lot, decimal LotQuantity);
    private sealed record JourneyEffect(string EffectKey, string LedgerKind, decimal QuantityDelta, decimal AmountDelta);
    private sealed record JourneyPosting(Guid DeliveryId, Guid SourceId, decimal Quantity, decimal Payable, decimal Cost,
        decimal OriginalAr, decimal Outstanding, DateTime BusinessDate, DateTime DueDate, string Status, string Lot,
        decimal LotQuantity, long GrossAmount);
    private sealed record QaLotProof(decimal MainQuantity, decimal MainValue, decimal Pool, decimal Allocated,
        decimal QaQuantity, decimal QaValue, int Received, int Approved, int Released, decimal? ReleasedCost);
    private sealed record PeerBStockProof(decimal Quantity, decimal Value, decimal Pool, decimal Allocated);
    private sealed record SalesLotProof(string Code, DateTime ExpiresOn, decimal Quantity);
    private sealed record SalesStockProof(decimal Quantity, decimal Value, decimal Pool, decimal Allocated,
        decimal OpeningQuantity, decimal OpeningValue, bool SkuActive, bool WarehouseActive, decimal Factor, decimal Step,
        decimal InitialQuantity, decimal InitialValue, int Rights, int FakeLotOpenings);

}
