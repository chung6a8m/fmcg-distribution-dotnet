using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// W3D first slice only: continue W3C's real owned session, never create
// another sale/offer, reset data, seed a posting or lift the admission fence.
internal sealed class B01E3W3DIntegratedEvidence(DemoRun run, string folder)
{
    internal sealed record Subject(string Tenant, Guid Trip, Guid Warehouse, Guid Sku, Guid Vehicle, Guid Right);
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

    internal async Task Execute(App03DevHost host, Subject[] subjects, CancellationToken ct)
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
                    && result.Body.GetProperty("reasonCode").GetString() == "CUSTODY_NOT_SETTLED"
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
            journeys.Add(new { subject = s, before, after, start, committed, replayed, exact });
        }
        finished = true;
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

    internal Task WriteReport(string source, bool completed, bool removed, string? failureType) =>
        File.WriteAllTextAsync(Path.Combine(folder, "w3d-slice-review.json"), JsonSerializer.Serialize(new
        {
            schema = "B01E3_W3D_HANDOFF_SLICE_V1", source,
            sourceHeadSha = Environment.GetEnvironmentVariable("APP03_SOURCE_HEAD_SHA") ?? source,
            workflowRunId = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            workflowAttempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            runId = run.Id, status = finished && completed && removed ? "SLICE_COMPLETE" : "INCOMPLETE_OR_FAILED",
            integratedAcceptance = "NOT_VERIFIED", removed, failureType, journeys, observations
        }, Json));

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("W3D handoff slice: " + message);
    }
}
