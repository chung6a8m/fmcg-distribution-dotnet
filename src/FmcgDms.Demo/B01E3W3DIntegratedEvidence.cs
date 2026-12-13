using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// W3D first slice only: continue W3C's real owned session, never create
// another sale/offer, reset data, seed a posting or lift the admission fence.
internal sealed class B01E3W3DIntegratedEvidence(DemoRun run, string folder, string root)
{
    internal sealed record Subject(string Tenant, Guid Trip, Guid Warehouse, Guid Sku, Guid Vehicle, Guid Right, Guid SaleSource);
    private sealed record Reply(int Status, JsonElement Body);
    private sealed record Facts(decimal MainQty, decimal MainCost, decimal VehicleQty, decimal VehicleCost,
        decimal Granted, decimal Consumed, decimal Released, decimal NeverLoaded, decimal Returned,
        decimal ReturnCost, decimal EarlyReturned, decimal PoolQty, decimal PoolAllocated, int Closures,
        int Receipts, int Acceptances,
        decimal Custody, decimal Fund, decimal Outstanding, string TripStatus);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] BusinessTables = [
        "Trip", "StockPool", "StockRight", "BQuota", "PhysicalStockOpening", "PhysicalStockBalance",
        "PhysicalStockMovement", "BusinessSource", "BusinessSourceLine", "LedgerEffect", "TripManifest",
        "TripManifestLine", "F03Lot", "F03LotHold", "F03LotLoad", "F03LotIssue", "SaleDelivery",
        "DeliveryStockIssue", "ReceivableOpenItem", "CashReceipt", "ReceiptAllocation",
        "CashHandoverOffer", "CashHandoverAcceptance", "CashierCountEvidence", "D2ShipToBinding",
        "VerifiedCashEvidence", "B01E3CashDiscrepancy", "B01E3CashDiscrepancyAction", "B01E3CashDiscrepancyRecount",
        "D3BQuotaRelease", "D3TripUnloadLine", "App03LotUnload", "App05TripClosure"];
    private readonly List<object> journeys = [];
    private readonly List<object> observations = [];
    private bool finished;
    private object? finance;
    private object? close;
    private object? nextDay;
    private object? mismatchClose;

    internal async Task<App03DevHost> Execute(App03DevHost host, Subject[] subjects,
        Func<App03DevHost, bool, Task<(App03DevHost Host, DateTime Before, DateTime Published, DateTime Retry, DateTime SameDay)>> transition,
        CancellationToken ct)
    {
        Require(subjects.Length == 2 && subjects.Select(s => s.Tenant).ToHashSet().SetEquals(DemoRun.Tenants),
            "exact two-tenant inventory");
        foreach (var s in subjects.OrderBy(s => s.Tenant, StringComparer.Ordinal))
        {
            bool exact = s.Tenant == "tenant-a";
            string warehouseToken = exact ? host.ReceiverToken : host.PeerToken;
            string opsToken = host.CloseCredentials![exact ? "OPS" : "PEER_OPS"];
            var identity = await Send(host, warehouseToken, "/api/synthetic/app03/session", ct);
            Require(identity.Status == 200, "warehouse identity");
            string actor = identity.Body.GetProperty("actorId").GetString()
                ?? throw new InvalidOperationException("Missing warehouse actor.");
            var command = new { producerId = actor, commandId = Guid.NewGuid().ToString("D"),
                sourceNumber = "W3D-" + Guid.NewGuid().ToString("N"), tripId = s.Trip };
            var before = await Read(s, ct);
            Require(before is { MainQty: 6, MainCost: 72000, VehicleQty: 2, VehicleCost: 24000,
                Granted: 5, Consumed: 2, Released: 0, NeverLoaded: 0, Returned: 0, ReturnCost: 0,
                EarlyReturned: 0, PoolQty: 6, Closures: 0, Receipts: 1, Outstanding: 0 }, "pre-return SQL");
            Require(before.Acceptances == (exact ? 1 : 0) && before.Custody == (exact ? 0 : 40000)
                && before.Fund == (exact ? 40000 : 0), "pre-return cash");
            var start = await Capture(ct);
            var result = await Send(host, warehouseToken, "/api/synthetic/app02d3/unload", ct, command);
            observations.Add(new { s.Tenant, stage = "unload", request = command, response = result });
            var after = await Read(s, ct);
            var committed = await Capture(ct);
            Require(Peer(start, s).SequenceEqual(Peer(committed, s)), "peer mutated by unload");
            Require(result.Body.ValueKind == JsonValueKind.Object, "missing D3 outcome");
            if (exact)
            {
                Require(result.Status == 200 && result.Body.GetProperty("status").GetString() == "APPLIED"
                    && result.Body.GetProperty("outcomeCode").GetString() == "TRIP_REMAINDER_UNLOADED"
                    && !result.Body.GetProperty("replayed").GetBoolean(), "exact unload outcome");
                Guid sourceId = result.Body.GetProperty("sourceId").GetGuid();
                await using var db = new SqlConnection(run.Connection(s.Tenant));
                int sourceRows = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                    SELECT COUNT(*) FROM dbo.BusinessSource WHERE TenantId=@Tenant AND TripId=@Trip AND Id=@SourceId
                    """, new { s.Tenant, s.Trip, SourceId = sourceId }, cancellationToken: ct));
                Require(sourceRows == 1, "unload source binding");
                observations.Add(new { s.Tenant, stage = "unload-source", sourceId, sourceRows });
                Require(after == (before with { MainQty = 8, MainCost = 96000, VehicleQty = 0,
                    VehicleCost = 0, Released = 3, NeverLoaded = 1, Returned = 2, ReturnCost = 24000,
                    EarlyReturned = 2, PoolQty = 8, PoolAllocated = 0, TripStatus = "RECONCILING" }), "exact unload SQL");
            }
            else
            {
                Require(result.Status is 200 or 422 && result.Body.GetProperty("status").GetString() == "REJECTED"
                    && result.Body.GetProperty("reasonCode").GetString() == "CASH_HANDOVER_PENDING"
                    && result.Body.GetProperty("sourceId").ValueKind == JsonValueKind.Null
                    && !result.Body.GetProperty("replayed").GetBoolean(), "mismatch unload not fenced");
                Require(before == after && BusinessOnly(start).SequenceEqual(BusinessOnly(committed)),
                    "rejected unload mutated business state");
            }

            var replay = await Send(host, warehouseToken, "/api/synthetic/app02d3/unload", ct, command);
            observations.Add(new { s.Tenant, stage = "unload-replay", request = command, response = replay });
            var replayed = await Capture(ct);
            Require(result.Status == replay.Status && replay.Body.GetProperty("replayed").GetBoolean()
                && replay.Body.GetProperty("status").GetString() == result.Body.GetProperty("status").GetString()
                && replay.Body.GetProperty("outcomeCode").GetString() == result.Body.GetProperty("outcomeCode").GetString()
                && replay.Body.GetProperty("reasonCode").GetRawText() == result.Body.GetProperty("reasonCode").GetRawText()
                && replay.Body.GetProperty("sourceId").GetRawText() == result.Body.GetProperty("sourceId").GetRawText()
                && committed.SequenceEqual(replayed), "same-body unload replay");
            var readiness = await Send(host, opsToken, "/api/synthetic/app05/trip-close/trips/" + s.Trip, ct);
            observations.Add(new { s.Tenant, stage = "readiness", response = readiness });
            Require(readiness.Status == 200 && readiness.Body.GetProperty("tripId").GetGuid() == s.Trip
                && !readiness.Body.GetProperty("canClose").GetBoolean(), "closure readiness before finance");
            var afterReadiness = await Capture(ct);
            Require(replayed.SequenceEqual(afterReadiness), "readiness mutated business state");
            if (!exact) mismatchClose = await RejectMismatchClose(host, s, opsToken, readiness, afterReadiness, ct);
            journeys.Add(new { subject = s, before, after, start, committed, replayed, afterReadiness, exact });
        }
        var positive = subjects.Single(s => s.Tenant == "tenant-a");
        finance = await VerifyFinance(host, positive, ct);
        var beforeClock = await Capture(ct);
        var clock = await transition(host, false);
        host = clock.Host;
        var afterClock = await Capture(ct);
        Require(clock.Before == App03DayBootstrap.Clock(App03DayBootstrap.FirstDay) &&
            clock.Published == clock.Before.AddHours(1) && clock.Published == clock.Retry &&
            clock.Published == clock.SameDay && beforeClock.SequenceEqual(afterClock),
            "persistent intra-day cutoff and exact same-day replay");
        close = await ReconcileAndClose(host, positive, clock.Published, beforeClock, afterClock, ct);
        var original = await ReadClosedJourney(positive, ct);
        var next = await transition(host, true);
        host = next.Host;
        Require(next.Before == clock.Published &&
            next.Published == App03DayBootstrap.Clock(App03DayBootstrap.FirstDay.AddDays(1)) &&
            next.Published == next.Retry && next.Retry == next.SameDay, "actual NextDay and replay");
        var afterNext = await ReadClosedJourney(positive, ct);
        Require(JsonElement.DeepEquals(original, afterNext), "NextDay changed original closed journey");
        var originalClosure = await Send(host, host.CloseCredentials!["OPS"],
            "/api/synthetic/app05/trip-close/trips/" + positive.Trip + "/closure", ct);
        Require(originalClosure.Status == 200 &&
            originalClosure.Body.GetProperty("closure").GetProperty("status").GetString() == "CLOSED" &&
            originalClosure.Body.GetProperty("currentOpenWorkCount").GetInt32() == 0, "original closure recovery");
        nextDay = new { before = next.Before, published = next.Published, retry = next.Retry, sameDay = next.SameDay,
            original, afterNext, originalClosure };
        finished = true;
        return host;
    }

    // A readiness read alone does not prove a rejected closure.
    private async Task<object> RejectMismatchClose(App03DevHost host, Subject s, string token,
        Reply readiness, DevF01Evidence.TableState[] before, CancellationToken ct)
    {
        const string actor = "app05-tenant-ops";
        string path = "/api/synthetic/app05/trip-close/trips/" + s.Trip.ToString("D") + "/close";
        string revision = readiness.Body.GetProperty("revision").GetString()
            ?? throw new InvalidOperationException("Missing W3D close revision.");
        var input = new { commandId = Guid.NewGuid(), expectedRevision = revision };
        DevF01Evidence.TableState[] financeBefore = [.. await CapturePeerFinance(ct, "tenant-a"),
            .. await CapturePeerFinance(ct, "tenant-b")];
        await run.Verify(s.Tenant, app03Session: true);
        await using var db = new SqlConnection(run.Connection(s.Tenant));
        var args = new { s.Tenant, s.Trip, Actor = actor, input.commandId };
        const string journalSql = """
            SELECT TenantId,TripId,ActorId,CommandId,Code,CONVERT(varchar(64),PayloadHash,2) PayloadHash
            FROM dbo.App05TripCloseRejection WHERE TenantId=@Tenant AND ActorId=@Actor AND CommandId=@CommandId
            """;
        var journalBefore = await ReadRows(db, journalSql, args, ct);
        Require(journalBefore.GetArrayLength() == 0, "fresh mismatch close command");
        var rejected = await Send(host, token, path, ct, input);
        Require(rejected.Status == 409 && rejected.Body.GetProperty("code").GetString() == "TRIP_CLOSE_NOT_READY",
            "actual mismatch closure must be rejected");
        var journal = await ReadRows(db, journalSql, args, ct);
        Require(journal.GetArrayLength() == 1 && journal[0].GetProperty("TripId").GetGuid() == s.Trip &&
            journal[0].GetProperty("CommandId").GetGuid() == input.commandId &&
            journal[0].GetProperty("Code").GetString() == "TRIP_CLOSE_NOT_READY", "durable mismatch closure rejection");
        var rejectedState = await Capture(ct);
        var replay = await Send(host, token, path, ct, input);
        var replayJournal = await ReadRows(db, journalSql, args, ct);
        var replayState = await Capture(ct);
        DevF01Evidence.TableState[] financeAfter = [.. await CapturePeerFinance(ct, "tenant-a"),
            .. await CapturePeerFinance(ct, "tenant-b")];
        Require(replay.Status == 409 && JsonElement.DeepEquals(rejected.Body, replay.Body) &&
            JsonElement.DeepEquals(journal, replayJournal) && before.SequenceEqual(rejectedState) &&
            rejectedState.SequenceEqual(replayState) && financeBefore.SequenceEqual(financeAfter),
            "mismatch closure/replay changed protected state");
        return new { s.Tenant, s.Trip, actor, path, request = input, rejected, replay,
            journalBefore, journal, replayJournal, before, rejectedState, replayState, financeBefore, financeAfter };
    }

    // The first downstream browser slice posts only the original exact-cash
    // B delivery. D4 reconciliation and APP-05 closure require a valid later
    // cutoff in the same business day; a posted source is not reconciled.
    private sealed record FinanceSnapshot(JsonElement Source, JsonElement Receipts,
        JsonElement Postings, JsonElement ReportLines, JsonElement Journal);

    private async Task<object> VerifyFinance(App03DevHost host, Subject s, CancellationToken ct)
    {
        await run.Verify(s.Tenant, app03Session: true);
        await using var db = new SqlConnection(run.Connection(s.Tenant));
        var beforeSource = await ReadRows(db, """
            SELECT c.DeliveryId,c.SourceLineId,c.OccurredAt,c.RecordedAt,c.Quantity,c.Gross,c.Ar,c.Cost,c.Hash,
                d.BusinessSourceId,d.TripId
            FROM d4app.CommittedSource c JOIN dbo.SaleDelivery d
                ON d.Id=c.DeliveryId AND d.BusinessSourceLineId=c.SourceLineId
            WHERE d.TenantId=@Tenant AND d.TripId=@Trip AND d.BusinessSourceId=@SaleSource
            """, s, ct);
        Require(beforeSource.GetArrayLength() == 1, "one original D4 source");
        var line = beforeSource[0];
        Guid deliveryId = line.GetProperty("DeliveryId").GetGuid();
        Guid sourceLineId = line.GetProperty("SourceLineId").GetGuid();
        Require(line.GetProperty("Quantity").GetDecimal() == 2 && line.GetProperty("Gross").GetDecimal() == 40000
            && line.GetProperty("Ar").GetDecimal() == 0 && line.GetProperty("Cost").GetDecimal() == 24000,
            "D4 source amounts");
        var before = await ReadFinance(db, s, deliveryId, sourceLineId, ct);
        Require(before.Receipts.GetArrayLength() == 0 && before.Postings.GetArrayLength() == 0
            && before.ReportLines.GetArrayLength() == 0 && before.Journal.GetArrayLength() == 0,
            "D4 source has no prior finance effects");
        var businessBefore = await Capture(ct);
        var peerBefore = await CapturePeerFinance(ct);
        string browserFolder = Directory.CreateDirectory(Path.Combine(folder, "w3d-finance", s.Tenant)).FullName;
        var info = new ProcessStartInfo("node") { WorkingDirectory = Path.Combine(root, "web"),
            UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "node_modules/@playwright/test/cli.js", "test",
            "--config", "playwright.b01e3-w3d-finance.config.ts" }) info.ArgumentList.Add(arg);
        info.Environment["APP02C1_WEB_URL"] = host.WebUrl;
        info.Environment["APP02C1_RUN_ID"] = run.Id;
        info.Environment["B01W3D_FINANCE_DIR"] = browserFolder;
        info.Environment["B01W3D_TRIP"] = s.Trip.ToString("D");
        info.Environment["B01W3D_DELIVERY"] = deliveryId.ToString("D");
        info.Environment["B01W3D_SOURCE_LINE"] = sourceLineId.ToString("D");
        info.Environment["APP03_ACCOUNTANT_TOKEN"] = host.FinanceCredentials!["ACCOUNTANT"];
        using var process = Process.Start(info) ?? throw new InvalidOperationException("W3D finance Chromium unavailable.");
        try
        {
            await process.WaitForExitAsync(ct);
            Require(process.ExitCode == 0, "W3D finance Chromium failed");
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
        var browser = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(
            Path.Combine(browserFolder, "browser.json"), ct), Json);
        Require(browser.GetProperty("status").GetString() == "PASS" && browser.GetProperty("runId").GetString() == run.Id
            && browser.GetProperty("tenant").GetString() == s.Tenant && browser.GetProperty("trip").GetGuid() == s.Trip
            && browser.GetProperty("delivery").GetGuid() == deliveryId
            && browser.GetProperty("sourceLine").GetGuid() == sourceLineId, "finance browser scope");
        var after = await ReadFinance(db, s, deliveryId, sourceLineId, ct);
        Require(JsonElement.DeepEquals(before.Source, after.Source)
            && after.Receipts.GetArrayLength() == 1 && after.Postings.GetArrayLength() == 1
            && after.ReportLines.GetArrayLength() == 0 && after.Journal.GetArrayLength() == 2,
            "one receipt, one base posting, no reconciliation");
        var receipt = after.Receipts[0];
        var posting = after.Postings[0];
        Require(receipt.GetProperty("DeliveryId").GetGuid() == deliveryId
            && receipt.GetProperty("SourceLineId").GetGuid() == sourceLineId
            && posting.GetProperty("SourceLineId").GetGuid() == sourceLineId
            && posting.GetProperty("ReceiptId").GetGuid() == receipt.GetProperty("Id").GetGuid()
            && posting.GetProperty("Kind").GetString() == "BASE"
            && posting.GetProperty("Mapping").GetString() == "DELIVERY", "finance SQL lineage");
        foreach (var row in new[] { receipt, posting })
            Require(row.GetProperty("Quantity").GetDecimal() == 2 && row.GetProperty("Gross").GetDecimal() == 40000
                && row.GetProperty("Ar").GetDecimal() == 0 && row.GetProperty("Cost").GetDecimal() == 24000,
                "finance SQL amounts");
        var businessAfter = await Capture(ct);
        var peerAfter = await CapturePeerFinance(ct);
        Require(businessBefore.SequenceEqual(businessAfter) && peerBefore.SequenceEqual(peerAfter),
            "finance changed application business or peer D4 state");
        var readiness = await Send(host, host.CloseCredentials!["OPS"],
            "/api/synthetic/app05/trip-close/trips/" + s.Trip, ct);
        Require(readiness.Status == 200 && !readiness.Body.GetProperty("canClose").GetBoolean()
            && readiness.Body.GetProperty("work").EnumerateArray().Any(w =>
                w.GetProperty("sourceKind").GetString() == "D4_RECONCILIATION"
                && w.GetProperty("sourceId").GetGuid() == sourceLineId), "posting cannot substitute reconciliation");
        var businessAfterReadiness = await Capture(ct);
        var peerAfterReadiness = await CapturePeerFinance(ct);
        var financeAfterReadiness = await ReadFinance(db, s, deliveryId, sourceLineId, ct);
        Require(businessAfter.SequenceEqual(businessAfterReadiness) && peerAfter.SequenceEqual(peerAfterReadiness)
            && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(after, Json),
                JsonSerializer.SerializeToElement(financeAfterReadiness, Json)), "finance readiness read changed state");
        return new { subject = s, deliveryId, sourceLineId, before, after, browser, businessBefore,
            businessAfter, peerBefore, peerAfter, readiness, businessAfterReadiness,
            peerAfterReadiness, financeAfterReadiness };
    }

    private async Task<object> ReconcileAndClose(App03DevHost host, Subject s, DateTime cutoff,
        DevF01Evidence.TableState[] beforeClock, DevF01Evidence.TableState[] afterClock, CancellationToken ct)
    {
        await run.Verify(s.Tenant, app03Session: true);
        await using var db = new SqlConnection(run.Connection(s.Tenant));
        var source = await ReadRows(db, """
            SELECT c.DeliveryId,c.SourceLineId,c.OccurredAt,c.RecordedAt,c.Quantity,c.Gross,c.Ar,c.Cost,c.Hash
            FROM d4app.CommittedSource c JOIN dbo.SaleDelivery d
                ON d.Id=c.DeliveryId AND d.BusinessSourceLineId=c.SourceLineId
            WHERE d.TenantId=@Tenant AND d.TripId=@Trip AND d.BusinessSourceId=@SaleSource
            """, s, ct);
        Require(source.GetArrayLength() == 1, "original D4 close source");
        var row = source[0];
        Guid delivery = row.GetProperty("DeliveryId").GetGuid(), line = row.GetProperty("SourceLineId").GetGuid();
        var financeBefore = await ReadFinance(db,s,delivery,line,ct);
        Require(financeBefore.Receipts.GetArrayLength()==1 && financeBefore.Postings.GetArrayLength()==1
            && financeBefore.ReportLines.GetArrayLength()==0, "resume retains un-reconciled receipt/post");
        var factsBefore = await Read(s, ct);
        Require(factsBefore.TripStatus == "RECONCILING" && factsBefore.Closures == 0, "before close");
        var peerFinanceBefore = await CapturePeerFinance(ct);
        var protectedBefore = await Capture(ct);
        string browserFolder = Directory.CreateDirectory(Path.Combine(folder,"w3d-close",s.Tenant)).FullName;
        var info = new ProcessStartInfo("node") { WorkingDirectory = Path.Combine(root,"web"),
            UseShellExecute=false, CreateNoWindow=true };
        foreach(var arg in new[]{"node_modules/@playwright/test/cli.js","test","--config","playwright.b01e3-w3d-close.config.ts"})
            info.ArgumentList.Add(arg);
        info.Environment["APP02C1_WEB_URL"]=host.WebUrl;
        info.Environment["APP02C1_RUN_ID"]=run.Id;
        info.Environment["B01W3D_CLOSE_DIR"]=browserFolder;
        info.Environment["B01W3D_TRIP"]=s.Trip.ToString("D");
        info.Environment["B01W3D_DELIVERY"]=delivery.ToString("D");
        info.Environment["B01W3D_SOURCE_LINE"]=line.ToString("D");
        info.Environment["B01W3D_CUTOFF"]=cutoff.ToString("O");
        info.Environment["APP03_RECONCILER_TOKEN"]=host.FinanceCredentials!["RECONCILER"];
        info.Environment["APP03_OPS_TOKEN"]=host.CloseCredentials!["OPS"];
        using var process=Process.Start(info)??throw new InvalidOperationException("W3D close Chromium unavailable.");
        try { await process.WaitForExitAsync(ct); Require(process.ExitCode==0,"W3D close Chromium failed"); }
        finally { if(!process.HasExited){process.Kill(entireProcessTree:true);await process.WaitForExitAsync();} }
        var browser=JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(Path.Combine(browserFolder,"browser.json"),ct),Json);
        Require(browser.GetProperty("status").GetString()=="PASS" && browser.GetProperty("runId").GetString()==run.Id
            && browser.GetProperty("tenant").GetString()==s.Tenant && browser.GetProperty("trip").GetGuid()==s.Trip
            && browser.GetProperty("sourceLine").GetGuid()==line && browser.GetProperty("delivery").GetGuid()==delivery,
            "close browser scope");
        Guid reportId=browser.GetProperty("reconcile").GetProperty("response").GetProperty("report").GetProperty("id").GetGuid();
        var reports=await ReadRows(db,"SELECT * FROM d4app.AccountingReport WHERE Id=@ReportId",new{ReportId=reportId},ct);
        Require(reports.GetArrayLength()==1 && reports[0].GetProperty("Status").GetString()=="RECONCILED_OK"
            && reports[0].GetProperty("ExpectedCount").GetInt32()==1 && reports[0].GetProperty("OkCount").GetInt32()==1
            && reports[0].GetProperty("CreatedAt").GetDateTimeOffset().UtcDateTime==cutoff, "nonempty same-day reconciliation");
        var financeAfter=await ReadFinance(db,s,delivery,line,ct);
        Require(JsonElement.DeepEquals(financeBefore.Source,financeAfter.Source)
            && JsonElement.DeepEquals(financeBefore.Receipts,financeAfter.Receipts)
            && JsonElement.DeepEquals(financeBefore.Postings,financeAfter.Postings)
            && JsonElement.DeepEquals(financeBefore.Journal,financeAfter.Journal)
            && financeAfter.ReportLines.GetArrayLength()==1,"reconciliation keeps original receipt/post");
        var matched=financeAfter.ReportLines[0];
        Require(matched.GetProperty("ReportId").GetGuid()==reportId && matched.GetProperty("DeliveryId").GetGuid()==delivery
            && matched.GetProperty("SourceLineId").GetGuid()==line
            && matched.GetProperty("ReceiptId").GetGuid()==financeBefore.Receipts[0].GetProperty("Id").GetGuid()
            && matched.GetProperty("PostingId").GetGuid()==financeBefore.Postings[0].GetProperty("Id").GetGuid()
            && matched.GetProperty("Status").GetString()=="RECONCILED_OK", "D4 report original keys");
        foreach(var (field,value) in new (string,decimal)[]{("Quantity",2),("Gross",40000),("Ar",0),("Cost",24000)})
            Require(matched.GetProperty("Expected"+field).GetDecimal()==value
                && matched.GetProperty("Actual"+field).GetDecimal()==value
                && matched.GetProperty("Diff"+field).GetDecimal()==0,"D4 literal "+field);
        var closed=await ReadClosedJourney(s,ct);
        var closure=closed.GetProperty("closure");
        Require(closure.GetArrayLength()==1 && closure[0].GetProperty("Status").GetString()=="CLOSED"
            && closure[0].GetProperty("OpenWorkCount").GetInt32()==0
            && closure[0].GetProperty("ClosedAt").GetDateTimeOffset().UtcDateTime==cutoff
            && closure[0].GetProperty("ClosureId").GetGuid()==browser.GetProperty("close").GetProperty("response").GetProperty("closureId").GetGuid(),
            "durable exact original closure");
        var factsAfter=await Read(s,ct);
        Require(factsAfter==(factsBefore with {Closures=1,TripStatus="CLOSED"}),"closure has no stock or money effects");
        var protectedAfter=await Capture(ct);
        var peerFinanceAfter=await CapturePeerFinance(ct);
        Require(Peer(protectedBefore,s).SequenceEqual(Peer(protectedAfter,s)) &&
            protectedBefore.Where(x=>x.Table is not ("Trip" or "App05TripClosure" or "BusinessCommand"))
                .SequenceEqual(protectedAfter.Where(x=>x.Table is not ("Trip" or "App05TripClosure" or "BusinessCommand"))) &&
            peerFinanceBefore.SequenceEqual(peerFinanceAfter),"closure changed protected business or peer state");
        return new { subject=s, cutoff,beforeClock,afterClock,financeBefore,financeAfter,reports,closed,browser,
            factsBefore,factsAfter,protectedBefore,protectedAfter,peerFinanceBefore,peerFinanceAfter };
    }

    private async Task<JsonElement> ReadClosedJourney(Subject s, CancellationToken ct)
    {
        await run.Verify(s.Tenant, app03Session:true);
        await using var db=new SqlConnection(run.Connection(s.Tenant));
        var args=new {s.Tenant,s.Trip,s.SaleSource};
        return JsonSerializer.SerializeToElement(new {
            closure=await ReadRows(db,"SELECT * FROM dbo.App05TripClosure WHERE TenantId=@Tenant AND TripId=@Trip",args,ct),
            trip=await ReadRows(db,"SELECT * FROM dbo.Trip WHERE TenantId=@Tenant AND Id=@Trip",args,ct),
            sources=await ReadRows(db,"SELECT * FROM dbo.BusinessSource WHERE TenantId=@Tenant AND TripId=@Trip ORDER BY Id",args,ct),
            sale=await ReadRows(db,"SELECT * FROM dbo.SaleDelivery WHERE TenantId=@Tenant AND BusinessSourceId=@SaleSource",args,ct),
            ledger=await ReadRows(db,"""
                SELECT e.* FROM dbo.LedgerEffect e JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                JOIN dbo.BusinessSource b ON b.TenantId=l.TenantId AND b.Id=l.BusinessSourceId
                WHERE b.TenantId=@Tenant AND b.TripId=@Trip ORDER BY e.Id
                """,args,ct)
        },Json);
    }

    private static async Task<FinanceSnapshot> ReadFinance(SqlConnection db, Subject s, Guid deliveryId,
        Guid sourceLineId, CancellationToken ct)
    {
        var args = new { s.Tenant, s.Trip, s.SaleSource, DeliveryId = deliveryId, SourceLineId = sourceLineId };
        return new(
            await ReadRows(db, """
                SELECT c.DeliveryId,c.SourceLineId,c.OccurredAt,c.RecordedAt,c.Quantity,c.Gross,c.Ar,c.Cost,c.Hash,
                    d.BusinessSourceId,d.TripId
                FROM d4app.CommittedSource c JOIN dbo.SaleDelivery d
                    ON d.Id=c.DeliveryId AND d.BusinessSourceLineId=c.SourceLineId
                WHERE d.TenantId=@Tenant AND d.TripId=@Trip AND d.BusinessSourceId=@SaleSource
                    AND c.DeliveryId=@DeliveryId AND c.SourceLineId=@SourceLineId
                """, args, ct),
            await ReadRows(db, "SELECT * FROM d4accounting.Receipt WHERE SourceLineId=@SourceLineId", args, ct),
            await ReadRows(db, "SELECT * FROM d4accounting.Posting WHERE SourceLineId=@SourceLineId", args, ct),
            await ReadRows(db, "SELECT * FROM d4app.AccountingReportLine WHERE SourceLineId=@SourceLineId", args, ct),
            await ReadRows(db, "SELECT * FROM d4accounting.Journal WHERE SourceLineId=@SourceLineId ORDER BY Id", args, ct));
    }

    private async Task<DevF01Evidence.TableState[]> CapturePeerFinance(CancellationToken ct, string tenant = "tenant-b")
    {
        await run.Verify(tenant, app03Session: true);
        await using var db = new SqlConnection(run.Connection(tenant));
        var result = new List<DevF01Evidence.TableState>();
        foreach (var (schema, table) in new (string, string)[] {
            ("d4accounting", "Receipt"), ("d4accounting", "Posting"), ("d4accounting", "Journal"),
            ("d4app", "AccountingReport"), ("d4app", "AccountingReportLine"), ("d4app", "AccountingCase"),
            ("d4app", "AccountingCorrection") })
        {
            var rows = (await db.QueryAsync<string>(new CommandDefinition($"""
                SELECT (SELECT source.* FOR JSON PATH, WITHOUT_ARRAY_WRAPPER, INCLUDE_NULL_VALUES)
                FROM [{schema}].[{table}] source
                """, cancellationToken: ct))).Order(StringComparer.Ordinal).ToArray();
            result.Add(new(tenant, schema + "." + table, rows.LongLength,
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(rows))))));
        }
        return result.ToArray();
    }

    private static async Task<JsonElement> ReadRows(SqlConnection db, string query, object args, CancellationToken ct)
    {
        string raw = await db.QuerySingleAsync<string>(new CommandDefinition(
            "SELECT ISNULL((" + query + " FOR JSON PATH, INCLUDE_NULL_VALUES),N'[]')", args, cancellationToken: ct));
        using var document = JsonDocument.Parse(raw);
        return document.RootElement.Clone();
    }

    private static IEnumerable<DevF01Evidence.TableState> Peer(DevF01Evidence.TableState[] rows, Subject s) =>
        rows.Where(r => r.Tenant != s.Tenant);
    private static IEnumerable<DevF01Evidence.TableState> BusinessOnly(DevF01Evidence.TableState[] rows) =>
        rows.Where(r => r.Table != "BusinessCommand");
    private async Task<DevF01Evidence.TableState[]> Capture(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var tenant in DemoRun.Tenants) await run.Verify(tenant, app03Session: true);
        return await DevF01Evidence.Capture(run, [.. BusinessTables, "BusinessCommand"]);
    }

    private async Task<Facts> Read(Subject s, CancellationToken ct)
    {
        await run.Verify(s.Tenant, app03Session: true);
        await using var db = new SqlConnection(run.Connection(s.Tenant));
        return await db.QuerySingleAsync<Facts>(new CommandDefinition("""
            SELECT m.OnHandBaseQuantity MainQty,m.OnHandCostAmount MainCost,
                v.OnHandBaseQuantity VehicleQty,v.OnHandCostAmount VehicleCost,
                r.GrantedBaseQuantity Granted,r.ConsumedBaseQuantity Consumed,r.ReleasedBaseQuantity Released,
                (SELECT COALESCE(SUM(NeverLoadedBaseQuantity),0) FROM dbo.D3BQuotaRelease WHERE TenantId=@Tenant AND StockRightId=@Right) NeverLoaded,
                (SELECT COALESCE(SUM(BaseQuantity),0) FROM dbo.D3TripUnloadLine WHERE TenantId=@Tenant AND StockRightId=@Right) Returned,
                (SELECT COALESCE(SUM(CostAmount),0) FROM dbo.D3TripUnloadLine WHERE TenantId=@Tenant AND StockRightId=@Right) ReturnCost,
                (SELECT COALESCE(SUM(u.Quantity),0) FROM dbo.App03LotUnload u JOIN dbo.F03Lot l ON l.TenantId=u.TenantId AND l.Id=u.LotId
                    JOIN dbo.TripManifestLine ml ON ml.TenantId=u.TenantId AND ml.Id=u.ManifestLineId
                    WHERE u.TenantId=@Tenant AND ml.StockRightId=@Right AND l.Code='EARLY') EarlyReturned,
                p.OnHandBaseQuantity PoolQty,p.AllocatedBaseQuantity PoolAllocated,
                (SELECT COUNT(*) FROM dbo.App05TripClosure WHERE TenantId=@Tenant AND TripId=@Trip) Closures,
                (SELECT COUNT(*) FROM dbo.CashReceipt WHERE TenantId=@Tenant AND TripId=@Trip) Receipts,
                (SELECT COUNT(*) FROM dbo.CashHandoverAcceptance WHERE TenantId=@Tenant AND TripId=@Trip) Acceptances,
                (SELECT COALESCE(SUM(e.AmountDelta),0) FROM dbo.LedgerEffect e
                    JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                    JOIN dbo.BusinessSource b ON b.TenantId=l.TenantId AND b.Id=l.BusinessSourceId
                    WHERE b.TenantId=@Tenant AND b.TripId=@Trip AND e.LedgerKind='CUSTODY') Custody,
                (SELECT COALESCE(SUM(e.AmountDelta),0) FROM dbo.LedgerEffect e
                    JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                    JOIN dbo.BusinessSource b ON b.TenantId=l.TenantId AND b.Id=l.BusinessSourceId
                    WHERE b.TenantId=@Tenant AND b.TripId=@Trip AND e.LedgerKind='FUND') Fund,
                (SELECT COALESCE(SUM(a.OutstandingAmount),0) FROM dbo.ReceivableOpenItem a
                    JOIN dbo.SaleDelivery d ON d.TenantId=a.TenantId AND d.Id=a.SaleDeliveryId
                    WHERE d.TenantId=@Tenant AND d.TripId=@Trip) Outstanding,
                t.Status TripStatus
            FROM dbo.StockRight r JOIN dbo.Trip t ON t.TenantId=r.TenantId AND t.Id=r.TripId
            JOIN dbo.StockPool p ON p.TenantId=r.TenantId AND p.StockLocationId=@Warehouse AND p.SkuId=@Sku
            JOIN dbo.PhysicalStockBalance m ON m.TenantId=r.TenantId AND m.StockLocationId=@Warehouse AND m.SkuId=@Sku
            JOIN dbo.PhysicalStockBalance v ON v.TenantId=r.TenantId AND v.StockLocationId=@Vehicle AND v.SkuId=@Sku
            WHERE r.TenantId=@Tenant AND r.Id=@Right AND r.TripId=@Trip AND r.SkuId=@Sku
                AND r.StockLocationId=@Warehouse AND r.RightKind='B'
            """, s, cancellationToken: ct));
    }

    private static async Task<Reply> Send(App03DevHost host, string token, string path, CancellationToken ct, object? input = null)
    {
        using var request = new HttpRequestMessage(input is null ? HttpMethod.Get : HttpMethod.Post, host.WebUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (input is not null) request.Content = JsonContent.Create(input, options: Json);
        using var response = await host.Client.SendAsync(request, ct);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
        return new((int)response.StatusCode, body);
    }

    internal Task WriteReport(string source, bool completed, bool removed, string? failureType,
        object processes, object stops, object databases) =>
        File.WriteAllTextAsync(Path.Combine(folder, "w3d-slice-review.json"), JsonSerializer.Serialize(new
        {
            schema = "B01E3_W3D_HANDOFF_SLICE_V3", source,
            sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
            workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            runId = run.Id, status = finished && completed && removed ? "SLICE_COMPLETE" : "INCOMPLETE_OR_FAILED",
            integratedAcceptance = "NOT_VERIFIED", removed, failureType, journeys, observations, finance, close, nextDay, mismatchClose, processes, stops, databases
        }, Json));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("W3D handoff slice: " + message);
    }
}
