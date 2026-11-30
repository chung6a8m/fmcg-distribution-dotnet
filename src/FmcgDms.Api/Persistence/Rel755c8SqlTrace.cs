using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

// Hosted synthetic D2 middleware only. Buffer bounded metadata, not per-phase console I/O.
// No payload, SQL text, paths, exception messages or identity until ownership has been verified.
internal sealed class Rel755c8SqlTrace : IDisposable
{
    private static readonly AsyncLocal<Rel755c8SqlTrace?> Current = new();
    private readonly Rel755c8SqlTrace? prior;
    private readonly string id, route;
    private readonly Action<string> write;
    private readonly Action<string, object, string>? emitRecord;
    private readonly long stamp = Stopwatch.GetTimestamp();
    private readonly object gate = new();
    private readonly List<object> events = [];
    private string stage = "request";
    private string? tenant;
    private int? spid;
    private Guid? connectionId;
    private bool faultRecorded, truncated;
    internal static bool HostedOptIn => OperatingSystem.IsWindows() &&
        Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
        Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows" &&
        Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "pull_request" &&
        Environment.GetEnvironmentVariable("FMCG_REL755C8_WITNESS") == "1";

    private Rel755c8SqlTrace(string id, string route, Action<string> write, Action<string, object, string>? emitRecord)
    {
        this.id = id; this.route = route; this.write = write; this.emitRecord = emitRecord;
        prior = Current.Value; Current.Value = this;
        Add("request-start");
    }

    internal static Rel755c8SqlTrace? Begin(string id, string route, bool enabled, Action<string> write,
        Action<string, object, string>? emitRecord = null) =>
        enabled && route is ("C1_SESSION" or "C1_SHIP_TO" or "C2_SESSION" or "C2_DRAFT" or "C2_CONFIRM" or "C2_RESERVE" or "D2_POST" or "D2_LOOKUP") &&
        Guid.TryParseExact(id, "N", out var parsed) && parsed.ToString("N") == id
            ? new(id, route, write, emitRecord) : null;

    private object Record(string kind, string value, Exception? error = null)
    {
        var sql = error as SqlException;
        return new { kind, stage = value, tenant, spid, connectionId, utc = DateTimeOffset.UtcNow,
            elapsedMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds,
            threadPoolThreads = ThreadPool.ThreadCount, pendingWork = ThreadPool.PendingWorkItemCount,
            completedWork = ThreadPool.CompletedWorkItemCount,
            sqlNumber = sql?.Number, sqlState = sql?.State, sqlSeverity = sql?.Class, sqlErrorConnectionId = sql?.ClientConnectionId,
            fault = error is null ? null : error is SqlException ? "sql" :
                error is OperationCanceledException ? "cancelled" : "other" };
    }

    private void Add(string value, Exception? error = null)
    {
        try
        {
            lock (gate)
            {
                if (events.Count >= 80) { truncated = true; return; }
                if (error is null) stage = value;
                events.Add(Record(error is null ? "phase" : "fault", value, error));
            }
        }
        catch { /* Diagnostics cannot replace the original outcome. */ }
    }

    internal static void Mark(string stage) => Current.Value?.Add(stage);
    internal static void MarkBound(string stage, string tenant, SqlConnection db)
    {
        if (Current.Value is not { } trace) return;
        try
        {
            if (tenant is not ("tenant-a" or "tenant-b")) return;
            lock (trace.gate) { trace.tenant = tenant; trace.spid = db.ServerProcessId; trace.connectionId = db.ClientConnectionId; }
            trace.Add(stage);
        }
        catch { }
    }
    internal static void Fault(Exception error)
    {
        if (Current.Value is not { } trace) return;
        lock (trace.gate)
        {
            if (trace.faultRecorded) return;
            trace.faultRecorded = true; trace.Add(trace.stage, error);
        }
    }

    internal CancellationTokenRegistration RegisterAbort(CancellationToken token)
    {
        try
        {
            return token.UnsafeRegister(static state => ((Rel755c8SqlTrace)state!).EmitAbort(), this);
        }
        catch { return default; }
    }

    private void EmitRecord(string kind, object row)
    {
        if (emitRecord is not null) emitRecord(kind, row, "record");
        else write(kind + " " + JsonSerializer.Serialize(row));
    }

    private void EmitAbort()
    {
        // Record the last known phase even if the request never reaches normal middleware disposal.
        // No new SQL call and no wait for the cancelled command.
        try
        {
            object[] rows; bool wasTruncated; object last;
            lock (gate)
            {
                rows = events.ToArray(); wasTruncated = truncated;
                last = Record("abort", stage);
            }
            EmitRecord("REL755C8_SQL_ABORT", new {
                schema = "REL755C8_SQL_ABORT_V1", id, route, apiPid = Environment.ProcessId,
                truncated = wasTruncated, rows, last });
        }
        catch { }
    }

    internal void ObserveResponse(HttpContext context)
    {
        // Callbacks retain explicit trace identity; OnCompleted can follow AsyncLocal disposal.
        try
        {
            context.Response.OnStarting(() => { Add("response-on-starting"); return Task.CompletedTask; });
            context.Response.OnCompleted(() =>
            {
                try
                {
                    object row;
                    lock (gate) row = Record("phase", "response-on-completed");
                    EmitRecord("REL755C8_SQL_COMPLETION", new {
                        schema = "REL755C8_SQL_COMPLETION_V1", id, route, apiPid = Environment.ProcessId,
                        responseStarted = context.Response.HasStarted,
                        requestAborted = context.RequestAborted.IsCancellationRequested, row });
                }
                catch { }
                return Task.CompletedTask;
            });
        }
        catch { /* Missing callback evidence is not success. */ }
    }

    internal static IResult WrapResult(IResult result) =>
        Current.Value is { } trace ? new TracedResult(trace, result) : result;
    private sealed class TracedResult(Rel755c8SqlTrace trace, IResult inner) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            trace.Add("result-execute-start");
            try { await inner.ExecuteAsync(context); trace.Add("result-execute-complete"); }
            catch (Exception ex) { Fault(ex); throw; }
        }
    }

    public void Dispose()
    {
        Current.Value = prior;
        try
        {
            object[] rows; bool wasTruncated;
            lock (gate) { rows = events.ToArray(); wasTruncated = truncated; }
            EmitRecord("REL755C8_SQL_TRACE", new {
                schema = "REL755C8_SQL_TRACE_V1", id, route, apiPid = Environment.ProcessId,
                truncated = wasTruncated, rows });
        }
        catch { }
    }
}
