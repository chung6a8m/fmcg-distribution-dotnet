using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Bounded read-only capture of the original command after browser exit, before
// owned scratch removal. Never retry, repair or issue a business command.
internal static class C3ShipToWitness
{
    internal static async Task Capture(string root, string source, DemoRun run, string actor, int browserExit)
    {
        string? directory = DevSqlObserver.EvidenceDirectory(root, run.Id, "app02c3", "shipto", create: true);
        if (directory is null) return;
        Guid? commandId = null;
        string? correlation = null;
        object[] snapshots = [];
        string status = "identityUnavailable";
        try
        {
            string path = Path.Combine(root, "web", "test-results-app02c3", run.Id);
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            path = Path.Combine(path, "shipto-browser.ndjson");
            if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024
                || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
            foreach (string line in File.ReadLines(path))
            {
                using var doc = JsonDocument.Parse(line);
                var row = doc.RootElement;
                if (row.GetProperty("schema").GetString() != "C3_SHIPTO_BROWSER_V1"
                    || row.GetProperty("source").GetString() != source || row.GetProperty("runId").GetString() != run.Id
                    || row.GetProperty("tenant").GetString() != "tenant-a") throw new InvalidDataException();
                if (row.GetProperty("phase").GetString() != "network-start") continue;
                string? id = row.GetProperty("id").GetString();
                if (commandId.HasValue || row.GetProperty("route").GetString() != "C1_SHIP_TO"
                    || !Guid.TryParseExact(id, "N", out var parsed) || parsed.ToString("N") != id
                    || !Guid.TryParseExact(row.GetProperty("commandId").GetString(), "D", out var cmd)
                    || cmd == Guid.Empty) throw new InvalidDataException();
                commandId = cmd;
                correlation = id;
            }
            if (!commandId.HasValue) throw new InvalidDataException();
            snapshots = await Task.WhenAll(DemoRun.Tenants.Select(t => Read(run, t, actor, commandId.Value)));
            status = "observed"; // Each tenant has its own disposition; unavailable is never zero.
        }
        catch { status = "identityUnavailable"; }
        try
        {
            await using var stream = File.Open(Path.Combine(directory, "shipto-command-state.json"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            await JsonSerializer.SerializeAsync(stream, new { schema = "C3_SHIPTO_COMMAND_STATE_V1", source,
                runId = run.Id, githubRun = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
                attempt = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"), browserExit,
                commandId, correlation, status, snapshots, utc = DateTimeOffset.UtcNow });
        }
        catch { Console.Error.WriteLine("C3 ShipTo command-state capture unavailable."); }
    }

    private static async Task<object> Read(DemoRun run, string tenant, string actor, Guid commandId)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var startedUtc = DateTimeOffset.UtcNow;
        try
        {
            var settings = new SqlConnectionStringBuilder(run.Connection(tenant))
                { ConnectTimeout = 2, ConnectRetryCount = 0, Pooling = false, ApplicationName = "DEV ShipTo read witness" };
            await using var db = new SqlConnection(settings.ConnectionString);
            await db.OpenAsync(deadline.Token);
            var identity = new { name = run.Name(tenant), id = run.Id, tenant, actor, commandId };
            if (await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT CASE WHEN DB_NAME()=@name
                    AND (SELECT COUNT(*) FROM dbo.LocalDemoOwner o JOIN dbo.App00ScratchMarker m ON m.Nonce=o.RunId WHERE o.RunId=@id)=1
                    AND (SELECT COUNT(*) FROM dbo.AppTenantBinding WHERE Slot=1 AND TenantId=@tenant)=1
                    THEN 1 ELSE 0 END
                """, identity, commandTimeout: 1, cancellationToken: deadline.Token)) != 1)
                return new { tenant, status = "ownershipUnavailable", startedUtc, utc = DateTimeOffset.UtcNow };
            var rows = await db.QuerySingleAsync<Counts>(new CommandDefinition("""
                SELECT
                  (SELECT COUNT(*) FROM dbo.C1Command WHERE CommandId=@commandId) AS commandRows,
                  (SELECT COUNT(*) FROM dbo.C1ShipToSelection WHERE CommandId=@commandId) AS selectionRows,
                  (SELECT COUNT(*) FROM dbo.C1Command WHERE TenantId=@tenant AND ActorId=@actor
                    AND CommandId=@commandId AND Kind='SHIP_TO_SELECT' AND Code='APPLIED' AND HttpStatus=200) AS appliedRows,
                  (SELECT COUNT(*) FROM dbo.C1Command c JOIN dbo.C1ShipToSelection s
                    ON s.TenantId=c.TenantId AND s.ActorId=c.ActorId AND s.CommandId=c.CommandId AND s.Id=c.ResultId
                    WHERE c.TenantId=@tenant AND c.ActorId=@actor AND c.CommandId=@commandId
                    AND c.Kind='SHIP_TO_SELECT' AND c.Code='APPLIED' AND c.HttpStatus=200 AND s.Origin='DIRECT') AS matchedRows
                """, identity, commandTimeout: 1, cancellationToken: deadline.Token));
            return new { tenant, status = "observed", startedUtc, utc = DateTimeOffset.UtcNow,
                commandRows = rows.CommandRows, selectionRows = rows.SelectionRows, appliedRows = rows.AppliedRows, matchedRows = rows.MatchedRows };
        }
        catch (SqlException ex) { return new { tenant, status = "sqlError", startedUtc, utc = DateTimeOffset.UtcNow, sqlNumber = ex.Number, sqlState = ex.State, sqlSeverity = ex.Class }; }
        catch (OperationCanceledException) { return new { tenant, status = "cancelled", startedUtc, utc = DateTimeOffset.UtcNow }; }
        catch { return new { tenant, status = "unavailable", startedUtc, utc = DateTimeOffset.UtcNow }; }
    }

    private sealed class Counts
    {
        public int CommandRows { get; set; }
        public int SelectionRows { get; set; }
        public int AppliedRows { get; set; }
        public int MatchedRows { get; set; }
    }
}
