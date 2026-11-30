using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

// Existing hosted synthetic middleware only. No payload, SQL text, credentials,
// database name or exception message. A SPID is recorded only after ownership proof.
internal sealed class Rel755c4SqlTrace : IDisposable
{
    private static readonly AsyncLocal<Rel755c4SqlTrace?> Current = new();
    private readonly Rel755c4SqlTrace? prior;
    private readonly string id, route;
    private readonly Action<string> write;
    private readonly long started = Stopwatch.GetTimestamp();
    private string stage = "request";
    private string? tenant;
    private int? spid;
    private bool faultRecorded;

    private Rel755c4SqlTrace(string id, string route, Action<string> write)
    {
        this.id = id; this.route = route; this.write = write;
        prior = Current.Value;
        Current.Value = this;
    }

    internal static Rel755c4SqlTrace? Begin(string id, string route, bool enabled, Action<string> write, bool includeD2 = false) =>
        enabled && (route is ("C1_SESSION" or "C2_CONFIRM") || includeD2 && route == "D2_POST") &&
        Guid.TryParseExact(id, "N", out var parsed) && parsed.ToString("N") == id
            ? new(id, route, write) : null;

    internal static void Mark(string stage)
    {
        if (Current.Value is not { } trace) return;
        trace.stage = stage;
        trace.Emit("phase", null);
    }

    internal static void MarkBound(string stage, string tenant, SqlConnection db)
    {
        if (Current.Value is not { } trace) return;
        try
        {
            if (tenant is not ("tenant-a" or "tenant-b")) return;
            trace.tenant = tenant;
            trace.spid = db.ServerProcessId;
            Mark(stage);
        }
        catch { /* Never change the original outcome. */ }
    }

    internal static void Fault(Exception error)
    {
        if (Current.Value is not { faultRecorded: false } trace) return;
        trace.faultRecorded = true;
        trace.Emit("fault", error);
    }

    private void Emit(string kind, Exception? error)
    {
        try
        {
            var sql = error as SqlException;
            write("REL755C4_SQL " + JsonSerializer.Serialize(new
            {
                schema = "REL755C4_SQL_PHASE_V1", id, route, kind, stage, tenant, spid,
                apiPid = Environment.ProcessId, utc = DateTimeOffset.UtcNow,
                elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                fault = error is null ? null : error is SqlException ? "sql" :
                    error is OperationCanceledException ? "cancelled" : "other",
                sqlNumber = sql?.Number, sqlState = sql?.State, sqlSeverity = sql?.Class
            }));
        }
        catch { /* Never change the original outcome. */ }
    }
    public void Dispose() => Current.Value = prior;
}
