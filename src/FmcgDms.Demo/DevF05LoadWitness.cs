using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Hosted synthetic diagnostic only; never sends a business command.
internal sealed class DevF05LoadWitness : IAsyncDisposable
{
    internal static bool Enabled => DevSqlObserver.Hosted &&
        Environment.GetEnvironmentVariable("FMCG_DEV_F05_WITNESS") == "1";
    private readonly DemoRun run;
    private readonly string source, output, handoff;
    private readonly DevSqlObserver? observer;
    private readonly string control;
    private int captureStarted;
    private bool disposed;

    private DevF05LoadWitness(DemoRun run, string source, string output, string handoff, DevSqlObserver? observer, string control)
    {
        this.run = run; this.source = source; this.output = output; this.handoff = handoff; this.observer = observer;
        this.control = control;
    }

    internal static async Task<DevF05LoadWitness?> Start(string root, string source, DemoRun run,
        int apiPid, int vitePid, ProcessStartInfo browser, CancellationToken ct)
    {
        if (!Enabled) return null;
        string? output = DevSqlObserver.EvidenceDirectory(root, run.Id, "dev-f05", "browser", create: true);
        if (output is null) return null;
        string? runnerTemp = Environment.GetEnvironmentVariable("RUNNER_TEMP");
        if (string.IsNullOrEmpty(runnerTemp) || !Path.IsPathFullyQualified(runnerTemp)) return null;
        string temp = Path.GetFullPath(runnerTemp);
        string relative = Path.GetRelativePath(Path.GetFullPath(root), temp);
        // GitHub-hosted temp must not be the workspace or a descendant; the
        // private handoff is never part of TestResults or any artifact path.
        if (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        for (var dir = new DirectoryInfo(temp); dir is not null; dir = dir.Parent)
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
        string handoff = Path.Combine(temp, $"dev-f05-{run.Id}-command.private");
        if (File.Exists(handoff) || Directory.Exists(handoff)) return null;
        string control = Environment.GetEnvironmentVariable("FMCG_DEV_F05_CONTROLLED") ?? "";
        if (control is not ("" or "controlled-applied" or "controlled-rejected" or "controlled-missing-row"
            or "controlled-missing-handoff" or "controlled-sql-timeout"))
            throw new InvalidOperationException("Invalid DEV-F05 controlled diagnostic arm.");
        var observer = await DevSqlObserver.Start(root, source, run.Id, "dev-f05", "browser", "tenant-a", ct);
        var witness = new DevF05LoadWitness(run, source, output, handoff, observer, control);
        witness.Write("f05-load-host.json", new { schema = "DEV_F05_LOAD_HOST_V1", source, runId = run.Id,
            apiPid, vitePid, tenant = "tenant-a", control, observerStarted = observer is not null, utc = DateTimeOffset.UtcNow });
        browser.Environment["FMCG_DEV_F05_SOURCE"] = source;
        browser.Environment["FMCG_DEV_F05_PRIVATE_HANDOFF"] = handoff;
        if (control.Length != 0) browser.Environment["FMCG_DEV_F05_CONTROLLED"] = control;
        return witness;
    }

    // One independent bounded best-effort capture, including early cancellation/checkpoint faults.
    internal async Task CaptureFailure(string origin, int? browserExitCode)
    {
        if (Interlocked.Exchange(ref captureStarted, 1) != 0) return;
        var startedUtc = DateTimeOffset.UtcNow;
        bool ownershipVerified = false, blockHeld = false;
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var ct = budget.Token;
        try
        {
            if (!File.Exists(handoff)) { WriteFailure("NOT_CAPTURED"); return; }
            if (File.GetAttributes(handoff).HasFlag(FileAttributes.ReparsePoint)
                || new FileInfo(handoff).Length != 65)
            { WriteFailure("INVALID_HANDOFF"); return; }
            byte[] bytes = new byte[65];
            await using (var file = File.Open(handoff, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (file.Length != bytes.Length) { WriteFailure("INVALID_HANDOFF"); return; }
                await file.ReadExactlyAsync(bytes, ct);
            }
            string[] fields = Encoding.ASCII.GetString(bytes).Split('|');
            if (fields.Length != 2 || !Guid.TryParseExact(fields[0], "N", out var id) ||
                !Guid.TryParseExact(fields[1], "N", out var trip) || id == Guid.Empty || trip == Guid.Empty)
            { WriteFailure("INVALID_HANDOFF"); return; }
            var settings = new SqlConnectionStringBuilder(run.Connection("tenant-a"))
                { ConnectTimeout = 2, ConnectRetryCount = 0, Pooling = false, ApplicationName = "DEV F05 failure read" };
            await using var db = new SqlConnection(settings.ConnectionString);
            await db.OpenAsync(ct);
            const string ownership = """
                SELECT CASE WHEN DB_NAME()=@name
                    AND (SELECT COUNT(*) FROM dbo.LocalDemoOwner o JOIN dbo.App00ScratchMarker m ON m.Nonce=o.RunId WHERE o.RunId=@id)=1
                    AND (SELECT COUNT(*) FROM dbo.AppTenantBinding WHERE Slot=1 AND TenantId='tenant-a')=1
                    THEN 1 ELSE 0 END
                """;
            async Task<bool> Owned(SqlConnection connection) =>
                await connection.ExecuteScalarAsync<int>(new CommandDefinition(ownership,
                    new { name = run.Name("tenant-a"), id = run.Id }, commandTimeout: 1, cancellationToken: ct)) == 1;
            if (!await Owned(db)) { WriteFailure("OWNERSHIP_REJECTED"); return; }
            ownershipVerified = true;

            // Only a separately labelled hosted negative regression: force a real SQL command
            // timeout with a read-only exclusive table lock in the already-owned scratch.
            // No runtime lock, DDL, data mutation, retry or alternate SQL endpoint.
            await using var blocker = control == "controlled-sql-timeout" ? new SqlConnection(settings.ConnectionString) : null;
            if (blocker is not null)
            {
                await blocker.OpenAsync(ct);
                if (!await Owned(blocker)) { WriteFailure("OWNERSHIP_REJECTED"); return; }
            }
            await using var blockTx = blocker is null ? null : (SqlTransaction)await blocker.BeginTransactionAsync(ct);
            if (blocker is not null)
            {
                await blocker.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM dbo.BusinessCommand WITH (TABLOCKX,HOLDLOCK)",
                    transaction: blockTx, commandTimeout: 1, cancellationToken: ct));
                blockHeld = true;
            }
            const string actor = "c1-dev-sales";
            string producer = "C2-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actor)));
            // Read committed: these are observations, not an atomic snapshot or
            // proof of rollback when the command is not visible.
            var row = await db.QuerySingleAsync<FailureRow>(new CommandDefinition("""
                WITH commandScope AS (
                  SELECT c.Id,c.Status FROM dbo.BusinessCommand c JOIN dbo.C2CommandScope s
                    ON s.TenantId=c.TenantId AND s.CommandRowId=c.Id
                  WHERE c.TenantId='tenant-a' AND c.ProducerId=@producer AND c.CommandId=@command
                    AND c.ActorId=@actor AND s.RoleCode='warehouse' AND s.IsD1Load=0 AND s.LoadTripId=@trip
                ), loadSource AS (
                  SELECT b.Id FROM dbo.BusinessSource b JOIN commandScope c ON c.Id=b.BusinessCommandId
                  WHERE b.TenantId='tenant-a' AND b.SourceKind='MANIFEST_LOAD' AND b.TripId=@trip
                )
                SELECT
                  (SELECT COUNT(*) FROM commandScope) AS CommandRows,
                  (SELECT COUNT(*) FROM commandScope WHERE Status='APPLIED') AS AppliedRows,
                  (SELECT COUNT(*) FROM commandScope WHERE Status='REJECTED') AS RejectedRows,
                  (SELECT COUNT(*) FROM loadSource) AS LoadSources,
                  (SELECT COUNT(*) FROM dbo.LedgerEffect e JOIN dbo.BusinessSourceLine l
                     ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                   JOIN loadSource b ON b.Id=l.BusinessSourceId WHERE e.TenantId='tenant-a') AS LoadLedgerEffects,
                  (SELECT COALESCE(SUM(b.OnHandBaseQuantity),0) FROM dbo.PhysicalStockBalance b
                     JOIN dbo.Sku k ON k.TenantId=b.TenantId AND k.Id=b.SkuId
                     JOIN dbo.StockLocation l ON l.TenantId=b.TenantId AND l.Id=b.StockLocationId
                   WHERE b.TenantId='tenant-a' AND k.Code='R-05' AND l.Code='C2-MAIN') AS Main,
                  (SELECT COALESCE(SUM(b.OnHandBaseQuantity),0) FROM dbo.PhysicalStockBalance b
                     JOIN dbo.Sku k ON k.TenantId=b.TenantId AND k.Id=b.SkuId
                     JOIN dbo.StockLocation l ON l.TenantId=b.TenantId AND l.Id=b.StockLocationId
                   WHERE b.TenantId='tenant-a' AND k.Code='R-05' AND l.Code='C2-TRUCK') AS Truck
                """, new { producer, command = id.ToString("N"), actor, trip }, commandTimeout: 1, cancellationToken: ct));
            Write("f05-load-failure-state.json", new { schema = "DEV_F05_LOAD_FAILURE_V1", source, runId = run.Id,
                tenant = "tenant-a", control, origin, browserExitCode, ownershipVerified, blockHeld,
                disposition = "OBSERVED_READ_COMMITTED", startedUtc, endedUtc = DateTimeOffset.UtcNow,
                durableOutcomeKnown = row.CommandRows == 1 && row.AppliedRows + row.RejectedRows == 1, row });
        }
        catch (SqlException ex) { WriteFailure("SQL_UNAVAILABLE", ex.Number, ex.State, ex.Class); }
        catch (OperationCanceledException) { WriteFailure("CANCELLED"); }
        catch { WriteFailure("UNAVAILABLE"); }

        void WriteFailure(string disposition, int? sqlNumber = null, int? sqlState = null, int? sqlSeverity = null) =>
            Write("f05-load-failure-state.json", new { schema = "DEV_F05_LOAD_FAILURE_V1", source, runId = run.Id,
                tenant = "tenant-a", control, origin, browserExitCode, ownershipVerified, blockHeld, durableOutcomeKnown = false,
                disposition, startedUtc, endedUtc = DateTimeOffset.UtcNow, sqlNumber, sqlState, sqlSeverity });
    }

    private sealed class FailureRow
    {
        public int CommandRows { get; set; }
        public int AppliedRows { get; set; }
        public int RejectedRows { get; set; }
        public int LoadSources { get; set; }
        public int LoadLedgerEffects { get; set; }
        public decimal Main { get; set; }
        public decimal Truck { get; set; }
    }

    private void Write(string name, object row)
    {
        try
        {
            using var file = File.Open(Path.Combine(output, name), FileMode.CreateNew);
            JsonSerializer.Serialize(file, row);
        }
        catch { Notice(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        try { if (observer is not null) await observer.DisposeAsync(); }
        finally { try { File.Delete(handoff); } catch { Notice(); } }
    }

    internal void RecordParentCleanup(bool cleanupSucceeded)
    {
        Write("f05-load-cleanup.json", new { schema = "DEV_F05_LOAD_CLEANUP_V1", source, runId = run.Id,
            tenant = "tenant-a", control, cleanupSucceeded, handoffRemoved = !File.Exists(handoff) && !Directory.Exists(handoff),
            captureAttempted = captureStarted != 0, utc = DateTimeOffset.UtcNow });
    }

    private static void Notice() { try { Console.Error.WriteLine("DEV-F05 diagnostic evidence unavailable."); } catch { } }
}
