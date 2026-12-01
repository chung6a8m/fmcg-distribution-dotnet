using System.Collections.Concurrent;
using System.Data;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Verifier-only HTTP -> SQL witnesses. Expected prices are hand-calculated literals;
// this oracle must not call the production parser or F04 pricing calculator.
internal static class App03CommercialEvidence
{
    private const string Tenant = "tenant-a";
    private const string Maker = "c1-dev-sales";
    private const string Checker = "app03-commercial-checker";
    private const string Api = "/api/synthetic/app03/commercial-a";
    private const string C1 = "/api/synthetic/app02c1";
    private const string C2 = "/api/synthetic/app02c2";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Pretty = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] ProtectedTables =
    [
        "BQuota", "PhysicalStockOpening", "PhysicalStockBalance", "PhysicalStockMovement", "StockPool",
        "StockRight", "LedgerEffect", "ReceivableOpenItem", "SaleDelivery", "F03Lot", "F03LotOpening",
        "F03LotHold", "F03LotIssue", "F04DeliveryPricing"
    ];
    private static readonly string[] CommercialTables =
        ["App03CommercialProposal", "App03CommercialApproval", "C2CommercialPolicy", "F04PricePlan", "F04PlanQuote"];

    internal static async Task Run(string root, string source, DemoRun run, App03DevHost host,
        Guid readySku, Guid secondReadySku, Guid trip, Guid originalCustomer, Guid originalPlan,
        Guid originalOrder, CancellationToken ct)
    {
        foreach (string tenant in DemoRun.Tenants) await run.Verify(tenant, app03Session: true);
        string checkerToken = host.CommercialCheckerToken ?? throw new InvalidOperationException("Commercial checker credential missing.");
        string peerChecker = host.PeerCommercialCheckerToken ?? throw new InvalidOperationException("Peer commercial checker credential missing.");
        await using var db = new SqlConnection(run.Connection(Tenant));
        await db.OpenAsync(ct);
        var calls = new ConcurrentQueue<HttpWitness>();
        var commands = new ConcurrentDictionary<Guid, byte>();
        var stages = new Dictionary<string, object>();
        var customers = new List<Guid> { originalCustomer };
        string output = Path.Combine(root, "TestResults", "app03-2", run.Id, "commercial-api-sql.json");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var before = await DevF01Evidence.Capture(run, [.. ProtectedTables, .. CommercialTables, "Customer", "F04PriceLine", "C2LinePolicy"]);
        var originalCommercial = await RawCommercial(db, [originalCustomer], [], ct);
        var originalFrozen = await RawOrder(db, originalOrder, ct);
        try
        {
            Require(originalCommercial.GetProperty("plans").EnumerateArray().Any(x => x.GetProperty("Id").GetGuid() == originalPlan)
                && originalFrozen.GetProperty("orders").GetArrayLength() == 1
                && originalFrozen.GetProperty("prices").EnumerateArray().Any(x => x.GetProperty("PlanId").GetGuid() == originalPlan),
                "Original plan and Confirm must be the exact supplied predecessor sources.");
            var catalog = await Get<App03CommercialCatalog>("catalog", Api, host.SourceToken);
            Require(readySku != secondReadySku && catalog.Skus.Any(x => x.Id == readySku)
                && catalog.Skus.Any(x => x.Id == secondReadySku), "Both independent SKUs must already have committed A stock readiness.");
            var now = new DateTimeOffset(DateTime.SpecifyKind(catalog.AsOf, DateTimeKind.Utc));
            Guid customer = await NewCustomer("VALUES");
            var v1 = new App03CommercialProposalInput(Guid.NewGuid(), customer, 0, now, now.AddDays(2),
                "EXCLUSIVE", "101", 11, "99999.1234",
                [new(readySku, "10000.1234", "0.08"), new(secondReadySku, "20000.5678", "0.10")], true);

            // Mutations caught: missing scope/window/role checks and treating an omitted value as zero.
            await Http("missing-explicit-cap", Api + "/propose", v1 with { CommandId = Guid.NewGuid(), CreditCap = null }, host.SourceToken, 400, "COMMERCIAL_FIELDS_INVALID");
            await Http("backdated-start", Api + "/propose", v1 with { CommandId = Guid.NewGuid(), EffectiveFromUtc = now.AddTicks(-1) }, host.SourceToken, 409, "COMMERCIAL_WINDOW_STALE");
            await Http("expired-until-equals-now", Api + "/propose", v1 with { CommandId = Guid.NewGuid(), EffectiveFromUtc = now.AddDays(-1), EffectiveUntilUtc = now }, host.SourceToken, 409, "COMMERCIAL_WINDOW_STALE");
            await Http("non-utc-offset", Api + "/propose", v1 with { CommandId = Guid.NewGuid(), EffectiveFromUtc = now.ToOffset(TimeSpan.FromHours(7)) }, host.SourceToken, 400, "COMMERCIAL_FIELDS_INVALID");
            await Http("checker-cannot-propose", Api + "/propose", v1, checkerToken, 403);
            Guid legacy = await db.QuerySingleAsync<Guid>(Sql("SELECT Id FROM dbo.Customer WHERE TenantId=@Tenant AND Code=N'C2-FIXTURE'"));
            await Http("legacy-mixed-customer", Api + "/propose", v1 with { CommandId = Guid.NewGuid(), CustomerId = legacy }, host.SourceToken, 404, "COMMERCIAL_CUSTOMER_UNAVAILABLE");
            foreach (string code in new[] { "Z-FIELD-EA", "APP03-GIFT" })
            {
                Guid excluded = await db.QuerySingleAsync<Guid>(Sql("SELECT Id FROM dbo.Sku WHERE TenantId=@Tenant AND Code=@Code", new { Tenant, Code = code }));
                await Http("excluded-sku-" + code, Api + "/propose", v1 with
                {
                    CommandId = Guid.NewGuid(), Quotes = [new(excluded, "10000.1234", "0.08")]
                }, host.SourceToken, 404, "COMMERCIAL_SKU_UNAVAILABLE");
            }

            var beforePending = await DevF01Evidence.Capture(run, ["C2CommercialPolicy", "F04PricePlan", "F04PlanQuote"]);
            var p1 = await Propose("v1", v1);
            var proposalReplay = await Outcome("proposal-replay", Api + "/propose", v1, host.SourceToken, 200, "APPLIED");
            Require(proposalReplay.Replayed && proposalReplay.Id == p1.Outcome.Id, "Proposal retry must return its original source.");
            await Http("proposal-body-conflict", Api + "/propose", v1 with { TermsDays = 12 }, host.SourceToken, 409, "COMMAND_PAYLOAD_CONFLICT");
            var afterPending = await DevF01Evidence.Capture(run, ["C2CommercialPolicy", "F04PricePlan", "F04PlanQuote"]);
            Require(beforePending.SequenceEqual(afterPending), "Pending proposal changed a live C2 quote or F04 plan.");
            var approve1 = Approval(p1);
            await Http("sales-cannot-approve", Api + "/approve", approve1, host.SourceToken, 403);
            await Http("peer-cannot-approve", Api + "/approve", approve1, peerChecker, 404, "COMMERCIAL_PROPOSAL_UNAVAILABLE");
            await Http("checker-cannot-read-maker-outcome", Api + "/commands/" + v1.CommandId, null, checkerToken, 404);
            await Http("peer-cannot-read-maker-outcome", Api + "/commands/" + v1.CommandId, null, host.PeerToken, 404);
            var peerCatalog = await Get<App03CommercialCatalog>("peer-catalog", Api, peerChecker);
            Require(peerCatalog.Proposals.All(x => x.Id != p1.Outcome.Id) && peerCatalog.Customers.All(x => x.Id != customer), "Commercial catalog leaked a peer source.");
            await Http("hash-mismatch", Api + "/approve", approve1 with { CommandId = Guid.NewGuid(), ProposalHash = new string('0', 64) }, checkerToken, 409, "COMMERCIAL_PROPOSAL_CHANGED");
            var approved1 = await Outcome("approve-v1", Api + "/approve", approve1, checkerToken, 200, "APPLIED");
            Require(!approved1.Replayed && approved1.Revision == 1 && approved1.Id.HasValue, "First approval must commit version one once.");
            var plan1 = await AssertApproved(p1, approve1, approved1, "EXCLUSIVE", 101, 11, 99999.1234m,
                [new(readySku, 10000.1234m, 0.08m), new(secondReadySku, 20000.5678m, 0.10m)]);
            var approvalReplay = await Outcome("approval-replay", Api + "/approve", approve1, checkerToken, 200, "APPLIED");
            Require(approvalReplay.Replayed && approvalReplay.Id == approved1.Id, "Approval retry duplicated its plan.");
            await Http("approval-body-conflict", Api + "/approve", approve1 with { Confirmed = false }, checkerToken, 409, "COMMAND_PAYLOAD_CONFLICT");
            Guid order1 = await Confirm(customer, [readySku, secondReadySku], "v1");
            var prices1 = await AssertPrices(order1, approved1.Id!.Value, 1, "EXCLUSIVE", 11, 99999.1234m,
                [new(readySku, 10000.1234m, 0.08m, 10000, 34, 9966, 797, 10763),
                 new(secondReadySku, 20000.5678m, 0.10m, 20001, 67, 19934, 1993, 21927)]);
            var frozen1 = await RawOrder(db, order1, ct);
            await Stage("v1", new { p1, approve1, approved1, proposalReplay, approvalReplay, plan1, prices1, frozen1, beforePending, afterPending });

            // Mutations caught: stale version acceptance, dropping a prior SKU, double approval,
            // repricing an existing Confirm, or treating INCLUSIVE as EXCLUSIVE.
            await Http("stale-proposal-version", Api + "/propose", v1 with { CommandId = Guid.NewGuid() }, host.SourceToken, 409, "COMMERCIAL_VERSION_STALE");
            var v2 = v1 with
            {
                CommandId = Guid.NewGuid(), ExpectedVersion = 1, TaxMode = "INCLUSIVE", OrderDiscount = "203",
                TermsDays = 17, CreditCap = "88888.7654",
                Quotes = [new(readySku, "10800.4321", "0.08"), new(secondReadySku, "22000.8765", "0.10")]
            };
            await Http("incomplete-quote-set", Api + "/propose", v2 with { CommandId = Guid.NewGuid(), Quotes = [v2.Quotes![0]] }, host.SourceToken, 409, "COMMERCIAL_QUOTE_SET_INCOMPLETE");
            var p2a = await Propose("v2-a", v2);
            var p2b = await Propose("v2-b", v2 with { CommandId = Guid.NewGuid() });
            var approve2a = Approval(p2a);
            var approve2b = Approval(p2b);
            var raced = await Task.WhenAll(Race(approve2a, "a"), Race(approve2b, "b"));
            Require(raced.Count(x => x.HttpStatus == 200 && x.Code == "APPLIED") == 1
                && raced.Count(x => x.HttpStatus == 409 && x.Code == "COMMERCIAL_VERSION_STALE") == 1,
                "Concurrent approvals must produce one v2 plan and one stale decision.");
            int winner = raced[0].HttpStatus == 200 ? 0 : 1;
            var p2 = winner == 0 ? p2a : p2b;
            var approve2 = winner == 0 ? approve2a : approve2b;
            var loser = winner == 0 ? approve2b : approve2a;
            var approved2 = raced[winner];
            var plan2 = await AssertApproved(p2, approve2, approved2, "INCLUSIVE", 203, 17, 88888.7654m,
                [new(readySku, 10800.4321m, 0.08m), new(secondReadySku, 22000.8765m, 0.10m)]);
            await Http("already-approved-new-command", Api + "/approve", approve2 with { CommandId = Guid.NewGuid() }, checkerToken, 409, "COMMERCIAL_ALREADY_APPROVED");
            var staleReplay = await Outcome("stale-approval-replay", Api + "/approve", loser, checkerToken, 409, "COMMERCIAL_VERSION_STALE");
            Require(staleReplay.Replayed, "A stale approval must have a durable original rejection.");
            Require((await RawOrder(db, order1, ct)).GetRawText() == frozen1.GetRawText(), "Approving v2 changed the v1 Confirm snapshot.");
            Guid order2 = await Confirm(customer, [readySku, secondReadySku], "v2");
            var prices2 = await AssertPrices(order2, approved2.Id!.Value, 2, "INCLUSIVE", 17, 88888.7654m,
                [new(readySku, 10800.4321m, 0.08m, 10800, 67, 9938, 795, 10733),
                 new(secondReadySku, 22000.8765m, 0.10m, 22001, 136, 19877, 1988, 21865)]);
            await Stage("v2-concurrency-and-frozen-confirm", new { p2a, p2b, approve2a, approve2b, raced, staleReplay, plan2, prices2,
                v1Before = frozen1, v1After = await RawOrder(db, order1, ct), v2 = await RawOrder(db, order2, ct) });

            Guid futureCustomer = await NewCustomer("FUTURE");
            var futureInput = v1 with { CommandId = Guid.NewGuid(), CustomerId = futureCustomer,
                EffectiveFromUtc = now.AddHours(1), EffectiveUntilUtc = now.AddHours(2) };
            var futureProposal = await Propose("future", futureInput);
            var futureApproval = Approval(futureProposal);
            var futureApproved = await Outcome("approve-future", Api + "/approve", futureApproval, checkerToken, 200, "APPLIED");
            await AssertApproved(futureProposal, futureApproval, futureApproved, "EXCLUSIVE", 101, 11, 99999.1234m,
                [new(readySku, 10000.1234m, 0.08m), new(secondReadySku, 20000.5678m, 0.10m)]);
            Guid futureOrder = await Draft(futureCustomer, [readySku, secondReadySku], "future");
            var futureDenied = await Http("future-plan-not-usable", C2 + "/confirm", new C2ConfirmInput(Guid.NewGuid(), futureOrder), host.SourceToken, 422, "F04_PRICE_PLAN_REQUIRED", "reasonCode");
            Require(await db.ExecuteScalarAsync<int>(Sql("SELECT COUNT(*) FROM dbo.C2Confirmation WHERE TenantId=@Tenant AND OrderId=@Order", new { Tenant, Order = futureOrder })) == 0,
                "Future plan created a Confirm source.");
            await Stage("future-plan", new { futureProposal, futureApproval, futureApproved, futureOrder, futureDenied });

            // Fail after receipt + plan + all quotes/links were inserted: none may commit.
            Guid rollbackCustomer = await NewCustomer("ROLLBACK");
            var rollbackProposal = await Propose("rollback", v1 with { CommandId = Guid.NewGuid(), CustomerId = rollbackCustomer });
            var rollbackApproval = Approval(rollbackProposal);
            string trigger = "TR_CommercialOracle_" + Guid.NewGuid().ToString("N");
            var beforeFault = await DevF01Evidence.Capture(run, [.. CommercialTables, "C1Command"]);
            DevF01Evidence.TableState[] afterFault;
            await run.Verify(Tenant, app03Session: true);
            await db.ExecuteAsync(Sql($"""
                CREATE TRIGGER dbo.[{trigger}] ON dbo.App03CommercialApproval AFTER INSERT AS
                BEGIN
                    IF EXISTS(SELECT 1 FROM inserted WHERE ProposalId='{rollbackProposal.Outcome.Id:D}')
                        THROW 51294, 'Commercial verifier controlled approval failure.', 1;
                END;
                """));
            try
            {
                await Http("approval-transaction-fault", Api + "/approve", rollbackApproval, checkerToken, 500);
                afterFault = await DevF01Evidence.Capture(run, [.. CommercialTables, "C1Command"]);
                Require(beforeFault.SequenceEqual(afterFault), "Approval fault committed a receipt, plan, quote, link or approval.");
            }
            finally { await db.ExecuteAsync(new CommandDefinition($"DROP TRIGGER dbo.[{trigger}];", cancellationToken: CancellationToken.None)); }
            var afterFaultRetry = await Outcome("rollback-same-command-retry", Api + "/approve", rollbackApproval, checkerToken, 200, "APPLIED");
            Require(!afterFaultRetry.Replayed && afterFaultRetry.Revision == 1, "Rolled-back command was incorrectly remembered as committed.");
            await AssertApproved(rollbackProposal, rollbackApproval, afterFaultRetry, "EXCLUSIVE", 101, 11, 99999.1234m,
                [new(readySku, 10000.1234m, 0.08m), new(secondReadySku, 20000.5678m, 0.10m)]);
            var faultReplay = await Outcome("rollback-retry-replay", Api + "/approve", rollbackApproval, checkerToken, 200, "APPLIED");
            Require(faultReplay.Replayed && faultReplay.Id == afterFaultRetry.Id, "Rollback retry duplicated its plan.");
            await Stage("transaction-rollback", new { rollbackProposal, rollbackApproval, injectedSqlError = 51294, beforeFault, afterFault, afterFaultRetry, faultReplay });

            // Mutations caught: trusting the token after revocation, or replay before current authority.
            var beforeRevoke = await DevF01Evidence.Capture(run, [.. CommercialTables, "C1Command"]);
            const string grantSql = "SELECT TenantId,ActorId,IsActive FROM dbo.App03CommercialCheckerGrant WHERE TenantId=@Tenant AND ActorId=@Checker";
            var grantBefore = await db.QuerySingleAsync<GrantSql>(Sql(grantSql, new { Tenant, Checker }));
            Require(grantBefore.IsActive, "Checker grant must be active before this isolated revoke witness.");
            int revoked = await db.ExecuteAsync(Sql("UPDATE dbo.App03CommercialCheckerGrant SET IsActive=0 WHERE TenantId=@Tenant AND ActorId=@Checker AND IsActive=1", new { Tenant, Checker }));
            Require(revoked == 1, "Expected the one active checker grant before revocation.");
            try
            {
                await Http("revoked-checker-catalog", Api, null, checkerToken, 403);
                await Http("revoked-checker-outcome", Api + "/commands/" + approve1.CommandId, null, checkerToken, 403);
                await Http("revoked-checker-replay", Api + "/approve", approve1, checkerToken, 403);
                await Http("revoked-checker-new-command", Api + "/approve", approve1 with { CommandId = Guid.NewGuid() }, checkerToken, 403);
                var afterDenied = await DevF01Evidence.Capture(run, [.. CommercialTables, "C1Command"]);
                var grantDuringDenial = await db.QuerySingleAsync<GrantSql>(Sql(grantSql, new { Tenant, Checker }));
                Require(grantDuringDenial == (grantBefore with { IsActive = false }), "Revocation did not affect the exact current tenant/actor grant.");
                Require(beforeRevoke.SequenceEqual(afterDenied), "A revoked checker changed commercial state or created a receipt.");
                await Stage("checker-revocation", new { grantBefore, grantDuringDenial, beforeRevoke, afterDenied });
            }
            finally
            {
                await db.ExecuteAsync(new CommandDefinition("UPDATE dbo.App03CommercialCheckerGrant SET IsActive=1 WHERE TenantId=@Tenant AND ActorId=@Checker",
                    new { Tenant, Checker }, cancellationToken: CancellationToken.None));
            }
            var recovered = await Outcome("restored-checker-original-outcome", Api + "/commands/" + approve1.CommandId, null, checkerToken, 200, "APPLIED");
            Require(recovered.Replayed && recovered.Id == approved1.Id, "Original outcome was not discoverable after authority was restored.");
            var grantRestored = await db.QuerySingleAsync<GrantSql>(Sql(grantSql, new { Tenant, Checker }));
            Require(grantRestored == grantBefore, "Verifier did not restore the exact checker grant.");

            var after = await DevF01Evidence.Capture(run, [.. ProtectedTables, .. CommercialTables, "Customer", "F04PriceLine", "C2LinePolicy"]);
            Require(before.Where(Preserved).SequenceEqual(after.Where(Preserved)), "Commercial verification changed B, stock, ledger, receivable, delivery or peer business rows.");
            var originalCommercialAfter = await RawCommercial(db, [originalCustomer], [], ct);
            var originalFrozenAfter = await RawOrder(db, originalOrder, ct);
            Require(originalCommercial.GetRawText() == originalCommercialAfter.GetRawText()
                && originalFrozen.GetRawText() == originalFrozenAfter.GetRawText(), "Commercial verification changed the predecessor approved plan or Confirm snapshot.");
            var raw = await RawCommercial(db, customers.ToArray(), commands.Keys.ToArray(), ct);
            await using var peerDb = new SqlConnection(run.Connection("tenant-b"));
            var peerOutcomes = await JsonSql(peerDb, """
                SELECT TenantId,ActorId,CommandId,Kind,HashVersion,CONVERT(varchar(64),RequestHash,2) AS requestHashSha256,
                    HttpStatus,Code,ResultId,Revision,CompletedAtUtc FROM dbo.C1Command
                WHERE TenantId='tenant-b' AND CommandId IN @Commands ORDER BY ActorId,CommandId FOR JSON PATH,INCLUDE_NULL_VALUES;
                """, new { Commands = commands.Keys.ToArray() }, ct);
            Require(peerOutcomes.GetArrayLength() == 1 && peerOutcomes[0].GetProperty("ActorId").GetString() == Checker
                && peerOutcomes[0].GetProperty("HttpStatus").GetInt32() == 404
                && peerOutcomes[0].GetProperty("Code").GetString() == "COMMERCIAL_PROPOSAL_UNAVAILABLE"
                && peerOutcomes[0].GetProperty("ResultId").ValueKind == JsonValueKind.Null,
                "Peer boundary must persist only its own denied approval receipt.");
            await Stage("raw-sql-and-invariants", new { originalCustomer, originalPlan, originalOrder,
                originalCommercial, originalCommercialAfter, originalFrozen, originalFrozenAfter, before, after, raw, peerOutcomes, recovered, grantRestored });
            await Write("PASS", null);
        }
        catch (Exception ex)
        {
            await Write("FAIL", ex.Message);
            throw;
        }

        bool Preserved(DevF01Evidence.TableState row) => row.Tenant == "tenant-b" || ProtectedTables.Contains(row.Table, StringComparer.Ordinal);
        CommandDefinition Sql(string sql, object? args = null) => new(sql, args ?? new { Tenant }, cancellationToken: ct);
        async Task Stage(string name, object proof)
        {
            stages.Add(name, proof);
            await Write("CHECKPOINT_VERIFIED", null);
        }
        Task Write(string status, string? failure) => File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
        {
            schema = "APP03_COMMERCIAL_HTTP_SQL_V1", status, source,
            sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA"),
            workflowSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            runId = run.Id, tenant = Tenant, failure, calls = calls.ToArray(), stages,
            limits = new[] { "Synthetic owned LocalDB only", "Global clock unchanged; pending-approval expiry after clock advance is not exercised here" }
        }, Pretty), CancellationToken.None);

        async Task<JsonElement?> Http(string name, string path, object? input, string token, int expectedStatus,
            string? expectedCode = null, string codeProperty = "code")
        {
            if (input is IC1Command command) commands.TryAdd(command.CommandId, 0);
            var response = await Send(host, path, input, token, ct);
            calls.Enqueue(new(name, path, input is null ? null : JsonSerializer.SerializeToElement(input, Web),
                expectedStatus, expectedCode, response.Status, response.Body));
            Require(response.Status == expectedStatus, $"{name}: expected HTTP {expectedStatus}, got {response.Status}.");
            if (expectedCode is not null)
                Require(response.Body is { } body && body.TryGetProperty(codeProperty, out var code) && code.GetString() == expectedCode,
                    $"{name}: expected {codeProperty}={expectedCode}.");
            return response.Body;
        }
        async Task<T> Get<T>(string name, string path, string token) =>
            (await Http(name, path, null, token, 200))!.Value.Deserialize<T>(Web)
            ?? throw new InvalidOperationException(name + ": response body missing.");
        async Task<C1Outcome> Outcome(string name, string path, object? input, string token, int status, string code) =>
            (await Http(name, path, input, token, status, code))!.Value.Deserialize<C1Outcome>(Web)!;
        async Task<Guid> NewCustomer(string suffix)
        {
            var result = await Outcome("create-" + suffix, C1 + "/customers/save",
                new C1CustomerInput(Guid.NewGuid(), null, null, "COM-" + suffix + "-" + run.Id[..6], "Commercial oracle " + suffix), host.SourceToken, 200, "APPLIED");
            Require(result.Id.HasValue && !result.Replayed, "Commercial oracle customer was not created.");
            customers.Add(result.Id!.Value);
            return result.Id.Value;
        }
        async Task<ProposalProof> Propose(string name, App03CommercialProposalInput input)
        {
            var outcome = await Outcome("propose-" + name, Api + "/propose", input, host.SourceToken, 200, "APPLIED");
            Require(outcome.Id.HasValue && !outcome.Replayed, "Proposal was not newly applied.");
            var row = await db.QuerySingleAsync<ProposalSql>(Sql("""
                SELECT Id,CustomerId,Maker,CommandId,ExpectedVersion,Payload,ProposedAtUtc
                FROM dbo.App03CommercialProposal WHERE TenantId=@Tenant AND Id=@Id
                """, new { Tenant, Id = outcome.Id }));
            string hash = Sha(row.Payload);
            var view = (await Get<App03CommercialCatalog>("review-" + name, Api, checkerToken)).Proposals.Single(x => x.Id == row.Id);
            Require(row.CustomerId == input.CustomerId && row.Maker == Maker && row.CommandId == input.CommandId
                && row.ExpectedVersion == input.ExpectedVersion && row.Payload == JsonSerializer.Serialize(input, Web)
                && view.Hash == hash && view.PlanId is null, "Stored immutable proposal or independently computed hash differs.");
            return new(input, outcome, hash, row);
        }
        App03CommercialApproveInput Approval(ProposalProof proposal) => new(Guid.NewGuid(), proposal.Outcome.Id!.Value, proposal.Hash, true);
        async Task<C1Outcome> Race(App03CommercialApproveInput input, string suffix)
        {
            commands.TryAdd(input.CommandId, 0);
            var response = await Send(host, Api + "/approve", input, checkerToken, ct);
            calls.Enqueue(new("concurrent-approve-" + suffix, Api + "/approve", JsonSerializer.SerializeToElement(input, Web),
                null, "APPLIED or COMMERCIAL_VERSION_STALE", response.Status, response.Body));
            Require(response.Status is 200 or 409 && response.Body.HasValue, "Concurrent approval returned an unexpected HTTP failure.");
            var result = response.Body!.Value.Deserialize<C1Outcome>(Web)!;
            Require(result.HttpStatus == response.Status && !result.Replayed, "Concurrent approval receipt differs from HTTP status.");
            return result;
        }
        async Task<Guid> Draft(Guid customer, Guid[] skuIds, string name)
        {
            var selection = await Outcome("ship-to-" + name, C1 + "/ship-to-selections", new C1SelectionInput(Guid.NewGuid(), customer,
                null, null, null, new C1Address("VN", "HCM", "Khu DEV", "23 Đường DEV", "Commercial oracle")), host.SourceToken, 200, "APPLIED");
            var draft = await Http("draft-" + name, C2 + "/drafts", new C2DraftInput(Guid.NewGuid(), customer, trip, selection.Id!.Value,
                skuIds.Select(id => new C2DraftLine(id, 1m)).ToArray()), host.SourceToken, 200, "C2_DRAFT_CREATED", "outcomeCode");
            return draft!.Value.GetProperty("sourceId").GetGuid();
        }
        async Task<Guid> Confirm(Guid customer, Guid[] skuIds, string name)
        {
            Guid order = await Draft(customer, skuIds, name);
            await Http("confirm-" + name, C2 + "/confirm", new C2ConfirmInput(Guid.NewGuid(), order), host.SourceToken, 200, "C2_ORDER_CONFIRMED", "outcomeCode");
            return order;
        }
        async Task<object> AssertApproved(ProposalProof proposal, App03CommercialApproveInput input, C1Outcome outcome,
            string mode, long discount, int terms, decimal cap, ExpectedQuote[] expectedQuotes)
        {
            Require(outcome.Id.HasValue && outcome.Revision == proposal.Input.ExpectedVersion + 1, "Approval revision differs from proposed version.");
            var plan = await db.QuerySingleAsync<PlanSql>(Sql("""
                SELECT Id,CustomerId,Version,TaxMode,OrderDiscount,EffectiveFromUtc,EffectiveUntilUtc,Maker,Checker,ApprovedAtUtc,EvidenceRef
                FROM dbo.F04PricePlan WHERE TenantId=@Tenant AND Id=@Id
                """, new { Tenant, Id = outcome.Id }));
            var approval = await db.QuerySingleAsync<ApprovalSql>(Sql("""
                SELECT ProposalId,Maker,Checker,CommandId,PlanId,ApprovedAtUtc FROM dbo.App03CommercialApproval
                WHERE TenantId=@Tenant AND ProposalId=@Id
                """, new { Tenant, Id = proposal.Outcome.Id }));
            var quotes = (await db.QueryAsync<QuoteSql>(Sql("""
                SELECT q.Id,q.CustomerId,q.SkuId,q.Version,q.Decision,q.EffectiveFromUtc,q.EffectiveUntilUtc,q.Maker,q.Checker,
                    q.ApprovedAtUtc,q.EvidenceRef,q.UnitPrice,q.DiscountPerUnit,q.TaxRate,q.TermsDays,q.CreditCap,q.SellerTimeZone
                FROM dbo.C2CommercialPolicy q JOIN dbo.F04PlanQuote l ON l.TenantId=q.TenantId AND l.PolicyId=q.Id
                WHERE q.TenantId=@Tenant AND l.PlanId=@Plan ORDER BY q.SkuId
                """, new { Tenant, Plan = plan.Id }))).ToArray();
            string evidence = "DEV-SALES-READY-01B:" + proposal.Outcome.Id!.Value.ToString("N");
            Require(plan.CustomerId == proposal.Input.CustomerId && plan.Version == outcome.Revision && plan.TaxMode == mode
                && plan.OrderDiscount == discount && plan.EffectiveFromUtc == proposal.Input.EffectiveFromUtc!.Value.UtcDateTime
                && plan.EffectiveUntilUtc == proposal.Input.EffectiveUntilUtc!.Value.UtcDateTime
                && plan.ApprovedAtUtc == proposal.Sql.ProposedAtUtc && plan.Maker == Maker && plan.Checker == Checker && plan.EvidenceRef == evidence,
                "Committed F04 plan differs from explicit proposal fields.");
            Require(approval.ProposalId == proposal.Outcome.Id && approval.PlanId == plan.Id && approval.Maker == Maker
                && approval.Checker == Checker && approval.CommandId == input.CommandId && approval.ApprovedAtUtc == plan.ApprovedAtUtc,
                "Approval provenance does not bind the exact proposal, command and plan.");
            Require(quotes.Length == expectedQuotes.Length, "Plan does not have the exact linked quote cardinality.");
            foreach (var expected in expectedQuotes)
            {
                var q = quotes.Single(x => x.SkuId == expected.SkuId);
                Require(q.CustomerId == plan.CustomerId && q.Version == plan.Version && q.Decision == "APPROVED"
                    && q.UnitPrice == expected.Price && q.TaxRate == expected.TaxRate && q.DiscountPerUnit == 0
                    && q.TermsDays == terms && q.CreditCap == cap && q.SellerTimeZone == "Asia/Ho_Chi_Minh"
                    && q.EffectiveFromUtc == plan.EffectiveFromUtc && q.EffectiveUntilUtc == plan.EffectiveUntilUtc
                    && q.Maker == Maker && q.Checker == Checker && q.ApprovedAtUtc == plan.ApprovedAtUtc && q.EvidenceRef == evidence,
                    "Committed C2 quote differs from explicit decimal, term, tax or UTC values.");
            }
            var receipts = (await db.QueryAsync<CommandSql>(Sql("""
                SELECT ActorId,CommandId,Kind,CAST(HashVersion AS int) AS HashVersion,CONVERT(varchar(64),RequestHash,2) AS Hash,
                    CAST(HttpStatus AS int) AS HttpStatus,Code,ResultId,Revision FROM dbo.C1Command
                WHERE TenantId=@Tenant AND CommandId IN @Commands ORDER BY ActorId,CommandId
                """, new { Tenant, Commands = new[] { proposal.Input.CommandId, input.CommandId } }))).ToArray();
            Require(receipts.Length == 2, "Approval must have exactly its two same-tenant maker/checker receipts.");
            var makerReceipt = receipts.Single(x => x.ActorId == Maker);
            var checkerReceipt = receipts.Single(x => x.ActorId == Checker);
            Require(makerReceipt.Kind == "A_COMMERCIAL_PROPOSE" && makerReceipt.HashVersion == 1 && makerReceipt.Hash == Sha("A_COMMERCIAL_PROPOSE\n" + proposal.Sql.Payload)
                && makerReceipt.HttpStatus == 200 && makerReceipt.Code == "APPLIED" && makerReceipt.ResultId == proposal.Outcome.Id,
                "Maker command receipt does not commit the exact proposal payload.");
            Require(checkerReceipt.Kind == "A_COMMERCIAL_APPROVE" && checkerReceipt.HashVersion == 1
                && checkerReceipt.Hash == Sha("A_COMMERCIAL_APPROVE\n" + JsonSerializer.Serialize(input, Web))
                && checkerReceipt.HttpStatus == 200 && checkerReceipt.Code == "APPLIED" && checkerReceipt.ResultId == plan.Id && checkerReceipt.Revision == plan.Version,
                "Checker command receipt does not commit the exact approval body and version.");
            return new { expected = new { mode, discount, terms, cap, quotes = expectedQuotes }, plan, approval, quotes, receipts };
        }
        async Task<object> AssertPrices(Guid order, Guid plan, int version, string mode, int terms, decimal cap, ExpectedPrice[] expected)
        {
            var actual = (await db.QueryAsync<PriceSql>(Sql("""
                SELECT l.SkuId,f.PlanId,p.Version,p.TaxMode,f.Currency,f.QuoteUnitPrice,f.TaxRate,s.TermsDaysSnapshot AS TermsDays,
                    q.CreditCap,f.SourceBase,f.AllocatedDiscount,f.NetAmount,f.TaxAmount,f.GrossAmount,
                    f.QuotePolicyId,c.PolicyId,c.PolicyVersion,s.UnitPriceSnapshot,c.PolicyPayload,
                    CONVERT(varchar(64),c.SourceHash,2) AS SourceHash
                FROM dbo.AOrderLine l JOIN dbo.AConfirmedLineSnapshot s ON s.TenantId=l.TenantId AND s.AOrderLineId=l.Id
                JOIN dbo.C2LinePolicy c ON c.TenantId=l.TenantId AND c.OrderLineId=l.Id
                JOIN dbo.F04PriceLine f ON f.TenantId=l.TenantId AND f.OrderLineId=l.Id
                JOIN dbo.F04PricePlan p ON p.TenantId=f.TenantId AND p.Id=f.PlanId
                JOIN dbo.C2CommercialPolicy q ON q.TenantId=c.TenantId AND q.Id=c.PolicyId
                WHERE l.TenantId=@Tenant AND l.AOrderId=@Order ORDER BY l.SkuId
                """, new { Tenant, Order = order }))).ToArray();
            Require(actual.Length == expected.Length, "Confirm did not freeze every requested line.");
            foreach (var want in expected)
            {
                var got = actual.Single(x => x.SkuId == want.SkuId);
                Require(got.PlanId == plan && got.Version == version && got.TaxMode == mode && got.Currency == "VND"
                    && got.QuoteUnitPrice == want.Price && got.UnitPriceSnapshot == want.Price && got.TaxRate == want.Rate
                    && got.TermsDays == terms && got.CreditCap == cap && got.SourceBase == want.Base && got.AllocatedDiscount == want.Discount
                    && got.NetAmount == want.Net && got.TaxAmount == want.Tax && got.GrossAmount == want.Gross
                    && got.PolicyVersion == version && got.PolicyId == got.QuotePolicyId && got.SourceHash == Sha(got.PolicyPayload),
                    "Confirm pricing or immutable policy hash differs from the independent literal oracle.");
            }
            return new { order, expected, actual };
        }
    }

    private static async Task<(int Status, JsonElement? Body)> Send(App03DevHost host, string path, object? input, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(input is null ? HttpMethod.Get : HttpMethod.Post, host.WebUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (input is not null) request.Content = JsonContent.Create(input);
        using var response = await host.Client.SendAsync(request, ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        JsonElement? body = null;
        if (!string.IsNullOrWhiteSpace(text) && response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true)
            body = JsonSerializer.Deserialize<JsonElement>(text);
        return ((int)response.StatusCode, body);
    }

    private static async Task<JsonElement> RawCommercial(SqlConnection db, Guid[] customers, Guid[] commands, CancellationToken ct) =>
        await JsonSql(db, """
            SELECT
              JSON_QUERY((SELECT p.* FROM dbo.App03CommercialProposal p WHERE p.TenantId=@Tenant AND p.CustomerId IN @Customers ORDER BY p.Id FOR JSON PATH,INCLUDE_NULL_VALUES)) AS proposals,
              JSON_QUERY((SELECT a.* FROM dbo.App03CommercialApproval a JOIN dbo.App03CommercialProposal p ON p.TenantId=a.TenantId AND p.Id=a.ProposalId
                WHERE p.TenantId=@Tenant AND p.CustomerId IN @Customers ORDER BY a.ProposalId FOR JSON PATH,INCLUDE_NULL_VALUES)) AS approvals,
              JSON_QUERY((SELECT p.* FROM dbo.F04PricePlan p WHERE p.TenantId=@Tenant AND p.CustomerId IN @Customers ORDER BY p.CustomerId,p.Version FOR JSON PATH,INCLUDE_NULL_VALUES)) AS plans,
              JSON_QUERY((SELECT q.* FROM dbo.C2CommercialPolicy q WHERE q.TenantId=@Tenant AND q.CustomerId IN @Customers ORDER BY q.CustomerId,q.SkuId,q.Version FOR JSON PATH,INCLUDE_NULL_VALUES)) AS quotes,
              JSON_QUERY((SELECT l.* FROM dbo.F04PlanQuote l JOIN dbo.F04PricePlan p ON p.TenantId=l.TenantId AND p.Id=l.PlanId
                WHERE p.TenantId=@Tenant AND p.CustomerId IN @Customers ORDER BY l.PlanId,l.PolicyId FOR JSON PATH,INCLUDE_NULL_VALUES)) AS links,
              JSON_QUERY((SELECT c.TenantId,c.ActorId,c.CommandId,c.Kind,c.HashVersion,CONVERT(varchar(64),c.RequestHash,2) AS requestHashSha256,
                c.HttpStatus,c.Code,c.ResultId,c.Revision,c.CompletedAtUtc FROM dbo.C1Command c WHERE c.TenantId=@Tenant AND
                (c.CommandId IN @Commands OR c.ResultId IN(SELECT p.Id FROM dbo.App03CommercialProposal p WHERE p.TenantId=@Tenant AND p.CustomerId IN @Customers)
                OR c.ResultId IN(SELECT p.Id FROM dbo.F04PricePlan p WHERE p.TenantId=@Tenant AND p.CustomerId IN @Customers))
                ORDER BY c.ActorId,c.CommandId FOR JSON PATH,INCLUDE_NULL_VALUES)) AS outcomes
            FOR JSON PATH,WITHOUT_ARRAY_WRAPPER;
            """, new { Tenant, Customers = customers, Commands = commands }, ct);

    private static Task<JsonElement> RawOrder(SqlConnection db, Guid order, CancellationToken ct) => JsonSql(db, """
        SELECT
          JSON_QUERY((SELECT o.* FROM dbo.AOrder o WHERE o.TenantId=@Tenant AND o.Id=@Order FOR JSON PATH,INCLUDE_NULL_VALUES)) AS orders,
          JSON_QUERY((SELECT l.* FROM dbo.AOrderLine l WHERE l.TenantId=@Tenant AND l.AOrderId=@Order ORDER BY l.Id FOR JSON PATH,INCLUDE_NULL_VALUES)) AS lines,
          JSON_QUERY((SELECT s.* FROM dbo.AConfirmedLineSnapshot s WHERE s.TenantId=@Tenant AND s.AOrderId=@Order ORDER BY s.AOrderLineId FOR JSON PATH,INCLUDE_NULL_VALUES)) AS confirmed,
          JSON_QUERY((SELECT c.* FROM dbo.C2LinePolicy c JOIN dbo.AOrderLine l ON l.TenantId=c.TenantId AND l.Id=c.OrderLineId
            WHERE l.TenantId=@Tenant AND l.AOrderId=@Order ORDER BY c.OrderLineId FOR JSON PATH,INCLUDE_NULL_VALUES)) AS policies,
          JSON_QUERY((SELECT f.* FROM dbo.F04PriceLine f JOIN dbo.AOrderLine l ON l.TenantId=f.TenantId AND l.Id=f.OrderLineId
            WHERE l.TenantId=@Tenant AND l.AOrderId=@Order ORDER BY f.OrderLineId FOR JSON PATH,INCLUDE_NULL_VALUES)) AS prices,
          JSON_QUERY((SELECT c.* FROM dbo.C2Confirmation c WHERE c.TenantId=@Tenant AND c.OrderId=@Order FOR JSON PATH,INCLUDE_NULL_VALUES)) AS confirmations
        FOR JSON PATH,WITHOUT_ARRAY_WRAPPER;
        """, new { Tenant, Order = order }, ct);

    private static async Task<JsonElement> JsonSql(SqlConnection db, string sql, object args, CancellationToken ct) =>
        JsonSerializer.Deserialize<JsonElement>(string.Concat(await db.QueryAsync<string>(new CommandDefinition(sql, args, cancellationToken: ct))));
    private static string Sha(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException("Commercial oracle: " + message);
    }

    private sealed record HttpWitness(string Name, string Path, JsonElement? Input, int? ExpectedStatus, string? ExpectedCode, int ActualStatus, JsonElement? Body);
    private sealed record GrantSql(string TenantId, string ActorId, bool IsActive);
    private sealed record ExpectedQuote(Guid SkuId, decimal Price, decimal TaxRate);
    private sealed record ExpectedPrice(Guid SkuId, decimal Price, decimal Rate, long Base, long Discount, long Net, long Tax, long Gross);
    private sealed record ProposalSql(Guid Id, Guid CustomerId, string Maker, Guid CommandId, int ExpectedVersion, string Payload, DateTime ProposedAtUtc);
    private sealed record ProposalProof(App03CommercialProposalInput Input, C1Outcome Outcome, string Hash, ProposalSql Sql);
    private sealed record PlanSql(Guid Id, Guid CustomerId, int Version, string TaxMode, long OrderDiscount,
        DateTime EffectiveFromUtc, DateTime EffectiveUntilUtc, string Maker, string Checker, DateTime ApprovedAtUtc, string EvidenceRef);
    private sealed record ApprovalSql(Guid ProposalId, string Maker, string Checker, Guid CommandId, Guid PlanId, DateTime ApprovedAtUtc);
    private sealed record QuoteSql(Guid Id, Guid CustomerId, Guid SkuId, int Version, string Decision, DateTime EffectiveFromUtc,
        DateTime EffectiveUntilUtc, string Maker, string Checker, DateTime ApprovedAtUtc, string EvidenceRef, decimal UnitPrice,
        decimal DiscountPerUnit, decimal TaxRate, int TermsDays, decimal CreditCap, string SellerTimeZone);
    private sealed record CommandSql(string ActorId, Guid CommandId, string Kind, int HashVersion, string Hash, int HttpStatus, string Code, Guid? ResultId, int? Revision);
    private sealed record PriceSql(Guid SkuId, Guid PlanId, int Version, string TaxMode, string Currency, decimal QuoteUnitPrice,
        decimal TaxRate, int TermsDays, decimal CreditCap, long SourceBase, long AllocatedDiscount, long NetAmount, long TaxAmount,
        long GrossAmount, Guid QuotePolicyId, Guid PolicyId, int PolicyVersion, decimal UnitPriceSnapshot, string PolicyPayload, string SourceHash);
}
