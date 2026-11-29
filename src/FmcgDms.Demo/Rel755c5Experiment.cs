using System.Diagnostics;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Nonofficial experiment; all arms retain identical lightweight correlation.
internal static class Rel755c5Experiment
{
    internal static string? Arm => DevSqlObserver.Hosted &&
        Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "pull_request" &&
        D2PeerWitness.EarlyEnabled
            ? ParseArm(Environment.GetEnvironmentVariable("FMCG_REL755C5_ARM")) : null;
    internal static string? ParseArm(string? arm) => arm is "lightweight" or "delay-only" or "observer" ? arm : null;
    internal static bool IsControlledScope(string scope) => DevSqlObserverProtocol.IsEarlyD2Scope(scope) ||
        scope is "D2-12-A" or "D2-12-B" or "D2-13-A" or "D2-13-B";
    internal static int PreparationMs(string arm) => arm switch
    {
        "lightweight" => 0,
        "delay-only" or "observer" => 12000,
        _ => throw new ArgumentOutOfRangeException(nameof(arm))
    };
    internal static bool HasObservers(string arm) => arm switch
    {
        "observer" => true,
        "lightweight" or "delay-only" => false,
        _ => throw new ArgumentOutOfRangeException(nameof(arm))
    };

    internal static async Task<D2PeerWitness?> Start(string root, string source, DemoRun run, string scope,
        Func<(int ApiPid, int VitePid)>? pids, CancellationToken ct)
    {
        if (Arm is not string arm || !IsControlledScope(scope) || pids is null) return null;
        string? output = DevSqlObserver.EvidenceDirectory(root, run.Id, "app02d2", scope, create: true);
        if (output is null) return null;
        long stamp = Stopwatch.GetTimestamp();
        var startedUtc = DateTimeOffset.UtcNow;
        D2PeerWitness? witness = null;
        string disposition = "INCOMPLETE";
        double? setupMs = null;
        try
        {
            witness = await D2PeerWitness.TryStart(root, source, run, "app02d2", scope, pids, ct,
                startObservers: HasObservers(arm));
            setupMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
            var remaining = TimeSpan.FromMilliseconds(PreparationMs(arm)) - Stopwatch.GetElapsedTime(stamp);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
            disposition = witness is null ? "WITNESS_UNAVAILABLE" : "PREPARED";
            return witness;
        }
        catch
        {
            if (witness is not null) await witness.DisposeAsync();
            throw;
        }
        finally
        {
            double elapsedMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
            Write(output, $"rel755c5-{scope}-preparation.json", new
            {
                schema = "REL755C5_PREPARATION_V1", source, runId = run.Id, scope, arm,
                targetMs = PreparationMs(arm), observerRequested = HasObservers(arm),
                startedUtc, endedUtc = DateTimeOffset.UtcNow, setupMs, elapsedMs,
                withinWindow = arm == "lightweight" || elapsedMs >= PreparationMs(arm) - 20 &&
                    elapsedMs <= PreparationMs(arm) + 500, disposition
            });
        }
    }

    // One bounded failure-only read, same original command, never a retry.
    internal static async Task CaptureReplayFailure(string root, string source, DemoRun run,
        D2PeerWitness.Ticket ticket, D2Request original)
    {
        if (Arm is null || ticket.Route != "D2_POST" || ticket.Tenant is not ("tenant-a" or "tenant-b") ||
            ticket.CasePhase is not ("rollback-stock-replay" or "rollback-allocation-replay")) return;
        string scope = "D2-13-" + (ticket.Tenant == "tenant-a" ? "A" : "B");
        string? output = DevSqlObserver.EvidenceDirectory(root, run.Id, "app02d2", scope);
        if (output is null) return;
        var startedUtc = DateTimeOffset.UtcNow;
        string stage = "guard", status = "UNAVAILABLE";
        int? sqlNumber = null;
        object? observed = null;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var ct = deadline.Token;
            var settings = new SqlConnectionStringBuilder(run.Connection(ticket.Tenant))
            { ConnectTimeout = 2, ConnectRetryCount = 0, Pooling = false, ApplicationName = "DEV D2 replay failure reader" };
            await using var db = new SqlConnection(settings.ConnectionString);
            stage = "open";
            await db.OpenAsync(ct);
            stage = "ownership";
            if (await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT CASE WHEN DB_NAME()=@name
                    AND (SELECT COUNT(*) FROM dbo.LocalDemoOwner o JOIN dbo.App00ScratchMarker m ON m.Nonce=o.RunId WHERE o.RunId=@id)=1
                    AND (SELECT COUNT(*) FROM dbo.AppTenantBinding WHERE Slot=1 AND TenantId=@tenant)=1
                    THEN 1 ELSE 0 END
                """, new { name = run.Name(ticket.Tenant), id = run.Id, tenant = ticket.Tenant },
                commandTimeout: 1, cancellationToken: ct)) != 1) throw new InvalidOperationException();
            stage = "read-only";
            await db.ExecuteAsync(new CommandDefinition("EXECUTE AS USER = 'App02C6SqlOracle';",
                commandTimeout: 1, cancellationToken: ct));
            if (await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT IIF(USER_NAME()='App02C6SqlOracle' AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','SELECT')=1 AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','INSERT')=0 AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','UPDATE')=0 AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','DELETE')=0,1,0)
                """, commandTimeout: 1, cancellationToken: ct)) != 1) throw new InvalidOperationException();
            stage = "snapshot";
            observed = await db.QuerySingleAsync(new CommandDefinition("""
                SELECT
                    (SELECT COUNT(*) FROM dbo.BusinessCommand WHERE TenantId=@tenant AND ProducerId=@producer AND CommandId=@command) AS commandCount,
                    (SELECT MAX(Status) FROM dbo.BusinessCommand WHERE TenantId=@tenant AND ProducerId=@producer AND CommandId=@command) AS commandStatus,
                    (SELECT COUNT(*) FROM dbo.BusinessSource s JOIN dbo.BusinessCommand c ON c.TenantId=s.TenantId AND c.Id=s.BusinessCommandId
                        WHERE c.TenantId=@tenant AND c.ProducerId=@producer AND c.CommandId=@command) AS sourceCount,
                    (SELECT COUNT(*) FROM dbo.LedgerEffect e JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        JOIN dbo.BusinessCommand c ON c.TenantId=s.TenantId AND c.Id=s.BusinessCommandId
                        WHERE c.TenantId=@tenant AND c.ProducerId=@producer AND c.CommandId=@command) AS ledgerCount
                """, new { tenant = ticket.Tenant, producer = original.ProducerId, command = original.CommandId },
                commandTimeout: 1, cancellationToken: ct));
            status = "OBSERVED_POINT_IN_TIME";
        }
        catch (SqlException ex) { sqlNumber = ex.Number; }
        catch { /* Original failure always wins. */ }
        finally
        {
            Write(output, $"rel755c5-replay-{ticket.Id}-failure.json", new
            {
                schema = "REL755C5_REPLAY_FAILURE_V1", source, runId = run.Id, id = ticket.Id,
                tenant = ticket.Tenant, casePhase = ticket.CasePhase, commandId = original.CommandId,
                status, stage, sqlNumber, startedUtc, endedUtc = DateTimeOffset.UtcNow, observed,
                disposition = "POINT_IN_TIME_NOT_FINAL_OUTCOME"
            });
        }
    }
    internal static void Write(string output, string filename, object row)
    {
        try
        {
            using var file = File.Open(Path.Combine(output, filename), FileMode.CreateNew);
            JsonSerializer.Serialize(file, row);
        }
        catch { /* Missing evidence is not scenario success. */ }
    }
}
