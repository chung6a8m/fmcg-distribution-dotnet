using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// First positive persistent Owner slice. Actual ordinary host and public UI;
// no verifier flags, seed business rows, or B-lot-write admission.
internal static class B01E3OwnerPreparationEvidence
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] StartNames =
        ["sku", "warehouse", "customer", "selection", "readiness", "early", "late", "promotion", "proposal"];
    private sealed record Write(string Name, string Path, Guid CommandId, Guid Id, JsonElement Input, JsonElement Outcome);
    private sealed record BrowserStage(string RunId, string Phase, string Tenant, string BusinessDate,
        Write[] Writes, string[] Posts, JsonElement[] Reads, bool Completed);
    private sealed record DatabaseIdentity(string Name, int DatabaseId, DateTime CreatedAt, string Owner,
        string Nonce, string Tenant, string SessionRunId, string BoundTenant);
    private sealed record Stage(string Phase, string BusinessDate, string Origin, int ApiPid, int VitePid,
        int[] OldCredentialStatuses, DatabaseIdentity[] BeforeDatabases, DatabaseIdentity[] AfterDatabases,
        BrowserStage[] Browser, JsonElement[] Sql, bool ApiExited, bool ViteExited);

    internal static async Task Run(string root, string source)
    {
        var run = new DemoRun(Guid.NewGuid().ToString("N"));
        string folder = Directory.CreateDirectory(Path.Combine(root, "TestResults", "b01e3-owner-preparation", run.Id)).FullName;
        string script = Path.Combine(root, "scripts", "Run-App03Dev.ps1");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var ct = deadline.Token;
        Task? hostTask = null;
        var stages = new List<Stage>();
        string[] oldTokens = [];
        bool completed = false, removed = false;
        Exception? originalFailure = null;
        try
        {
            await Phase("start", "Start", "2026-11-23");
            await Phase("resume", "Resume", "2026-11-23");
            await App03DevSessionEvidence.RunScript(script, run.Id, ct, "NextDay", "-BusinessDate", "2026-11-24");
            await Phase("next-day", "Resume", "2026-11-24");
            Require(stages.Count == 3, "Missing positive preparation phase.");
            completed = true;
        }
        catch (Exception ex)
        {
            originalFailure = ex;
            throw;
        }
        finally
        {
            try
            {
                if (hostTask is { IsCompleted: false }) await Stop();
                if (App03DevSession.HasManifest(run.Id))
                    await App03DevSession.Run("Remove", root, source, run.Id);
                removed = !App03DevSession.HasManifest(run.Id)
                    && !await run.Exists("tenant-a") && !await run.Exists("tenant-b");
            }
            catch (Exception cleanup) when (originalFailure is not null)
            {
                Console.Error.WriteLine("Owner preparation secondary cleanup: " + cleanup.GetType().Name);
            }
            finally
            {
                try
                {
                    await Publish("preparation-review.json", new
                    {
                        schema = "B01E3_OWNER_PREPARATION_V1", source,
                        sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
                        workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                        workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                        runId = run.Id, status = completed && removed ? "CAPTURE_COMPLETE" : "INCOMPLETE_OR_FAILED",
                        ownerLotWriteAdmission = "DISABLED", integratedLotJourney = "NOT_VERIFIED",
                        stages, removed
                    });
                }
                catch (Exception export) when (originalFailure is not null)
                {
                    Console.Error.WriteLine("Owner preparation secondary export: " + export.GetType().Name);
                }
            }
        }
        Require(completed && removed, "Positive preparation or owned cleanup incomplete.");

        async Task Publish(string name, object payload)
        {
            string target = Path.Combine(folder, name);
            await File.WriteAllTextAsync(target + ".pending", JsonSerializer.Serialize(payload, Json));
            File.Move(target + ".pending", target, overwrite: true);
        }

        async Task<App03DevHost> Open(string operation)
        {
            var ready = new TaskCompletionSource<App03DevHost>(TaskCreationOptions.RunContinuationsAsynchronously);
            hostTask = App03DevSession.Run(operation, root, source, run.Id, host =>
            {
                ready.SetResult(host);
                return Task.CompletedTask;
            }, settlement: true, finance: true, successor: true);
            if (await Task.WhenAny(ready.Task, hostTask).WaitAsync(ct) == hostTask) await hostTask;
            return await ready.Task.WaitAsync(ct);
        }

        async Task Stop()
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await App03DevSessionEvidence.RunScript(script, run.Id, cleanup.Token, "Stop");
            if (hostTask is not null) await hostTask.WaitAsync(cleanup.Token);
            hostTask = null;
        }

        async Task Phase(string phase, string operation, string date)
        {
            var host = await Open(operation);
            using var api = Process.GetProcessById(host.ApiPid);
            using var vite = Process.GetProcessById(host.VitePid);
            var oldStatuses = new List<int>();
            foreach (string token in oldTokens)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, host.WebUrl + "/api/synthetic/app03/session");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await host.Client.SendAsync(request, ct);
                oldStatuses.Add((int)response.StatusCode);
                Require(response.StatusCode == HttpStatusCode.Unauthorized, "Old process credential accepted.");
            }
            oldTokens = [host.SourceToken, host.PeerToken,
                host.CommercialCheckerToken ?? throw new InvalidOperationException("Missing A checker."),
                host.PeerCommercialCheckerToken ?? throw new InvalidOperationException("Missing B checker.")];
            var before = await Databases();
            if (stages.Count != 0)
            {
                var previous = stages[^1];
                Require(previous.ApiPid != host.ApiPid && previous.VitePid != host.VitePid &&
                    previous.Origin == host.WebUrl && previous.AfterDatabases.SequenceEqual(before),
                    "Resume changed origin/database or reused host process.");
            }
            var start = new ProcessStartInfo("node")
            {
                WorkingDirectory = Path.Combine(root, "web"), UseShellExecute = false, CreateNoWindow = true
            };
            foreach (string arg in new[] { "node_modules/@playwright/test/cli.js", "test", "--config", "playwright.b01e3-owner-preparation.config.ts" })
                start.ArgumentList.Add(arg);
            start.Environment["APP02C1_WEB_URL"] = host.WebUrl;
            start.Environment["APP02C1_RUN_ID"] = run.Id;
            start.Environment["B01E3_OWNER_PHASE"] = phase;
            start.Environment["B01E3_OWNER_DATE"] = date;
            start.Environment["B01E3_OWNER_DIR"] = folder;
            start.Environment["B01E3_OWNER_A"] = oldTokens[0];
            start.Environment["B01E3_OWNER_B"] = oldTokens[1];
            start.Environment["B01E3_OWNER_CHECKER_A"] = oldTokens[2];
            start.Environment["B01E3_OWNER_CHECKER_B"] = oldTokens[3];
            using (var browser = Process.Start(start) ?? throw new InvalidOperationException("Chromium runner did not start."))
            {
                try
                {
                    await browser.WaitForExitAsync(ct);
                    Require(browser.ExitCode == 0, "Owner preparation Chromium failed: " + phase);
                }
                finally
                {
                    if (!browser.HasExited)
                    {
                        browser.Kill(entireProcessTree: true);
                        await browser.WaitForExitAsync();
                    }
                }
            }

            var browserRows = await Task.WhenAll(DemoRun.Tenants.Select(tenant => ReadBrowser(phase, tenant, date)));
            var originals = new Dictionary<string, Write[]>();
            foreach (string tenant in DemoRun.Tenants)
            {
                var first = await ReadBrowser("start", tenant, "2026-11-23");
                var approval = phase == "start" ? Array.Empty<Write>() :
                    (await ReadBrowser("resume", tenant, "2026-11-23")).Writes;
                originals.Add(tenant, [.. first.Writes, .. approval]);
            }
            Require(originals.Values.SelectMany(x => x).Select(w => w.Id).Distinct().Count() ==
                originals.Values.Sum(x => x.Length), "Result identities reused.");
            Require(originals.Values.SelectMany(x => x).Select(w => w.CommandId).Distinct().Count() ==
                originals.Values.Sum(x => x.Length), "Command identities reused.");
            await Stop();
            Require(api.HasExited && vite.HasExited, "Stop left host processes.");
            var after = await Databases();
            Require(before.SequenceEqual(after), "Stop changed database identities.");
            var sql = new List<JsonElement>();
            foreach (string tenant in DemoRun.Tenants)
            {
                string peer = tenant == "tenant-a" ? "tenant-b" : "tenant-a";
                var row = await ReadSql(tenant, originals[tenant], originals[peer]);
                sql.Add(row);
                await Publish(phase + "-" + tenant + "-sql.json", row);
            }
            var result = new Stage(phase, date, host.WebUrl, host.ApiPid, host.VitePid, oldStatuses.ToArray(),
                before, after, browserRows, sql.ToArray(), api.HasExited, vite.HasExited);
            stages.Add(result);
            await Publish(phase + "-stage.json", result);
        }

        async Task<BrowserStage> ReadBrowser(string phase, string tenant, string date)
        {
            var value = JsonSerializer.Deserialize<BrowserStage>(
                await File.ReadAllTextAsync(Path.Combine(folder, phase + "-" + tenant + ".json"), ct), Json)
                ?? throw new InvalidOperationException("Missing browser receipt.");
            string[] expected = phase == "start" ? StartNames : phase == "resume" ? ["approval"] : [];
            Require(value.Completed && value.RunId == run.Id && value.Phase == phase &&
                value.Tenant == tenant && value.BusinessDate == date &&
                value.Writes.Select(w => w.Name).SequenceEqual(expected) &&
                value.Posts.SequenceEqual(value.Writes.Select(w => w.Path)) &&
                value.Writes.All(w => w.CommandId != Guid.Empty && w.Id != Guid.Empty),
                "Browser phase identity, writes or transport inventory mismatch.");
            return value;
        }

        async Task<DatabaseIdentity[]> Databases()
        {
            var rows = new List<DatabaseIdentity>();
            foreach (string tenant in DemoRun.Tenants)
            {
                await run.Verify(tenant, app03Session: true);
                await using var db = new SqlConnection(run.Connection(tenant));
                var row = await db.QuerySingleAsync<DatabaseIdentity>(new CommandDefinition("""
                    SELECT DB_NAME() AS Name,CAST(DB_ID() AS int) AS DatabaseId,d.create_date AS CreatedAt,
                        o.RunId AS Owner,m.Nonce,s.TenantId AS Tenant,s.RunId AS SessionRunId,b.TenantId AS BoundTenant
                    FROM sys.databases d CROSS JOIN dbo.LocalDemoOwner o CROSS JOIN dbo.App00ScratchMarker m
                    CROSS JOIN dbo.LocalApp03Session s CROSS JOIN dbo.AppTenantBinding b
                    WHERE d.database_id=DB_ID() AND b.Slot=1
                    """, cancellationToken: ct));
                Require(row.Name == run.Name(tenant) && row.Owner == run.Id && row.Nonce == run.Id &&
                    row.SessionRunId == run.Id && row.Tenant == tenant && row.BoundTenant == tenant,
                    "Database ownership/binding mismatch.");
                rows.Add(row);
            }
            Require(rows.Select(r => r.DatabaseId).Distinct().Count() == 2, "Tenant DBs must be distinct.");
            return rows.ToArray();
        }

        async Task<JsonElement> ReadSql(string tenant, Write[] own, Write[] peer)
        {
            await run.Verify(tenant, app03Session: true);
            await using var db = new SqlConnection(run.Connection(tenant));
            Guid Id(string name) => own.Single(w => w.Name == name).Id;
            Guid Other(string name) => peer.Single(w => w.Name == name).Id;
            var args = new
            {
                Tenant = tenant, Sku = Id("sku"), Warehouse = Id("warehouse"), Customer = Id("customer"),
                Selection = Id("selection"), Readiness = Id("readiness"), Promotion = Id("promotion"),
                Proposal = Id("proposal"), PeerSku = Other("sku"), PeerWarehouse = Other("warehouse"),
                PeerCustomer = Other("customer"), PeerSelection = Other("selection"),
                PeerProposal = Other("proposal"), C1Ids = own.Where(w => w.Name is not ("early" or "late")).Select(w => w.CommandId).ToArray(),
                PeerC1Ids = peer.Where(w => w.Name is not ("early" or "late")).Select(w => w.CommandId).ToArray(),
                PeerSources = new[] { Other("early"), Other("late") }
            };
            string text = await db.QuerySingleAsync<string>(new CommandDefinition("""
                SELECT (SELECT @Tenant AS tenant,
                  JSON_QUERY((SELECT Id AS id,Code AS code,BaseUom AS baseUom,IsActive AS active
                    FROM dbo.Sku WHERE TenantId=@Tenant AND Id=@Sku FOR JSON PATH)) AS sku,
                  JSON_QUERY((SELECT Id AS id,Code AS code,Kind AS kind,IsActive AS active,
                    CONVERT(varchar(16),CONVERT(binary(8),RowVersion),2) AS rowVersion
                    FROM dbo.StockLocation WHERE TenantId=@Tenant AND Id=@Warehouse FOR JSON PATH)) AS warehouse,
                  JSON_QUERY((SELECT Id AS id,Code AS code,IsActive AS active FROM dbo.Customer
                    WHERE TenantId=@Tenant AND Id=@Customer FOR JSON PATH)) AS customer,
                  JSON_QUERY((SELECT Id AS id,CustomerId AS customerId,ActorId AS actor,CommandId AS commandId,
                    Origin AS origin,Payload AS payload,CONVERT(varchar(64),PayloadHash,2) AS payloadHash
                    FROM dbo.C1ShipToSelection WHERE TenantId=@Tenant AND CustomerId=@Customer FOR JSON PATH)) AS selections,
                  JSON_QUERY((SELECT CommandId AS commandId,ActorId AS actor,Kind AS kind,ResultId AS resultId,
                    HttpStatus AS httpStatus,Code AS code,HashVersion AS hashVersion,CONVERT(varchar(64),RequestHash,2) AS hash
                    FROM dbo.C1Command WHERE TenantId=@Tenant AND CommandId IN @C1Ids ORDER BY CommandId FOR JSON PATH)) AS commands,
                  JSON_QUERY((SELECT Id AS id,LocationId AS warehouseId,SkuId AS skuId,ActorId AS actor,CommandId AS commandId,
                    BaseUom AS baseUom,BaseStep AS step FROM dbo.App03ReceiptReadiness
                    WHERE TenantId=@Tenant AND SkuId=@Sku FOR JSON PATH)) AS readiness,
                  JSON_QUERY((SELECT Id AS id,ReadinessId AS readinessId,LocationId AS warehouseId,SkuId AS skuId,
                    ActorId AS actor,CommandId AS commandId,BaseUom AS baseUom,BaseStep AS step,Quantity AS quantity,
                    CostAmount AS cost,CONVERT(varchar(10),BusinessDate,23) AS businessDate
                    FROM dbo.App03SalesStockReady WHERE TenantId=@Tenant AND SkuId=@Sku FOR JSON PATH)) AS promotion,
                  JSON_QUERY((SELECT l.SourceId AS sourceId,l.SourceLineId AS sourceLineId,l.LocationId AS warehouseId,
                    l.SkuId AS skuId,l.LotId AS lotId,f.Code AS lotCode,CONVERT(varchar(10),f.ExpiresOn,23) AS expiry,
                    l.Quantity AS quantity,l.UnitCost AS unitCost,l.Amount AS amount,l.BaseUom AS baseUom,l.BaseStep AS step,
                    s.SourceNumber AS sourceNumber,s.SourceKind AS sourceKind,s.ActorId AS actor,
                    c.CommandId AS commandId,c.Status AS status,c.OutcomeCode AS outcomeCode,
                    CONVERT(varchar(64),c.PayloadHash,2) AS commandHash,
                    CONVERT(varchar(10),r.BusinessDate,23) AS businessDate,
                    (SELECT COUNT(*) FROM dbo.LedgerEffect e WHERE e.TenantId=l.TenantId AND e.BusinessSourceLineId=l.SourceLineId) AS effectCount,
                    (SELECT COALESCE(SUM(e.QuantityDelta),0) FROM dbo.LedgerEffect e WHERE e.TenantId=l.TenantId
                      AND e.BusinessSourceLineId=l.SourceLineId AND e.EffectKey='RECEIPT-IN' AND e.LedgerKind='PHYSICAL_STOCK'
                      AND e.SkuId=l.SkuId AND e.StockLocationId=l.LocationId) AS ledgerQuantity,
                    (SELECT COALESCE(SUM(e.AmountDelta),0) FROM dbo.LedgerEffect e WHERE e.TenantId=l.TenantId
                      AND e.BusinessSourceLineId=l.SourceLineId AND e.EffectKey='RECEIPT-IN' AND e.LedgerKind='PHYSICAL_STOCK'
                      AND e.SkuId=l.SkuId AND e.StockLocationId=l.LocationId) AS ledgerAmount
                    FROM dbo.App03GoodsReceiptLine l JOIN dbo.App03GoodsReceipt r ON r.TenantId=l.TenantId AND r.SourceId=l.SourceId
                    JOIN dbo.F03Lot f ON f.TenantId=l.TenantId AND f.Id=l.LotId
                    JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.SourceId
                    JOIN dbo.BusinessCommand c ON c.TenantId=s.TenantId AND c.Id=s.BusinessCommandId
                    WHERE l.TenantId=@Tenant AND l.SkuId=@Sku ORDER BY f.ExpiresOn,f.Id FOR JSON PATH)) AS receipts,
                  JSON_QUERY((SELECT Id AS id,Code AS code,CONVERT(varchar(10),ExpiresOn,23) AS expiry
                    FROM dbo.F03Lot WHERE TenantId=@Tenant AND SkuId=@Sku ORDER BY ExpiresOn,Id FOR JSON PATH)) AS lots,
                  JSON_QUERY((SELECT StockLocationId AS warehouseId,OnHandBaseQuantity AS quantity,OnHandCostAmount AS cost
                    FROM dbo.PhysicalStockBalance WHERE TenantId=@Tenant AND SkuId=@Sku ORDER BY StockLocationId FOR JSON PATH)) AS physical,
                  JSON_QUERY((SELECT StockLocationId AS warehouseId,OnHandBaseQuantity AS quantity,AllocatedBaseQuantity AS allocated
                    FROM dbo.StockPool WHERE TenantId=@Tenant AND SkuId=@Sku ORDER BY StockLocationId FOR JSON PATH)) AS pool,
                  JSON_QUERY((SELECT UomCode AS uom,Factor AS factor,Step AS step
                    FROM dbo.F03Unit WHERE TenantId=@Tenant AND SkuId=@Sku ORDER BY UomCode FOR JSON PATH)) AS units,
                  JSON_QUERY((SELECT Id AS id,CustomerId AS customerId,Maker AS maker,CommandId AS commandId,
                    ExpectedVersion AS expectedVersion,Payload AS payload FROM dbo.App03CommercialProposal
                    WHERE TenantId=@Tenant AND CustomerId=@Customer ORDER BY Id FOR JSON PATH)) AS proposals,
                  JSON_QUERY((SELECT a.ProposalId AS proposalId,a.PlanId AS planId,a.Maker AS maker,a.Checker AS checker,
                    a.CommandId AS commandId,p.CustomerId AS customerId,p.Version AS version,p.TaxMode AS taxMode,
                    p.OrderDiscount AS discount,p.EvidenceRef AS evidenceRef
                    FROM dbo.App03CommercialApproval a JOIN dbo.F04PricePlan p ON p.TenantId=a.TenantId AND p.Id=a.PlanId
                    WHERE a.TenantId=@Tenant AND p.CustomerId=@Customer ORDER BY a.ProposalId FOR JSON PATH)) AS approvals,
                  JSON_QUERY((SELECT p.Id AS planId,q.Id AS quoteId,q.SkuId AS skuId,q.UnitPrice AS unitPrice,
                    q.TaxRate AS taxRate,q.DiscountPerUnit AS discount,q.TermsDays AS termsDays,q.CreditCap AS creditCap,
                    q.Decision AS decision,q.EvidenceRef AS evidenceRef
                    FROM dbo.F04PricePlan p JOIN dbo.F04PlanQuote pq ON pq.TenantId=p.TenantId AND pq.PlanId=p.Id
                    JOIN dbo.C2CommercialPolicy q ON q.TenantId=pq.TenantId AND q.Id=pq.PolicyId
                    WHERE p.TenantId=@Tenant AND p.CustomerId=@Customer ORDER BY q.Id FOR JSON PATH)) AS quotes,
                  (SELECT COUNT(*) FROM dbo.StockRight WHERE SkuId=@Sku) AS stockRights,
                  (SELECT COUNT(*) FROM dbo.TripManifestLine WHERE SkuId=@Sku) AS manifestLines,
                  (SELECT COUNT(*) FROM dbo.SaleDelivery WHERE SkuId=@Sku OR CustomerId=@Customer) AS sales,
                  (SELECT COUNT(*) FROM dbo.ReceivableOpenItem WHERE CustomerId=@Customer) AS receivables,
                  (SELECT COUNT(*) FROM dbo.D2ShipToBinding WHERE CustomerId=@Customer OR SelectionId=@Selection) AS bindings,
                  (SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WHERE CustomerId=@Customer) AS cashWitnesses,
                  (SELECT COUNT(*) FROM dbo.Sku WHERE Id=@PeerSku)
                    +(SELECT COUNT(*) FROM dbo.StockLocation WHERE Id=@PeerWarehouse)
                    +(SELECT COUNT(*) FROM dbo.Customer WHERE Id=@PeerCustomer)
                    +(SELECT COUNT(*) FROM dbo.C1ShipToSelection WHERE Id=@PeerSelection)
                    +(SELECT COUNT(*) FROM dbo.App03CommercialProposal WHERE Id=@PeerProposal)
                    +(SELECT COUNT(*) FROM dbo.C1Command WHERE CommandId IN @PeerC1Ids)
                    +(SELECT COUNT(*) FROM dbo.BusinessSource WHERE Id IN @PeerSources) AS peerRows
                FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER);
                """, args, cancellationToken: ct));
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
