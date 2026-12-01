using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;

if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
    throw new PlatformNotSupportedException("The predecessor proof is hosted Windows scratch CI only.");
if (args is not [var mode, var root, var source, var runId, var folder, var priorSource] ||
    mode is not ("prepare" or "upgrade") ||
    priorSource is not ("f9ee98ba6131096ffa23c196511e5fbd8694654a" or "2af0a91984d7d6420de43dc8df95b948d428dab6") ||
    !Guid.TryParseExact(runId, "N", out var nonce) || nonce.ToString("N") != runId)
    throw new ArgumentException("Expected prepare/upgrade, checkout, source SHA, new scratch RunId, evidence folder, pinned predecessor SHA.");
await new ReceiptUpgradeHarness(root, source, runId, folder, priorSource).Run(mode);

[SupportedOSPlatform("windows")]
internal sealed class ReceiptUpgradeHarness(string root, string source, string runId, string folder, string PriorSha)
{
    private bool Is01B => PriorSha == "2af0a91984d7d6420de43dc8df95b948d428dab6";
    private const string Goods = "/api/synthetic/app03/goods-receipts";
    private const string Skus = "/api/synthetic/app03/skus";
    private const string Customers = "/api/synthetic/app02c1/customers";
    private const string Warehouses = "/api/synthetic/app03/warehouses";
    private static readonly string[] Tenants = ["tenant-a", "tenant-b"];
    private static readonly string[] PreservedBase = ["Sku", "Customer", "StockLocation", "C1Command", "PhysicalStockOpening",
        "PhysicalStockBalance", "F03Lot", "F03LotOpening", "F03Unit", "StockPool", "StockRight", "BQuota",
        "App03GoodsReceipt", "App03GoodsReceiptLine", "BusinessSource", "BusinessSourceLine",
        "BusinessCommand", "LedgerEffect", "ReceivableOpenItem", "SaleDelivery"];
    private string[] Preserved => Is01B ? [.. PreservedBase, "App03ReceiptReadiness"] : PreservedBase;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Assembly demo = Assembly.Load("FmcgDms.Demo");
    private Func<object, Task>? observer;
    private object? demoRun;

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static Guid Id(JsonElement value) => value.GetProperty("id").GetGuid();
    private static decimal Decimal(JsonElement value, string key)
    {
        var field = value.GetProperty(key);
        return field.ValueKind == JsonValueKind.String
            ? decimal.Parse(field.GetString()!, CultureInfo.InvariantCulture) : field.GetDecimal();
    }

    private async Task<JsonElement> Manifest()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FmcgDms", "App03Dev", runId, "session.json");
        var manifest = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(path));
        Require(manifest.GetProperty("Ready").GetBoolean() && manifest.GetProperty("CreatedSource").GetString() == PriorSha,
            "Session manifest is not a ready predecessor session.");
        return manifest;
    }

    private async Task Save(string file, object data) =>
        await File.WriteAllTextAsync(Path.Combine(folder, file), JsonSerializer.Serialize(data, Web));

    internal async Task Run(string mode)
    {
        Directory.CreateDirectory(folder);
        string demoHash = Sha(Path.Combine(root, "src", "FmcgDms.Demo", "bin", "Release", "net10.0", "FmcgDms.Demo.dll"));
        string apiHash = Sha(Path.Combine(root, "src", "FmcgDms.Api", "bin", "Release", "net10.0", "FmcgDms.Api.dll"));
        Require(demoHash == Sha(demo.Location) && apiHash == Sha(typeof(App03SkuCreate).Assembly.Location),
            "Loaded runtime assemblies differ from the exact checkout build.");
        Require(demo.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.EndsWith("+" + source,
            StringComparison.Ordinal) == true, "Demo source identity mismatch.");
        if (mode == "prepare")
        {
            Require(source == PriorSha, "Unexpected predecessor SHA.");
            JsonElement prior = default;
            await Session("Start", async host =>
            {
                var skuCommand = new App03SkuCreate(Guid.NewGuid(), "GR-UPGRADE-SKU", "Upgrade SKU", "Chai");
                var customerCommand = new C1CustomerInput(Guid.NewGuid(), null, null, "GR-UPGRADE-CUST", "Upgrade customer");
                var warehouseCommand = new App03WarehouseSave(Guid.NewGuid(), null, null, "GR-UPGRADE-WH");
                var sku = await Http(host, Skus + "/create", skuCommand);
                var customer = await Http(host, Customers + "/save", customerCommand);
                var warehouse = await Http(host, Warehouses + "/save", warehouseCommand, warehouse: true);
                Applied(sku, false); Applied(customer, false); Applied(warehouse, false);
                var oldWarehouse = (await Http(host, Warehouses, warehouse: true)).EnumerateArray().Single(v => Id(v) == Id(warehouse));
                var oldPair = (await Http(host, Goods + "/catalog", warehouse: true)).GetProperty("pairs").EnumerateArray()
                    .Single(v => v.GetProperty("warehouseCode").GetString() == "C2-MAIN" && v.GetProperty("skuCode").GetString() == "R-05");
                var receipt = new App03ReceiptInput(Guid.NewGuid(), oldPair.GetProperty("warehouseId").GetGuid(),
                    "GR-UPGRADE-01A", "", true, [new(oldPair.GetProperty("skuId").GetGuid(), "1", "GR-UPGRADE-LOT-A", "2026-11-30", "10000")]);
                var posted = await Http(host, Goods + "/post", receipt, warehouse: true);
                Applied(posted, false);
                var detail = await Http(host, Goods + "/" + Id(posted), warehouse: true);
                var line = detail.GetProperty("lines")[0];
                Require(Decimal(line, "quantity") == 1 && Decimal(line, "amount") == 10000 &&
                    Decimal(line, "currentQuantity") == Decimal(oldPair, "quantity") + 1 &&
                    Decimal(line, "currentValue") == Decimal(oldPair, "value") + 10000,
                    "Predecessor 01A receipt Q/V differs.");
                JsonElement? receiveOnly = null;
                if (Is01B)
                {
                    // This API call is served by the separately built 01B predecessor,
                    // not the current assembly or a synthetic schema downgrade.
                    var readyCommand = new { commandId = Guid.NewGuid(), warehouseId = Id(warehouse),
                        warehouseVersion = oldWarehouse.GetProperty("version").GetString(),
                        skuId = Id(sku), baseUom = "Chai", step = "0.5", confirmedEmpty = true };
                    var ready = await Http(host, Goods + "/readiness", readyCommand, warehouse: true);
                    Applied(ready, false);
                    var inbound = new App03ReceiptInput(Guid.NewGuid(), Id(warehouse), "GR-UPGRADE-01B", "", true,
                        [new(Id(sku), "2.5", "GR-UPGRADE-LOT-B", "2026-11-30", "12000")]);
                    var inboundPosted = await Http(host, Goods + "/post", inbound, warehouse: true);
                    Applied(inboundPosted, false);
                    var state = await PairState(Id(warehouse), Id(sku));
                    Require(state == new StockProof(Id(ready), 0, 0, 2.5m, 30000m, 0, 0, 0, 0, 0, 1, 2.5m),
                        "Real 01B predecessor did not preserve receive-only custody.");
                    receiveOnly = JsonSerializer.SerializeToElement(new { readyCommand, ready, inbound, posted = inboundPosted, state }, Web);
                }
                prior = JsonSerializer.SerializeToElement(new { skuCommand, customerCommand, warehouseCommand,
                    sku, customer, warehouse, oldWarehouse, receipt, posted, detail, oldPair, receiveOnly }, Web);
            });
            var versions = await Versions();
            Require(versions.All(v => v.Contains(202611300001L) && v.Contains(202611300002L) == Is01B && !v.Contains(202611300003L)),
                "Predecessor migration profile differs from the pinned 01A/01B binary in both tenants.");
            await Save("predecessor.json", new { status = "PREDECESSOR_STOPPED", source, runId, demoHash, apiHash,
                versions, prior, manifest = await Manifest(), digest = await Capture(), workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT") });
            return;
        }

        var receiptBefore = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(Path.Combine(folder, "predecessor.json")));
        Require(receiptBefore.GetProperty("status").GetString() == "PREDECESSOR_STOPPED" &&
            receiptBefore.GetProperty("source").GetString() == PriorSha && receiptBefore.GetProperty("runId").GetString() == runId &&
            receiptBefore.GetProperty("workflowRunId").GetString() == Environment.GetEnvironmentVariable("GITHUB_RUN_ID") &&
            receiptBefore.GetProperty("workflowAttempt").GetString() == Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            "Predecessor receipt identity mismatch.");
        var priorManifest = receiptBefore.GetProperty("manifest");
        Require(JsonElement.DeepEquals(priorManifest, await Manifest()), "Predecessor manifest changed before Resume.");
        var old = receiptBefore.GetProperty("prior");
        var oldDigest = receiptBefore.GetProperty("digest");
        Require(JsonElement.DeepEquals(oldDigest, await Capture()), "Stopped predecessor rows changed before Resume.");
        var beforeVersions = await Versions();
        Require(JsonElement.DeepEquals(receiptBefore.GetProperty("versions"), JsonSerializer.SerializeToElement(beforeVersions, Web)),
            "Stopped predecessor migration history changed.");
        Guid skuId = Id(old.GetProperty("sku")), warehouseId = Id(old.GetProperty("warehouse"));
        JsonElement proof = default;
        await Session("Resume", async host =>
        {
            var manifest = await Manifest();
            Require(manifest.GetProperty("WebPort").GetInt32() == priorManifest.GetProperty("WebPort").GetInt32() &&
                new Uri(Property<string>(host, "WebUrl")).Port == priorManifest.GetProperty("WebPort").GetInt32(),
                "Resume changed the predecessor web origin.");
            var afterVersions = await Versions();
            long[] added = Is01B ? [202611300003L, 202611300004L] : [202611300002L, 202611300003L, 202611300004L];
            Require(beforeVersions.Zip(afterVersions).All(pair => pair.First.Concat(added).Order().SequenceEqual(pair.Second)),
                "Upgrade did not add exactly the expected receipt sidecars in both tenants.");
            Require(JsonElement.DeepEquals(oldDigest, await Capture()), "Resume changed historical rows or reseeded masters.");
            foreach (var (path, command, result, warehouse) in new[]
            {
                (Skus + "/create", "skuCommand", "sku", false),
                (Customers + "/save", "customerCommand", "customer", false),
                (Warehouses + "/save", "warehouseCommand", "warehouse", true),
                (Goods + "/post", "receipt", "posted", true)
            })
            {
                var replay = await Http(host, path, old.GetProperty(command), warehouse);
                Applied(replay, true);
                Require(Id(replay) == Id(old.GetProperty(result)), "Predecessor command replay changed identity.");
            }
            var priorDetail = await Http(host, Goods + "/" + Id(old.GetProperty("posted")), warehouse: true);
            Require(JsonElement.DeepEquals(old.GetProperty("detail"), priorDetail), "01A receipt detail changed on upgrade.");
            Require(JsonElement.DeepEquals(oldDigest, await Capture()), "Replay changed predecessor rows.");
            if (Is01B)
            {
                var priorPair = old.GetProperty("receiveOnly");
                var readyReplay = await Http(host, Goods + "/readiness", priorPair.GetProperty("readyCommand"), warehouse: true);
                var inboundReplay = await Http(host, Goods + "/post", priorPair.GetProperty("inbound"), warehouse: true);
                Applied(readyReplay, true); Applied(inboundReplay, true);
                Require(Id(readyReplay) == Id(priorPair.GetProperty("ready")) &&
                    Id(inboundReplay) == Id(priorPair.GetProperty("posted")), "01B source replay changed identity.");
                var unchanged = await PairState(warehouseId, skuId);
                Require(JsonElement.DeepEquals(priorPair.GetProperty("state"), JsonSerializer.SerializeToElement(unchanged, Web)),
                    "01B receipt or opening changed on real predecessor upgrade.");
                var precheck = (await Http(host, Goods + "/sales-readiness", warehouse: true)).GetProperty("pairs")
                    .EnumerateArray().Single(p => p.GetProperty("readinessId").GetGuid() == unchanged.Id);
                Require(precheck.GetProperty("status").GetString() == "PRECHECK_PASSED" &&
                    precheck.GetProperty("transitionId").ValueKind == JsonValueKind.Null &&
                    Decimal(precheck, "quantity") == 2.5m && Decimal(precheck, "value") == 30000m,
                    "Upgraded 01B pair is not correctly eligible for explicit A preparation.");
                foreach (string tenant in Tenants)
                {
                    await using var db = await Open(tenant);
                    Require(await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.App03SalesStockReady") == 0,
                        "Upgrade automatically promoted a receipt-only pair.");
                }
                Require(JsonElement.DeepEquals(oldDigest, await Capture()), "01B upgrade or replay changed historical rows.");
                proof = JsonSerializer.SerializeToElement(new { manifest, afterVersions, readyCommand = priorPair.GetProperty("readyCommand"),
                    ready = readyReplay, inbound = priorPair.GetProperty("inbound"), posted = inboundReplay, state = unchanged,
                    priorDetail, precheck }, Web);
                return;
            }
            var readyCommand = new { commandId = Guid.NewGuid(), warehouseId,
                warehouseVersion = old.GetProperty("oldWarehouse").GetProperty("version").GetString(),
                skuId, baseUom = "Chai", step = "0.5", confirmedEmpty = true };
            var ready = await Http(host, Goods + "/readiness", readyCommand, warehouse: true);
            Applied(ready, false);
            var inbound = new App03ReceiptInput(Guid.NewGuid(), warehouseId, "GR-UPGRADE-01B", "", true,
                [new(skuId, "2.5", "GR-UPGRADE-LOT-B", "2026-11-30", "12000")]);
            var posted = await Http(host, Goods + "/post", inbound, warehouse: true);
            Applied(posted, false);
            var state = await PairState(warehouseId, skuId);
            Require(state == new StockProof(Id(ready), 0, 0, 2.5m, 30000m, 0, 0, 0, 0, 0, 1, 2.5m),
                "01B receipt on predecessor masters violated opening, custody or sales fences.");
            proof = JsonSerializer.SerializeToElement(new { manifest, afterVersions, readyCommand, ready, inbound, posted, state, priorDetail }, Web);
        });

        var stoppedDigest = await Capture();
        foreach (string table in Preserved)
        {
            var beforePeer = oldDigest.EnumerateArray().Single(v => v.GetProperty("tenant").GetString() == "tenant-b" && v.GetProperty("table").GetString() == table);
            var afterPeer = stoppedDigest.EnumerateArray().Single(v => v.GetProperty("tenant").GetString() == "tenant-b" && v.GetProperty("table").GetString() == table);
            Require(JsonElement.DeepEquals(beforePeer, afterPeer), "Peer changed on upgrade or receipt: " + table);
        }
        await Session("Resume", async host =>
        {
            var posted = proof.GetProperty("posted");
            var detail = await Http(host, Goods + "/" + Id(posted), warehouse: true);
            var line = detail.GetProperty("lines")[0];
            Require(Decimal(line, "currentQuantity") == 2.5m && Decimal(line, "currentValue") == 30000m &&
                Id(detail.GetProperty("header")) == Id(posted), "01B source or balance did not survive Resume.");
            Require(JsonElement.DeepEquals(proof.GetProperty("state"), JsonSerializer.SerializeToElement(await PairState(warehouseId, skuId), Web)),
                "01B SQL facts changed after Resume.");
        });
        Require(JsonElement.DeepEquals(stoppedDigest, await Capture()), "Second Resume changed preserved rows.");
        JsonElement? negativeMatrix = null;
        if (Is01B)
            await Session("Resume", async host => { negativeMatrix = await SalesReadinessNegatives(host); });
        await Save("upgrade-result.json", new { status = "UPGRADE_VERIFIED", source, priorSource = PriorSha, runId, demoHash, apiHash,
            beforeVersions, proof, oldDigest, stoppedDigest, negativeMatrix, workflowSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            sourceHeadSha = Environment.GetEnvironmentVariable("APP03_GR_SOURCE_HEAD_SHA"),
            workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT") });
    }

    // SR-02: deliberately inconsistent facts only in the separate hosted,
    // nonce-owned 01B upgrade scratch, after its preservation proof is complete.
    // Never disable constraints/triggers, update immutable source rows or target
    // the normal APP-03 journey. Each case creates its own independent pair.
    private sealed record NegativePair(Guid Readiness, Guid Warehouse, Guid Sku, Guid Receipt);

    private async Task<JsonElement> SalesReadinessNegatives(object host)
    {
        const string tenant = "tenant-a";
        const string endpoint = Goods + "/sales-readiness";
        var cases = new List<object>();
        async Task<NegativePair> NewPair(string suffix, Guid? sharedWarehouse = null)
        {
            var sku = await Http(host, Skus + "/create",
                new App03SkuCreate(Guid.NewGuid(), "SR-NEG-" + suffix, "SR negative " + suffix, "EA"));
            Applied(sku, false);
            Guid warehouse;
            if (sharedWarehouse.HasValue) warehouse = sharedWarehouse.Value;
            else
            {
                var saved = await Http(host, Warehouses + "/save",
                    new App03WarehouseSave(Guid.NewGuid(), null, null, "SR-NEG-" + suffix), warehouse: true);
                Applied(saved, false);
                warehouse = Id(saved);
            }
            var master = (await Http(host, Warehouses, warehouse: true)).EnumerateArray().Single(v => Id(v) == warehouse);
            var ready = await Http(host, Goods + "/readiness", new
            {
                commandId = Guid.NewGuid(), warehouseId = warehouse, warehouseVersion = master.GetProperty("version").GetString(),
                skuId = Id(sku), baseUom = "EA", step = "1", confirmedEmpty = true
            }, warehouse: true);
            Applied(ready, false);
            var receipt = await Http(host, Goods + "/post",
                new App03ReceiptInput(Guid.NewGuid(), warehouse, "SR-NEG-" + suffix, "", true,
                    [new(Id(sku), "2", "SR-NEG-" + suffix, "2026-11-30", "10000")]), warehouse: true);
            Applied(receipt, false);
            return new(Id(ready), warehouse, Id(sku), Id(receipt));
        }

        async Task<JsonElement> ReadPair(NegativePair pair) =>
            (await Http(host, endpoint, warehouse: true)).GetProperty("pairs").EnumerateArray()
                .Single(v => v.GetProperty("readinessId").GetGuid() == pair.Readiness);

        foreach (var (name, expectedReason) in new[]
        {
            ("VERSION", "RECEIVE_PAIR_INVALID"), ("VALUE", "Q_V_MISMATCH"),
            ("LOT", "LOT_MISMATCH"), ("EXTRA", "LEDGER_MISMATCH"),
            ("STEP", "PROFILE_MISMATCH"), ("EXPIRED", "EXPIRED_LOT"),
            ("MULTI", "PAIR_NOT_ISOLATED")
        })
        {
            var pair = await NewPair(name);
            var valid = await ReadPair(pair);
            Require(valid.GetProperty("status").GetString() == "PRECHECK_PASSED", "Negative control was not initially valid: " + name);
            if (name == "MULTI") await NewPair("MULTI-OTHER", pair.Warehouse);
            else
            {
                // Open() verifies instance, scratch database, tenant marker and nonce.
                await using var db = await Open(tenant);
                await db.OpenAsync();
                await using var tx = (SqlTransaction)await db.BeginTransactionAsync();
                var args = new { Tenant = tenant, Location = pair.Warehouse, pair.Sku, Source = pair.Receipt,
                    Lot = Guid.NewGuid(), Line = Guid.NewGuid(), Effect = Guid.NewGuid(),
                    LotCode = "SR-NEG-INJECT-" + name, Expiry = name == "EXPIRED" ? new DateTime(2000, 1, 1) : new DateTime(2026, 11, 30),
                    Step = name == "STEP" ? 2m : 1m };
                if (name == "VERSION")
                    Require(await db.ExecuteAsync("""
                        UPDATE dbo.StockLocation SET Code=Code WHERE TenantId=@Tenant AND Id=@Location
                        """, args, tx) == 1, "Version tamper target missing.");
                else if (name == "VALUE")
                    Require(await db.ExecuteAsync("""
                        UPDATE dbo.PhysicalStockBalance SET OnHandCostAmount=OnHandCostAmount+1
                        WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku
                        """, args, tx) == 1, "Balance tamper target missing.");
                else if (name == "LOT")
                    Require(await db.ExecuteAsync("""
                        INSERT dbo.F03LotOpening(TenantId,LotId,LocationId,Quantity)
                        SELECT TenantId,LotId,LocationId,1 FROM dbo.App03GoodsReceiptLine
                        WHERE TenantId=@Tenant AND SourceId=@Source AND LocationId=@Location AND SkuId=@Sku
                        """, args, tx) == 1, "Lot tamper target missing.");
                else
                {
                    // Use matching source-line FKs and an extra receipt-in effect.
                    // EXTRA has an effect without a corresponding inbound line.
                    // STEP/EXPIRED balance the extra fact exactly so the intended
                    // profile or expiry predicate, not merely Q/V, must deny it.
                    await db.ExecuteAsync("""
                        INSERT dbo.BusinessSourceLine(Id,TenantId,BusinessSourceId,LineNumber,SkuId,BaseQuantity,Amount)
                        VALUES(@Line,@Tenant,@Source,2,@Sku,1,10000);
                        INSERT dbo.LedgerEffect(Id,TenantId,BusinessSourceLineId,EffectKey,LedgerKind,CustomerId,SkuId,StockLocationId,QuantityDelta,AmountDelta)
                        VALUES(@Effect,@Tenant,@Line,'RECEIPT-IN','PHYSICAL_STOCK',NULL,@Sku,@Location,1,10000);
                        """, args, tx);
                    if (name != "EXTRA")
                        await db.ExecuteAsync("""
                            INSERT dbo.F03Lot(TenantId,Id,SkuId,Code,ExpiresOn) VALUES(@Tenant,@Lot,@Sku,@LotCode,@Expiry);
                            INSERT dbo.App03GoodsReceiptLine(TenantId,SourceId,SourceLineId,LineNumber,SkuId,LocationId,LotId,BaseUom,BaseStep,Quantity,UnitCost,Amount)
                            VALUES(@Tenant,@Source,@Line,2,@Sku,@Location,@Lot,'EA',@Step,1,10000,10000);
                            UPDATE dbo.PhysicalStockBalance SET OnHandBaseQuantity=OnHandBaseQuantity+1,OnHandCostAmount=OnHandCostAmount+10000
                            WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku;
                            IF @@ROWCOUNT<>1 THROW 51297, 'SR negative balance target missing.', 1;
                            """, args, tx);
                }
                await tx.CommitAsync();
            }

            var before = await Capture(includeSalesReadiness: true);
            var row = await ReadPair(pair);
            Require(row.GetProperty("status").GetString() == "BLOCKED" &&
                row.GetProperty("reasons").EnumerateArray().Any(r => r.GetString() == expectedReason) &&
                row.GetProperty("transitionId").ValueKind == JsonValueKind.Null, "SR-02 expected reason missing: " + name);
            Require(JsonElement.DeepEquals(before, await Capture(includeSalesReadiness: true)), "Negative precheck mutated SQL: " + name);
            Guid commandId = Guid.NewGuid();
            var command = new { commandId, readinessId = pair.Readiness, warehouseId = pair.Warehouse, skuId = pair.Sku,
                warehouseVersion = row.GetProperty("warehouseVersion").GetString(),
                expectedQuantity = row.GetProperty("quantity").GetString(), expectedValue = row.GetProperty("value").GetString(),
                confirmed = true };
            var outcome = await Http(host, endpoint, command, warehouse: true, expectedStatus: 409);
            Require(outcome.GetProperty("httpStatus").GetInt32() == 409 &&
                outcome.GetProperty("code").GetString() == "SALES_READY_BLOCKED" &&
                outcome.GetProperty("id").ValueKind == JsonValueKind.Null, "SR-02 writer failed to deny: " + name);
            var after = await Capture(includeSalesReadiness: true);
            static bool IsLocalCommand(JsonElement x) => x.GetProperty("tenant").GetString() == "tenant-a" &&
                x.GetProperty("table").GetString() == "C1Command";
            var a = before.EnumerateArray().Where(x => !IsLocalCommand(x)).ToArray();
            var b = after.EnumerateArray().Where(x => !IsLocalCommand(x)).ToArray();
            Require(a.Length == b.Length && a.Zip(b).All(x => JsonElement.DeepEquals(x.First, x.Second)),
                "Rejected promotion changed domain or peer rows: " + name);
            Require(after.EnumerateArray().Single(IsLocalCommand).GetProperty("rows").GetInt64() ==
                before.EnumerateArray().Single(IsLocalCommand).GetProperty("rows").GetInt64() + 1,
                "Expected exactly one durable rejection: " + name);
            await using (var db = await Open(tenant))
                Require(await db.ExecuteScalarAsync<int>("""
                    SELECT COUNT(*) FROM dbo.C1Command WHERE TenantId=@Tenant AND CommandId=@CommandId
                        AND Kind='GR_A_STOCK_READY' AND Code='SALES_READY_BLOCKED' AND HttpStatus=409 AND ResultId IS NULL
                    """, new { Tenant = tenant, CommandId = commandId }) == 1, "Durable denial missing: " + name);
            cases.Add(new { name, expectedReason, valid, row, command, outcome, before, after });
            await Save("sales-readiness-negatives.json", new { status = "INCOMPLETE",
                source, priorSource = PriorSha, runId, workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"), cases });
        }
        // A fabricated sidecar referencing the original GR_RECEIVE_READY command
        // (not an APPLIED promotion) must never admit a SKU or warehouse. Even a
        // deliberately inserted F03 opening cannot make this a legacy pair.
        var forged = await NewPair("LINEAGE");
        var forgedControl = await ReadPair(forged);
        Require(forgedControl.GetProperty("status").GetString() == "PRECHECK_PASSED", "Lineage control was not initially valid.");
        Guid forgedId = Guid.NewGuid();
        await using (var db = await Open(tenant))
        {
            await db.OpenAsync();
            await using var tx = (SqlTransaction)await db.BeginTransactionAsync();
            await db.ExecuteAsync("""
                INSERT dbo.App03SalesStockReady(TenantId,Id,ReadinessId,LocationId,SkuId,ActorId,CommandId,
                    WarehouseVersion,BaseUom,BaseStep,Quantity,CostAmount,BusinessDate,PreparedAtUtc)
                SELECT r.TenantId,@Id,r.Id,r.LocationId,r.SkuId,r.ActorId,r.CommandId,r.WarehouseVersion,r.BaseUom,r.BaseStep,
                    b.OnHandBaseQuantity,b.OnHandCostAmount,h.BusinessDate,SYSUTCDATETIME()
                FROM dbo.App03ReceiptReadiness r JOIN dbo.PhysicalStockBalance b
                    ON b.TenantId=r.TenantId AND b.StockLocationId=r.LocationId AND b.SkuId=r.SkuId
                JOIN dbo.App03GoodsReceipt h ON h.TenantId=r.TenantId AND h.SourceId=@Receipt
                WHERE r.TenantId=@Tenant AND r.Id=@Readiness;
                IF @@ROWCOUNT<>1 THROW 51297, 'SR forged lineage fixture missing.', 1;
                INSERT dbo.F03Unit(TenantId,SkuId,UomCode,Factor,Step) VALUES(@Tenant,@Sku,'EA',1,1);
                INSERT dbo.StockPool(TenantId,StockLocationId,SkuId,OnHandBaseQuantity,AllocatedBaseQuantity)
                VALUES(@Tenant,@Location,@Sku,2,0);
                INSERT dbo.F03LotOpening(TenantId,LotId,LocationId,Quantity)
                SELECT TenantId,LotId,LocationId,1 FROM dbo.App03GoodsReceiptLine
                WHERE TenantId=@Tenant AND SourceId=@Receipt AND LocationId=@Location AND SkuId=@Sku;
                UPDATE dbo.Sku SET IsActive=1 WHERE TenantId=@Tenant AND Id=@Sku;
                UPDATE dbo.StockLocation SET IsActive=1 WHERE TenantId=@Tenant AND Id=@Location;
                """, new { Tenant = tenant, Id = forgedId, forged.Readiness, Location = forged.Warehouse, forged.Sku, forged.Receipt }, tx);
            await tx.CommitAsync();
        }
        var forgedBefore = await Capture(includeSalesReadiness: true);
        var forgedRow = await ReadPair(forged);
        Require(forgedRow.GetProperty("status").GetString() == "BLOCKED" &&
            forgedRow.GetProperty("reasons").EnumerateArray().Any(r => r.GetString() == "PROMOTED_PAIR_INVALID"),
            "Forged transition was accepted by precheck.");
        var saleCatalog = await Http(host, "/api/synthetic/app02c2/catalog");
        bool saleSkuAdmitted = saleCatalog.GetProperty("skus").EnumerateArray().Any(x => Id(x) == forged.Sku);
        bool saleWarehouseAdmitted = saleCatalog.GetProperty("warehouses").EnumerateArray().Any(x => Id(x) == forged.Warehouse);
        bool saleUnitAdmitted = saleCatalog.GetProperty("units").EnumerateArray().Any(x => x.GetProperty("skuId").GetGuid() == forged.Sku);
        bool receiptAdmitted = (await Http(host, Goods + "/catalog", warehouse: true)).GetProperty("pairs").EnumerateArray()
            .Any(x => x.GetProperty("skuId").GetGuid() == forged.Sku && x.GetProperty("warehouseId").GetGuid() == forged.Warehouse);
        Require(!saleSkuAdmitted && !saleWarehouseAdmitted && !saleUnitAdmitted && !receiptAdmitted, "Forged transition escaped a catalog fence.");
        var forgedAfter = await Capture(includeSalesReadiness: true);
        Require(JsonElement.DeepEquals(forgedBefore, forgedAfter), "Lineage catalog reads mutated domain facts.");
        cases.Add(new { name = "LINEAGE", expectedReason = "PROMOTED_PAIR_INVALID", valid = forgedControl, row = forgedRow,
            forgedId, saleSkuAdmitted, saleWarehouseAdmitted, saleUnitAdmitted, receiptAdmitted, before = forgedBefore, after = forgedAfter });
        await Save("sales-readiness-negatives.json", new { status = "PASS", source, priorSource = PriorSha, runId,
            workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"), cases });
        return JsonSerializer.SerializeToElement(new { status = "PASS", cases }, Web);
    }

    private static void Applied(JsonElement outcome, bool replay)
    {
        Require(outcome.GetProperty("code").GetString() == "APPLIED" && Id(outcome) != Guid.Empty &&
            outcome.GetProperty("replayed").GetBoolean() == replay, "Expected payload-bound APPLIED outcome.");
    }

    private async Task Session(string action, Func<object, Task> callback)
    {
        observer = callback;
        var type = demo.GetType("FmcgDms.Demo.App03DevSession", throwOnError: true)!;
        var method = type.GetMethod("Run", BindingFlags.Static | BindingFlags.NonPublic)!;
        var parameters = method.GetParameters();
        object?[] values = parameters.Select(p => p.DefaultValue).ToArray();
        values[0] = action; values[1] = root; values[2] = source; values[3] = runId;
        // The host record is internal to each separately built Demo assembly.
        // Construct the exact closed Func<App03DevHost, Task>, rather than relying
        // on name-based delegate binding to Observe(object).
        Type observerType = parameters[4].ParameterType;
        Require(observerType.IsGenericType && observerType.GetGenericTypeDefinition() == typeof(Func<,>) &&
            observerType.GenericTypeArguments[0] == demo.GetType("FmcgDms.Demo.App03DevHost", throwOnError: true) &&
            observerType.GenericTypeArguments[1] == typeof(Task), "Unexpected Demo observation seam.");
        var factory = typeof(ReceiptUpgradeHarness).GetMethod(nameof(TypedObserver),
            BindingFlags.Static | BindingFlags.NonPublic)!.MakeGenericMethod(observerType.GenericTypeArguments[0]);
        // Exercise the adapter with a harmless null sentinel before opening any
        // session; the probe never reaches the real observer or touches SQL.
        bool invoked = false;
        Func<object, Task> probe = _ => { invoked = true; return Task.CompletedTask; };
        var probeDelegate = (Delegate)factory.Invoke(null, [probe])!;
        Require(probeDelegate.GetType() == observerType, "Observer adapter type differs.");
        await (Task)probeDelegate.DynamicInvoke(new object?[] { null })!;
        Require(invoked, "Observer adapter did not dispatch.");
        values[4] = factory.Invoke(null, [new Func<object, Task>(Observe)]);
        foreach (string name in new[] { "settlement", "finance" })
            values[Array.FindIndex(parameters, p => p.Name == name)] = true;
        var task = (Task)method.Invoke(null, values)!;
        try { await task.WaitAsync(TimeSpan.FromMinutes(3)); }
        catch (TimeoutException)
        {
            if (EventWaitHandle.TryOpenExisting(@"Local\FmcgDms.APP03." + runId, out var stop))
            {
                using (stop) stop.Set();
            }
            await task.WaitAsync(TimeSpan.FromSeconds(15));
            throw;
        }
    }

    private static Func<T, Task> TypedObserver<T>(Func<object, Task> callback) where T : class =>
        host => callback(host);

    // The only test bridge: invoke the actual unmodified Demo Start/Resume with
    // its existing observation seam. No token is logged or stored in evidence.
    public async Task Observe(object host)
    {
        using var stop = EventWaitHandle.OpenExisting(@"Local\FmcgDms.APP03." + runId);
        try { await observer!(host); }
        finally { stop.Set(); }
    }

    private static T Property<T>(object host, string name) => (T)host.GetType().GetProperty(name)!.GetValue(host)!;
    private static async Task<JsonElement> Http(object host, string path, object? input = null, bool warehouse = false, int? expectedStatus = null)
    {
        var client = Property<HttpClient>(host, "Client");
        using var request = new HttpRequestMessage(input is null ? HttpMethod.Get : HttpMethod.Post,
            Property<string>(host, "WebUrl") + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Property<string>(host, warehouse ? "ReceiverToken" : "SourceToken"));
        if (input is not null) request.Content = JsonContent.Create(input);
        using var response = await client.SendAsync(request);
        Require(expectedStatus.HasValue ? (int)response.StatusCode == expectedStatus.Value : response.IsSuccessStatusCode,
            $"Predecessor/upgrade {path} returned {(int)response.StatusCode}.");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private object OwnedRun => demoRun ??= Activator.CreateInstance(demo.GetType("FmcgDms.Demo.DemoRun", true)!,
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [runId], CultureInfo.InvariantCulture)!;
    private async Task<SqlConnection> Open(string tenant)
    {
        var owned = OwnedRun;
        await (Task)owned.GetType().GetMethod("Verify")!.Invoke(owned, [tenant, true, false])!;
        return new SqlConnection((string)owned.GetType().GetMethod("Connection")!.Invoke(owned, [tenant])!);
    }
    private async Task<long[][]> Versions()
    {
        var result = new List<long[]>();
        foreach (string tenant in Tenants)
        {
            await using var db = await Open(tenant);
            result.Add((await db.QueryAsync<long>("SELECT Version FROM dbo.VersionInfo ORDER BY Version")).ToArray());
        }
        return result.ToArray();
    }
    private async Task<JsonElement> Capture(bool includeSalesReadiness = false)
    {
        foreach (string tenant in Tenants) { await using var verified = await Open(tenant); }
        var method = demo.GetType("FmcgDms.Demo.DevF01Evidence", true)!.GetMethod("Capture", BindingFlags.Static | BindingFlags.NonPublic)!;
        string[] tables = includeSalesReadiness
            ? [.. Preserved, "App03SalesStockReady", "AReservation", "F03LotHold", "C2CommercialPolicy", "F04PricePlan", "F04PlanQuote"]
            : Preserved;
        var task = (Task)method.Invoke(null, [OwnedRun, tables])!;
        await task;
        return JsonSerializer.SerializeToElement(task.GetType().GetProperty("Result")!.GetValue(task), Web);
    }

    private sealed record StockProof(Guid Id, decimal OpeningQuantity, decimal OpeningValue, decimal Quantity, decimal Value,
        int WarehouseActive, int SkuActive, int Pools, int Rights, int Units, int Effects, decimal LotQuantity);
    private async Task<StockProof> PairState(Guid location, Guid sku)
    {
        await using var db = await Open("tenant-a");
        return await db.QuerySingleAsync<StockProof>("""
            SELECT r.Id,o.BaseQuantity AS OpeningQuantity,o.CostAmount AS OpeningValue,
                b.OnHandBaseQuantity AS Quantity,b.OnHandCostAmount AS Value,
                CONVERT(int,w.IsActive) AS WarehouseActive,CONVERT(int,k.IsActive) AS SkuActive,
                (SELECT COUNT(*) FROM dbo.StockPool WHERE TenantId=r.TenantId AND StockLocationId=r.LocationId AND SkuId=r.SkuId) AS Pools,
                (SELECT COUNT(*) FROM dbo.StockRight WHERE TenantId=r.TenantId AND StockLocationId=r.LocationId AND SkuId=r.SkuId) AS Rights,
                (SELECT COUNT(*) FROM dbo.F03Unit WHERE TenantId=r.TenantId AND SkuId=r.SkuId) AS Units,
                (SELECT COUNT(*) FROM dbo.LedgerEffect WHERE TenantId=r.TenantId AND StockLocationId=r.LocationId AND SkuId=r.SkuId
                    AND LedgerKind='PHYSICAL_STOCK' AND EffectKey='RECEIPT-IN') AS Effects,
                (SELECT COALESCE(SUM(x.Quantity),0) FROM dbo.App03LotReceiptBasis x JOIN dbo.F03Lot l
                    ON l.TenantId=x.TenantId AND l.Id=x.LotId WHERE x.TenantId=r.TenantId AND x.LocationId=r.LocationId AND l.SkuId=r.SkuId) AS LotQuantity
            FROM dbo.App03ReceiptReadiness r JOIN dbo.PhysicalStockOpening o
                ON o.TenantId=r.TenantId AND o.StockLocationId=r.LocationId AND o.SkuId=r.SkuId
            JOIN dbo.PhysicalStockBalance b ON b.TenantId=r.TenantId AND b.StockLocationId=r.LocationId AND b.SkuId=r.SkuId
            JOIN dbo.StockLocation w ON w.TenantId=r.TenantId AND w.Id=r.LocationId
            JOIN dbo.Sku k ON k.TenantId=r.TenantId AND k.Id=r.SkuId
            WHERE r.TenantId='tenant-a' AND r.LocationId=@location AND r.SkuId=@sku
            """, new { location, sku });
    }
}
