using System.Diagnostics;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Only called by the existing nonce/tenant/DMV-visibility-verified managed child.
// No extra connection, SQL write, server-wide reset or raw database/file path.
internal sealed class Rel755c6IoSampler : IDisposable
{
    private readonly StreamWriter writer;
    private readonly string source, runId, scope, tenant;
    private readonly long stamp = Stopwatch.GetTimestamp();
    private long? last;
    private int ordinal;
    private bool capped;
    private Rel755c6IoSampler(StreamWriter writer, string source, string runId, string scope, string tenant)
    {
        this.writer = writer; this.source = source; this.runId = runId; this.scope = scope; this.tenant = tenant;
    }
    internal static Rel755c6IoSampler? TryCreate(string directory, string source, string runId, string scope, string tenant)
    {
        try
        {
            var writer = new StreamWriter(File.Open(Path.Combine(directory, $"rel755c6-{scope}-{tenant}-io.ndjson"),
                FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            var sampler = new Rel755c6IoSampler(writer, source, runId, scope, tenant);
            sampler.Write("start", new { intervalMs = 500, commandTimeoutMs = 1000 });
            return sampler;
        }
        catch { return null; }
    }
    internal async Task Sample(SqlConnection db, CancellationToken ct)
    {
        if (capped || ct.IsCancellationRequested ||
            (last is long previous && Stopwatch.GetElapsedTime(previous).TotalMilliseconds < 500)) return;
        last = Stopwatch.GetTimestamp();
        if (ordinal >= 180 || writer.BaseStream.Position >= 512 * 1024 - 8192) { capped = true; return; }
        var begin = DateTimeOffset.UtcNow;
        try
        {
            using var rows = await db.QueryMultipleAsync(new CommandDefinition("""
                SELECT f.file_id AS fileId, f.type_desc AS fileKind,
                    CASE WHEN f.physical_name LIKE '[A-Za-z]:%' THEN UPPER(LEFT(f.physical_name,2)) ELSE NULL END AS drive,
                    v.sample_ms AS engineSampleMs, v.num_of_reads AS reads, v.num_of_writes AS writes,
                    v.num_of_bytes_read AS bytesRead, v.num_of_bytes_written AS bytesWritten,
                    v.io_stall_read_ms AS readStallMs, v.io_stall_write_ms AS writeStallMs,
                    v.io_stall AS totalStallMs
                FROM sys.dm_io_virtual_file_stats(DB_ID(),NULL) v
                JOIN sys.database_files f ON f.file_id=v.file_id
                WHERE v.database_id=DB_ID() AND f.type IN (0,1)
                ORDER BY f.file_id;
                SELECT RTRIM(counter_name) AS name, cntr_value AS value, cntr_type AS type
                FROM sys.dm_os_performance_counters
                WHERE RTRIM(instance_name)=DB_NAME() AND RTRIM(object_name) LIKE '%:Databases'
                    AND RTRIM(counter_name) IN ('Log Flushes/sec','Log Bytes Flushed/sec','Log Flush Waits/sec',
                        'Log Flush Wait Time','Log Flush Write Time (ms)')
                ORDER BY counter_name;
                """, commandTimeout: 1, cancellationToken: ct));
            var fs = (await rows.ReadAsync<FileCounter>()).ToArray();
            var logs = (await rows.ReadAsync<LogCounter>()).ToArray();
            if (fs.Length is 0 or > 8 || logs.Length > 8)
                Write("unavailable", new { startedUtc = begin, reason = "inventory" });
            else Write("sample", new { startedUtc = begin, files = fs, logCounters = logs,
                logCounterStatus = logs.Length == 0 ? "unavailable" : "captured" });
        }
        catch (SqlException ex) { Write("unavailable", new { startedUtc = begin, reason = "sql", sqlNumber = ex.Number }); }
        catch (OperationCanceledException) { Write("unavailable", new { startedUtc = begin, reason = "cancelled" }); }
        catch { Write("unavailable", new { startedUtc = begin, reason = "other" }); }
    }
    private void Write(string kind, object data)
    {
        try
        {
            writer.WriteLine(JsonSerializer.Serialize(new { schema = "REL755C6_IO_V1", source, runId, scope, tenant,
                observerPid = Environment.ProcessId, ordinal = ++ordinal, kind, utc = DateTimeOffset.UtcNow,
                elapsedMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds, data },
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            writer.Flush();
        }
        catch { }
    }
    public void Dispose()
    {
        Write("stop", new { capped });
        try { writer.Dispose(); } catch { }
    }
    private sealed class FileCounter
    {
        public int FileId { get; set; }
        public string FileKind { get; set; } = "";
        public string? Drive { get; set; }
        public long EngineSampleMs { get; set; }
        public long Reads { get; set; }
        public long Writes { get; set; }
        public long BytesRead { get; set; }
        public long BytesWritten { get; set; }
        public long ReadStallMs { get; set; }
        public long WriteStallMs { get; set; }
        public long TotalStallMs { get; set; }
    }
    private sealed class LogCounter
    {
        public string Name { get; set; } = "";
        public long Value { get; set; }
        public int Type { get; set; }
    }
}
