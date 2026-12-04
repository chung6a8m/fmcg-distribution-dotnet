using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

internal sealed partial class D2PeerWitness
{
    // Setup-only mode cannot be selected by a normal PR/Owner/production run.
    internal static bool F232ConfirmEnabled => F232Enabled
        && Environment.GetEnvironmentVariable("FMCG_F23209C_WITNESS") == "1"
        && Environment.GetEnvironmentVariable("FMCG_F23209C_SETUP_ONLY") == "1"
        && Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "push"
        && Environment.GetEnvironmentVariable("GITHUB_REF") == "refs/heads/diag/f232-09-d2-command-witness";

    private bool TraceConfirm => IsSetup && F232ConfirmEnabled;
    private sealed record ConfirmIdentity(string Id, string Tenant, string Scene, int SceneIndex, string Actor,
        string Producer, string CommandId, string SourceNumber, Guid OrderId, Guid TripId);
    private readonly Dictionary<string, ConfirmIdentity> confirmKeys = new(StringComparer.Ordinal);
    private int confirmSceneCount;
    private string? confirmScene, confirmTenant;

    internal void F232ConfirmScene(string tenant, string scene)
    {
        if (!TraceConfirm) return;
        try
        {
            if (tenant is not ("tenant-a" or "tenant-b") ||
                scene is not ("D2-UPGRADE" or "D2-02" or "D2-03" or "D2-04" or "D2-05" or "D2-06" or "D2-17"))
            { confirmScene = null; confirmTenant = null; return; }
            confirmScene = scene;
            confirmTenant = tenant;
            int index = ++confirmSceneCount;
            Write($"f23209c-scene-{index:D3}.json", new
            {
                schema = "F23209C_SCENE_V1", source, runId, index, tenant, scene, utc = DateTimeOffset.UtcNow,
                checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                githubRun = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT")
            });
        }
        catch { SafeNotice(); }
    }

    internal void F232ConfirmStart(Ticket? ticket, HttpRequestMessage request, C2ConfirmInput input,
        string actor, Guid tripId)
    {
        if (!TraceConfirm || ticket is null || ticket.Route != "C2_CONFIRM") return;
        try
        {
            if (confirmTenant != ticket.Tenant || confirmScene is null || input.CommandId == Guid.Empty ||
                input.OrderId == Guid.Empty || tripId == Guid.Empty || actor != $"d1-{ticket.Tenant[^1]}-sales")
                throw new InvalidOperationException();
            string producer = "C2-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actor)));
            string commandId = input.CommandId.ToString("N");
            string sourceNumber = "C2-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(producer + "/" + commandId)));
            var key = new ConfirmIdentity(ticket.Id, ticket.Tenant, confirmScene, confirmSceneCount, actor,
                producer, commandId, sourceNumber, input.OrderId, tripId);
            if (!confirmKeys.TryAdd(ticket.Id, key) ||
                !request.Headers.TryAddWithoutValidation("X-Fmcg-C2-Confirm-Stage", "1"))
                throw new InvalidOperationException();
            Write($"f23209c-{ticket.Id}-identity.json", new
            {
                schema = "F23209C_IDENTITY_V1", source, runId, utc = DateTimeOffset.UtcNow,
                checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                githubRun = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                identity = JsonSerializer.SerializeToElement(key, F232Json)
            });
        }
        catch { SafeNotice(); }
    }

    internal void F232ConfirmResponse(Ticket? ticket, int? status, Guid? responseSource, Exception? error)
    {
        if (!TraceConfirm || ticket is null || !confirmKeys.ContainsKey(ticket.Id)) return;
        Write($"f23209c-{ticket.Id}-response.json", new
        {
            schema = "F23209C_RESPONSE_V1", source, runId, id = ticket.Id,
            checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
            githubRun = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
            status, responseSource, exceptionType = error?.GetType().Name, utc = DateTimeOffset.UtcNow
        });
    }

    // Called after Initialize returns or fails, before observer disposal and
    // scratch cleanup. No new business request; at most one bounded read per tenant.
    internal async Task F232ConfirmFinish(DemoRun run, Exception? primary)
    {
        if (!TraceConfirm) return;
        try
        {
            var keys = confirmKeys.Values.OrderBy(k => k.SceneIndex).ToArray();
            await Task.WhenAll(DemoRun.Tenants.Select(tenant => ReadConfirmSnapshot(run, tenant,
                keys.Where(k => k.Tenant == tenant).ToArray())));
            Write("f23209c-setup.json", new
            {
                schema = "F23209C_SETUP_V1", source, runId,
                checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                githubRun = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                initializeOutcome = primary is null ? "RETURNED" : "FAILED",
                primaryType = primary?.GetType().Name, sceneCount = confirmSceneCount,
                confirmCount = keys.Length, browser = "NOT_EXECUTED", matrix = "NOT_EXECUTED",
                utc = DateTimeOffset.UtcNow
            });
        }
        catch { SafeNotice(); }
    }

    private async Task ReadConfirmSnapshot(DemoRun run, string tenant, ConfirmIdentity[] keys)
    {
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        string outcome = keys.Length == 0 ? "NOT_EXECUTED" : "UNAVAILABLE";
        JsonElement? rows = null;
        int? databaseId = null, sqlNumber = null;
        string? failure = null;
        try
        {
            if (keys.Length == 0) return;
            if (keys.Length > 7 || keys.Any(k => k.Tenant != tenant))
                throw new InvalidOperationException();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var settings = new SqlConnectionStringBuilder(run.Connection(tenant))
            {
                ConnectTimeout = 2, ConnectRetryCount = 0, Pooling = false,
                ApplicationName = "F23209C read-only confirm receipt"
            };
            await using var db = new SqlConnection(settings.ConnectionString);
            await db.OpenAsync(budget.Token);
            CommandDefinition Query(string sql, object? args = null) =>
                new(sql, args, commandTimeout: 2, cancellationToken: budget.Token);
            if (await db.ExecuteScalarAsync<int>(Query("""
                SELECT CASE WHEN DB_NAME()=@name
                    AND (SELECT COUNT(*) FROM dbo.LocalDemoOwner o JOIN dbo.App00ScratchMarker m
                         ON m.Nonce=o.RunId WHERE o.RunId=@id)=1
                    AND (SELECT COUNT(*) FROM dbo.AppTenantBinding WHERE Slot=1 AND TenantId=@tenant)=1
                    THEN 1 ELSE 0 END
                """, new { name = run.Name(tenant), id = run.Id, tenant })) != 1)
                throw new InvalidOperationException();
            databaseId = await db.ExecuteScalarAsync<int>(Query("SELECT DB_ID();"));
            await db.ExecuteAsync(Query("EXECUTE AS USER = 'App02C6SqlOracle';"));
            if (await db.ExecuteScalarAsync<int>(Query("""
                SELECT IIF(USER_NAME()='App02C6SqlOracle' AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','SELECT')=1 AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','INSERT')=0 AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','UPDATE')=0 AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','DELETE')=0,1,0)
                """)) != 1) throw new InvalidOperationException();
            string json = await db.ExecuteScalarAsync<string>(Query("""
                SELECT (SELECT k.id AS correlationId,k.producer,k.commandId,k.sourceNumber,k.orderId,k.tripId,
                    (SELECT COUNT(*) FROM dbo.BusinessCommand c WHERE c.TenantId=@tenant
                         AND c.ProducerId=k.producer AND c.CommandId=k.commandId) AS commandCount,
                    JSON_QUERY((SELECT c.Id AS commandRowId,c.ActorId AS actor,c.Status AS status,
                        c.OutcomeCode AS outcomeCode,c.ReasonCode AS reasonCode,
                        JSON_QUERY((SELECT bs.Id AS sourceId,bs.SourceKind AS sourceKind,
                            bs.SourceNumber AS sourceNumber,bs.TripId AS tripId
                          FROM dbo.BusinessSource bs WHERE bs.TenantId=@tenant AND bs.BusinessCommandId=c.Id
                          FOR JSON PATH,INCLUDE_NULL_VALUES)) AS sources
                        FROM dbo.BusinessCommand c WHERE c.TenantId=@tenant AND c.ProducerId=k.producer
                            AND c.CommandId=k.commandId FOR JSON PATH,INCLUDE_NULL_VALUES)) AS commands,
                    (SELECT COUNT(*) FROM dbo.C2OrderDraft d WHERE d.TenantId=@tenant AND d.Id=k.orderId
                         AND d.TripId=k.tripId) AS draftCount,
                    (SELECT COUNT(*) FROM dbo.C2OrderDraftLine d WHERE d.TenantId=@tenant AND d.DraftId=k.orderId) AS draftLines,
                    (SELECT COUNT(*) FROM dbo.AOrder a WHERE a.TenantId=@tenant AND a.Id=k.orderId
                         AND a.TripId=k.tripId) AS orderCount,
                    (SELECT COUNT(*) FROM dbo.C2Confirmation f WHERE f.TenantId=@tenant AND f.OrderId=k.orderId) AS confirmationCount,
                    (SELECT f.ConfirmSourceId FROM dbo.C2Confirmation f WHERE f.TenantId=@tenant AND f.OrderId=k.orderId) AS confirmSourceId,
                    (SELECT COUNT(*) FROM dbo.AConfirmedLineSnapshot f WHERE f.TenantId=@tenant AND f.AOrderId=k.orderId
                         AND f.TripId=k.tripId) AS confirmedLines,
                    (SELECT COUNT(*) FROM dbo.AConfirmedLineSnapshot f JOIN dbo.C2Confirmation c
                         ON c.TenantId=f.TenantId AND c.OrderId=f.AOrderId AND c.ConfirmSourceId=f.ConfirmBusinessSourceId
                         WHERE f.TenantId=@tenant AND f.AOrderId=k.orderId AND f.TripId=k.tripId) AS linkedLines
                FROM OPENJSON(@keys) WITH (id nvarchar(32),producer nvarchar(128),commandId nvarchar(128),
                    sourceNumber nvarchar(80),orderId uniqueidentifier,tripId uniqueidentifier) k
                FOR JSON PATH,INCLUDE_NULL_VALUES);
                """, new { tenant, keys = JsonSerializer.Serialize(keys, F232Json) })) ?? "[]";
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != keys.Length)
                throw new InvalidOperationException();
            rows = doc.RootElement.Clone();
            outcome = "OBSERVED";
        }
        catch (SqlException ex) { sqlNumber = ex.Number; failure = nameof(SqlException); }
        catch (Exception ex) { failure = ex.GetType().Name; }
        finally
        {
            Write($"f23209c-{tenant}-snapshot.json", new
            {
                schema = "F23209C_SNAPSHOT_V1", source, runId, tenant,
                checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                githubRun = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                database = run.Name(tenant), databaseId, startedUtc, endedUtc = DateTimeOffset.UtcNow,
                readOutcome = outcome, requestCount = keys.Length, sqlNumber, failure, rows
            });
        }
    }
}
