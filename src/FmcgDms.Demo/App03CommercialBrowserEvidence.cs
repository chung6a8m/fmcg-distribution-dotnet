using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Test-only browser driver and independent SQL witness, called by the existing owned DEV verifier.
internal static class App03CommercialBrowserEvidence
{
    internal static async Task<JsonElement> Run(string root, string source, DemoRun run, App03DevHost host,
        Guid sku, Guid trip, Guid bSku, CancellationToken ct)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "TestResults", "app03-2", run.Id,
            "commercial-browser")).FullName;
        string[] fences = ["PhysicalStockBalance", "PhysicalStockMovement", "StockPool", "StockRight",
            "BQuota", "LedgerEffect", "ReceivableOpenItem", "SaleDelivery"];
        var before = await DevF01Evidence.Capture(run, fences);
        var start = new ProcessStartInfo("node")
        {
            WorkingDirectory = Path.Combine(root, "web"), UseShellExecute = false, CreateNoWindow = true
        };
        foreach (string arg in new[] { "node_modules/@playwright/test/cli.js", "test", "--config",
            "playwright.app03-commercial.config.ts" }) start.ArgumentList.Add(arg);
        start.Environment["APP02C1_WEB_URL"] = host.WebUrl;
        start.Environment["APP02C1_RUN_ID"] = run.Id;
        start.Environment["APP03_EVIDENCE_DIR"] = folder;
        start.Environment["APP03_SOURCE_TOKEN"] = host.SourceToken;
        start.Environment["APP03_RECEIVER_TOKEN"] = host.ReceiverToken;
        start.Environment["APP03_COMMERCIAL_CHECKER_TOKEN"] = host.CommercialCheckerToken
            ?? throw new InvalidOperationException("Missing commercial checker credential.");
        start.Environment["APP03_PEER_COMMERCIAL_CHECKER_TOKEN"] = host.PeerCommercialCheckerToken
            ?? throw new InvalidOperationException("Missing peer commercial checker credential.");
        start.Environment["APP03_COMMERCIAL_SKU_ID"] = sku.ToString("D");
        start.Environment["APP03_COMMERCIAL_TRIP_ID"] = trip.ToString("D");
        start.Environment["APP03_B01C_SKU_ID"] = bSku.ToString("D");
        using (var browser = Process.Start(start) ?? throw new InvalidOperationException("Cannot start commercial browser."))
        {
            try
            {
                await browser.WaitForExitAsync(ct);
                Require(browser.ExitCode == 0, $"Commercial browser exited {browser.ExitCode}.");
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
        var proof = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(
            Path.Combine(folder, "commercial-browser.json"), ct));
        Require(proof.GetProperty("skuId").GetGuid() == sku && proof.GetProperty("tripId").GetGuid() == trip,
            "Commercial browser used another stock/trip fixture.");
        var args = new
        {
            Tenant = "tenant-a", Sku = sku, Trip = trip,
            Customer = proof.GetProperty("customerId").GetGuid(),
            Proposal = proof.GetProperty("proposalId").GetGuid(),
            Plan = proof.GetProperty("planId").GetGuid(),
            Order = proof.GetProperty("orderId").GetGuid()
        };
        await using var db = new SqlConnection(run.Connection("tenant-a"));
        var rows = new Dictionary<string, JsonElement>();
        async Task Read(string name, string sql) => rows.Add(name, JsonSerializer.Deserialize<JsonElement>(
            await db.QuerySingleAsync<string>(new CommandDefinition("SELECT (" + sql
                + " FOR JSON PATH, INCLUDE_NULL_VALUES)", args, cancellationToken: ct))));
        await Read("proposal", "SELECT * FROM dbo.App03CommercialProposal WHERE TenantId=@Tenant AND Id=@Proposal");
        await Read("approval", "SELECT * FROM dbo.App03CommercialApproval WHERE TenantId=@Tenant AND ProposalId=@Proposal");
        await Read("plan", "SELECT * FROM dbo.F04PricePlan WHERE TenantId=@Tenant AND CustomerId=@Customer");
        await Read("quotes", "SELECT * FROM dbo.C2CommercialPolicy WHERE TenantId=@Tenant AND CustomerId=@Customer");
        await Read("links", "SELECT * FROM dbo.F04PlanQuote WHERE TenantId=@Tenant AND PlanId=@Plan");
        await Read("commands", """
            SELECT TenantId,ActorId,CommandId,Kind,CONVERT(varchar(64),RequestHash,2) AS RequestHash,
                HttpStatus,Code,ResultId FROM dbo.C1Command WHERE TenantId=@Tenant AND
                ((Kind='A_COMMERCIAL_PROPOSE' AND ResultId=@Proposal) OR
                 (Kind='A_COMMERCIAL_APPROVE' AND ResultId=@Plan)) ORDER BY Kind
            """);
        await Read("confirmation", "SELECT * FROM dbo.C2Confirmation WHERE TenantId=@Tenant AND OrderId=@Order");
        await Read("confirmedLine", "SELECT * FROM dbo.AConfirmedLineSnapshot WHERE TenantId=@Tenant AND AOrderId=@Order");
        await Read("linePolicy", """
            SELECT p.* FROM dbo.C2LinePolicy p JOIN dbo.AOrderLine l
                ON l.TenantId=p.TenantId AND l.Id=p.OrderLineId WHERE l.TenantId=@Tenant AND l.AOrderId=@Order
            """);
        await Read("pricing", """
            SELECT p.* FROM dbo.F04PriceLine p JOIN dbo.AOrderLine l
                ON l.TenantId=p.TenantId AND l.Id=p.OrderLineId WHERE l.TenantId=@Tenant AND l.AOrderId=@Order
            """);
        JsonElement One(string name)
        {
            Require(rows[name].GetArrayLength() == 1, "Commercial browser SQL cardinality: " + name);
            return rows[name][0];
        }
        var proposal = One("proposal");
        var approval = One("approval");
        var plan = One("plan");
        var quote = One("quotes");
        var link = One("links");
        var confirmation = One("confirmation");
        var confirmed = One("confirmedLine");
        var linePolicy = One("linePolicy");
        var price = One("pricing");
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(proposal.GetProperty("Payload").GetString()!)));
        Require(hash == proof.GetProperty("proposalHash").GetString()
            && proposal.GetProperty("CustomerId").GetGuid() == args.Customer
            && proposal.GetProperty("ExpectedVersion").GetInt32() == 0
            && approval.GetProperty("PlanId").GetGuid() == args.Plan
            && approval.GetProperty("Maker").GetString() == "c1-dev-sales"
            && approval.GetProperty("Checker").GetString() == "app03-commercial-checker",
            "Commercial browser approval/hash provenance differs.");
        Require(plan.GetProperty("Id").GetGuid() == args.Plan && plan.GetProperty("Version").GetInt32() == 1
            && plan.GetProperty("TaxMode").GetString() == "EXCLUSIVE" && plan.GetProperty("OrderDiscount").GetInt64() == 101
            && quote.GetProperty("SkuId").GetGuid() == sku && quote.GetProperty("Version").GetInt32() == 1
            && quote.GetProperty("Decision").GetString() == "APPROVED"
            && quote.GetProperty("UnitPrice").GetDecimal() == 12345.6789m
            && quote.GetProperty("DiscountPerUnit").GetDecimal() == 0
            && quote.GetProperty("TaxRate").GetDecimal() == 0.08m && quote.GetProperty("TermsDays").GetInt32() == 7
            && quote.GetProperty("CreditCap").GetDecimal() == 100000
            && quote.GetProperty("SellerTimeZone").GetString() == "Asia/Ho_Chi_Minh"
            && link.GetProperty("PolicyId").GetGuid() == quote.GetProperty("Id").GetGuid(),
            "Commercial browser persisted configuration differs from literal expectation.");
        Require(rows["commands"].GetArrayLength() == 2 && rows["commands"].EnumerateArray().All(c =>
            c.GetProperty("HttpStatus").GetInt32() == 200 && c.GetProperty("Code").GetString() == "APPLIED"),
            "Commercial browser duplicate or missing command outcome.");
        Require(confirmation.GetProperty("ConfirmSourceId").GetGuid() == proof.GetProperty("confirmSourceId").GetGuid()
            && confirmed.GetProperty("ConfirmedBaseQuantity").GetDecimal() == 1
            && confirmed.GetProperty("UnitPriceSnapshot").GetDecimal() == 12345.6789m
            && confirmed.GetProperty("TermsDaysSnapshot").GetInt32() == 7
            && price.GetProperty("PlanId").GetGuid() == args.Plan
            && price.GetProperty("QuotePolicyId").GetGuid() == quote.GetProperty("Id").GetGuid()
            && linePolicy.GetProperty("PolicyId").GetGuid() == quote.GetProperty("Id").GetGuid()
            && price.GetProperty("SourceBase").GetInt64() == 12346
            && price.GetProperty("AllocatedDiscount").GetInt64() == 101
            && price.GetProperty("NetAmount").GetInt64() == 12245
            && price.GetProperty("TaxAmount").GetInt64() == 980
            && price.GetProperty("GrossAmount").GetInt64() == 13225,
            "Commercial browser Confirm snapshot/pricing differs from literal expectation.");
        var bProof = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(
            Path.Combine(folder, "commercial-b-browser.json"), ct));
        Require(bProof.GetProperty("skuId").GetGuid() == bSku && bSku != sku, "B commercial fixture differs.");
        var bArgs = new
        {
            Tenant = "tenant-a", Customer = bProof.GetProperty("customerId").GetGuid(),
            Proposal = bProof.GetProperty("proposalId").GetGuid(), Plan = bProof.GetProperty("planId").GetGuid()
        };
        var bRows = new Dictionary<string, JsonElement>();
        async Task ReadB(string name, string sql) => bRows.Add(name, JsonSerializer.Deserialize<JsonElement>(
            await db.QuerySingleAsync<string>(new CommandDefinition("SELECT (" + sql
                + " FOR JSON PATH, INCLUDE_NULL_VALUES)", bArgs, cancellationToken: ct))));
        await ReadB("proposal", "SELECT * FROM dbo.App03CommercialProposal WHERE TenantId=@Tenant AND Id=@Proposal");
        await ReadB("approval", "SELECT * FROM dbo.App03CommercialApproval WHERE TenantId=@Tenant AND ProposalId=@Proposal");
        await ReadB("plan", "SELECT * FROM dbo.F04PricePlan WHERE TenantId=@Tenant AND CustomerId=@Customer");
        await ReadB("quote", "SELECT * FROM dbo.C2CommercialPolicy WHERE TenantId=@Tenant AND CustomerId=@Customer");
        await ReadB("link", "SELECT * FROM dbo.F04PlanQuote WHERE TenantId=@Tenant AND PlanId=@Plan");
        await ReadB("commands", """
            SELECT ActorId,CommandId,Kind,CONVERT(varchar(64),RequestHash,2) AS RequestHash,HttpStatus,Code,ResultId
            FROM dbo.C1Command WHERE TenantId=@Tenant AND ResultId IN (@Proposal,@Plan) ORDER BY Kind
            """);
        Require(bRows.Where(x => x.Key != "commands").All(x => x.Value.GetArrayLength() == 1)
            && bRows["commands"].GetArrayLength() == 2, "B approval/receipt cardinality differs.");
        var bp = bRows["plan"][0];
        var bq = bRows["quote"][0];
        string expectedEvidence = "DEV-B-SALES-READY-01C:" + bArgs.Proposal.ToString("N");
        string bHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            "B_COMMERCIAL_PROPOSE\n" + bRows["proposal"][0].GetProperty("Payload").GetString())));
        Require(bHash == bProof.GetProperty("proposalHash").GetString()
            && bp.GetProperty("Id").GetGuid() == bArgs.Plan
            && bp.GetProperty("Version").GetInt32() == 1
            && bp.GetProperty("EvidenceRef").GetString() == expectedEvidence
            && bp.GetProperty("TaxMode").GetString() == "EXCLUSIVE"
            && bp.GetProperty("OrderDiscount").GetInt64() == 0
            && bq.GetProperty("SkuId").GetGuid() == bSku
            && bq.GetProperty("Decision").GetString() == "APPROVED"
            && bq.GetProperty("EvidenceRef").GetString() == expectedEvidence
            && bq.GetProperty("UnitPrice").GetDecimal() == 21000
            && bq.GetProperty("DiscountPerUnit").GetDecimal() == 0
            && bq.GetProperty("TaxRate").GetDecimal() == 0
            && bq.GetProperty("TermsDays").GetInt32() == 0
            && bq.GetProperty("CreditCap").GetDecimal() == 0
            && bRows["link"][0].GetProperty("PolicyId").GetGuid() == bq.GetProperty("Id").GetGuid()
            && bRows["approval"][0].GetProperty("PlanId").GetGuid() == bArgs.Plan
            && bRows["approval"][0].GetProperty("Maker").GetString() == "c1-dev-sales"
            && bRows["approval"][0].GetProperty("Checker").GetString() == "app03-commercial-checker"
            && bRows["commands"].EnumerateArray().Select(x => x.GetProperty("Kind").GetString()).SequenceEqual(
                new[] { "B_COMMERCIAL_APPROVE", "B_COMMERCIAL_PROPOSE" })
            && bRows["commands"].EnumerateArray().All(x => x.GetProperty("HttpStatus").GetInt32() == 200
                && x.GetProperty("Code").GetString() == "APPLIED"),
            "B commercial browser raw SQL differs from literal scope and cash-only expectation.");
        var after = await DevF01Evidence.Capture(run, fences);
        Require(before.SequenceEqual(after), "Commercial browser changed stock, quota, posting or peer facts.");
        await File.WriteAllTextAsync(Path.Combine(folder, "sql-result.json"), JsonSerializer.Serialize(new
        {
            schema = "APP03_COMMERCIAL_BROWSER_SQL_V1", status = "PASS", source,
            sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
            workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"), runId = run.Id,
            expected = new { unitPrice = 12345.6789m, taxRate = 0.08m, discount = 101, terms = 7,
                cap = 100000, quantity = 1, basis = 12346, net = 12245, tax = 980, gross = 13225 },
            proof, rawSql = rows, before, after
        }, new JsonSerializerOptions { WriteIndented = true }), ct);
        await File.WriteAllTextAsync(Path.Combine(folder, "sql-result-b.json"), JsonSerializer.Serialize(new
        {
            schema = "DEV_B01C_BROWSER_SQL_V1", status = "PASS", source,
            sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
            workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"), runId = run.Id,
            expected = new { unitPrice = 21000, taxRate = 0, discount = 0, terms = 0, cap = 0 },
            proof = bProof, rawSql = bRows, before, after
        }, new JsonSerializerOptions { WriteIndented = true }), ct);
        return bProof;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
