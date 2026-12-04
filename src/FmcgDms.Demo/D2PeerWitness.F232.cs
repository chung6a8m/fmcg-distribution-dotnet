using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// F232-09 is opt-in hosted synthetic observation only. No retry, no extra
// business call, and no SQL reads inside the competing HTTP operations.
internal sealed partial class D2PeerWitness
{
    internal static bool F232Enabled => Enabled &&
        Environment.GetEnvironmentVariable("FMCG_F23209_WITNESS") == "1";

    private bool F232Target => F232Enabled &&
        direction is ("D2-08-A" or "D2-08-B" or "D2-12-A" or "D2-12-B" or "D2-18-A" or "D2-18-B");

    private bool F232OldBalances => F232Target && direction is ("D2-18-A" or "D2-18-B");

    private sealed record F232Identity(string Id, string Tenant, string Route, string CasePhase,
        string? Role, string? Label, string? Producer, string? CommandId, string? SourceNumber,
        Guid? TripId, string? PendingBankRef);
    private readonly ConcurrentDictionary<string, F232Identity> f232Commands = new(StringComparer.Ordinal);
    private int f232StageCount;

    private static readonly JsonSerializerOptions F232Json = new(JsonSerializerDefaults.Web);

    private void F232Stage(string value)
    {
        if (!F232Target) return;
        try
        {
            int index = Interlocked.Increment(ref f232StageCount);
            Write($"f232-{direction}-stage-{index:D3}.json", new
            {
                schema = "F23209_STAGE_V1", source, runId, direction, index, stage = value,
                utc = DateTimeOffset.UtcNow, checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                githubRun = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT")
            });
        }
        catch { SafeNotice(); }
    }

    // Only project known synthetic identity fields, never request bodies,
    // authorization headers, SQL text, connection strings or raw exceptions.
    private static object? F232Property(object? payload, string name) =>
        payload?.GetType().GetProperty(name,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase)?.GetValue(payload);

    private static string? F232Key(object? value) =>
        value is Guid g ? g.ToString("D") :
        value is string s && s.Length is > 0 and <= 128 &&
            s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/') ? s : null;

    private static Guid? F232Guid(object? value) =>
        value is Guid g ? g : value is string s && Guid.TryParse(s, out var parsed) ? parsed : null;

    private void F232Start(Ticket ticket, object? command, string? role, string? label)
    {
        if (!F232Target) return;
        try
        {
            var identity = new F232Identity(ticket.Id, ticket.Tenant, ticket.Route, ticket.CasePhase,
                role, label, F232Key(F232Property(command, "ProducerId")),
                F232Key(F232Property(command, "CommandId")), F232Key(F232Property(command, "SourceNumber")),
                F232Guid(F232Property(command, "TripId")),
                command is D2Request d2 ? F232Key(d2.PendingBankEvidenceRef) : null);
            if (!f232Commands.TryAdd(ticket.Id, identity)) throw new InvalidOperationException();
            Write($"f232-{direction}-{ticket.Id}-identity.json", new
            {
                schema = "F23209_COMMAND_V1", source, runId, direction,
                checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                githubRun = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                identity = JsonSerializer.SerializeToElement(identity, F232Json)
            });
        }
        catch { SafeNotice(); }
    }

    // Same owned scratch database and read-only SQL oracle user. A short
    // independent diagnostic budget allows capture after an HTTP timeout.
    // Missing command rows are observations at a point in time, NOT proof
    // that an in-flight command has rolled back or can safely be resubmitted.
    internal async Task F232Finish(DemoRun run, Exception? primary)
    {
        if (!F232Target) return;
        string tenant = direction.EndsWith("-A", StringComparison.Ordinal) ? "tenant-a" : "tenant-b";
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        var identities = f232Commands.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        JsonElement? rows = null;
        string outcome = "UNAVAILABLE";
        int? sqlNumber = null;
        string? failure = null;
        int? databaseId = null;
        try
        {
            if (identities.Any(x => x.Tenant != tenant)) throw new InvalidOperationException();
            var keys = identities.Where(x => x.Producer is not null && x.CommandId is not null).ToArray();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var settings = new SqlConnectionStringBuilder(run.Connection(tenant))
            {
                ConnectTimeout = 2, ConnectRetryCount = 0, Pooling = false,
                ApplicationName = "F23209 read-only case receipt"
            };
            await using var db = new SqlConnection(settings.ConnectionString);
            await db.OpenAsync(budget.Token);
            CommandDefinition Query(string sql, object? args = null) =>
                new(sql, args, commandTimeout: 2, cancellationToken: budget.Token);

            var scope = new { name = run.Name(tenant), id = run.Id, tenant };
            if (await db.ExecuteScalarAsync<int>(Query("""
                SELECT CASE WHEN DB_NAME()=@name
                    AND (SELECT COUNT(*) FROM dbo.LocalDemoOwner o JOIN dbo.App00ScratchMarker m
                         ON m.Nonce=o.RunId WHERE o.RunId=@id)=1
                    AND (SELECT COUNT(*) FROM dbo.AppTenantBinding WHERE Slot=1 AND TenantId=@tenant)=1
                    THEN 1 ELSE 0 END
                """, scope)) != 1) throw new InvalidOperationException();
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
                SELECT (SELECT k.id AS correlationId,k.producer,k.commandId,k.tripId,k.pendingBankRef,
                    (SELECT COUNT(*) FROM dbo.BusinessCommand c WHERE c.TenantId=@tenant
                        AND c.ProducerId=k.producer AND c.CommandId=k.commandId) AS commandCount,
                    JSON_QUERY((SELECT c.Id AS commandRowId,c.Status AS status,
                        c.OutcomeCode AS outcomeCode,c.ReasonCode AS reasonCode,
                        JSON_QUERY((SELECT bs.Id AS sourceId,bs.TripId AS sourceTripId,
                            (SELECT COUNT(*) FROM dbo.SaleDelivery d WHERE d.TenantId=@tenant
                                AND d.BusinessSourceId=bs.Id) AS sales,
                            (SELECT COUNT(*) FROM dbo.DeliveryStockIssue i
                                JOIN dbo.SaleDelivery d ON d.TenantId=i.TenantId AND d.Id=i.SaleDeliveryId
                                WHERE d.TenantId=@tenant AND d.BusinessSourceId=bs.Id) AS stockIssues,
                            (SELECT COALESCE(SUM(r.ReceivedAmount),0) FROM dbo.CashReceipt r
                                JOIN dbo.SaleDelivery d ON d.TenantId=r.TenantId AND d.Id=r.SaleDeliveryId
                                WHERE d.TenantId=@tenant AND d.BusinessSourceId=bs.Id) AS cashReceived,
                            (SELECT COALESCE(SUM(a.OutstandingAmount),0) FROM dbo.ReceivableOpenItem a
                                JOIN dbo.SaleDelivery d ON d.TenantId=a.TenantId AND d.Id=a.SaleDeliveryId
                                WHERE d.TenantId=@tenant AND d.BusinessSourceId=bs.Id) AS outstandingAr,
                            (SELECT COUNT(*) FROM dbo.BGrantConsumption g
                                JOIN dbo.SaleDelivery d ON d.TenantId=g.TenantId AND d.Id=g.SaleDeliveryId
                                WHERE d.TenantId=@tenant AND d.BusinessSourceId=bs.Id) AS grantUses,
                            (SELECT COALESCE(SUM(g.ConsumedAmount),0) FROM dbo.BGrantConsumption g
                                JOIN dbo.SaleDelivery d ON d.TenantId=g.TenantId AND d.Id=g.SaleDeliveryId
                                WHERE d.TenantId=@tenant AND d.BusinessSourceId=bs.Id) AS grantConsumed
                          FROM dbo.BusinessSource bs WHERE bs.TenantId=@tenant AND bs.BusinessCommandId=c.Id
                          FOR JSON PATH,INCLUDE_NULL_VALUES)) AS sources
                        FROM dbo.BusinessCommand c WHERE c.TenantId=@tenant AND c.ProducerId=k.producer
                            AND c.CommandId=k.commandId FOR JSON PATH,INCLUDE_NULL_VALUES)) AS commands,
                    CASE WHEN k.pendingBankRef IS NULL THEN NULL ELSE
                        (SELECT COUNT(*) FROM dbo.BLocalPendingBankEvidence b WHERE b.TenantId=@tenant
                            AND b.EvidenceRef=k.pendingBankRef) END AS pendingWitnessCount,
                    CASE WHEN k.pendingBankRef IS NULL THEN NULL ELSE
                        (SELECT COUNT(*) FROM dbo.BLocalSalePayment p WHERE p.TenantId=@tenant
                            AND p.PendingBankEvidenceRef=k.pendingBankRef) END AS pendingWitnessUses,
                    CASE WHEN k.tripId IS NULL THEN NULL ELSE
                        (SELECT COALESCE(SUM(g.GrantedAmount-g.ConsumedAmount-g.ReleasedAmount),0)
                            FROM dbo.BCreditGrant g WHERE g.TenantId=@tenant AND g.TripId=k.tripId)
                        END AS tripCreditRemaining
                FROM OPENJSON(@keys) WITH (id nvarchar(32),producer nvarchar(128),commandId nvarchar(128),
                    tripId uniqueidentifier,pendingBankRef nvarchar(128)) k
                FOR JSON PATH,INCLUDE_NULL_VALUES);
                """, new { tenant, keys = JsonSerializer.Serialize(keys, F232Json) })) ?? "[]";
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array ||
                document.RootElement.GetArrayLength() != keys.Length) throw new InvalidOperationException();
            rows = document.RootElement.Clone();
            outcome = "OBSERVED";
        }
        catch (SqlException ex) { sqlNumber = ex.Number; failure = nameof(SqlException); }
        catch (Exception ex) { failure = ex.GetType().Name; }
        finally
        {
            try
            {
                Write($"f232-{direction}-case.json", new
                {
                    schema = "F23209_CASE_V1", source, runId, direction, tenant,
                    checkoutSha = Environment.GetEnvironmentVariable("GITHUB_SHA"),
                    githubRun = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                    attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
                    caseOutcome = primary is null ? "PASS" : "FAIL",
                    primaryType = primary?.GetType().Name,
                    stage = phase, stageCount = f232StageCount, requestCount = identities.Length,
                    startedUtc, endedUtc = DateTimeOffset.UtcNow,
                    database = run.Name(tenant), databaseId, readOutcome = outcome, sqlNumber, failure, rows
                });
            }
            catch { SafeNotice(); }
        }
    }
}
