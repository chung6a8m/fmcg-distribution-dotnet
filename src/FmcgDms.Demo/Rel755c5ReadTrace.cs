using System.Diagnostics;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// The original oracle's connection setup only; no additional SQL operations.
internal sealed class Rel755c5ReadTrace : IDisposable
{
    private static readonly AsyncLocal<Rel755c5ReadTrace?> Current = new();
    private readonly Rel755c5ReadTrace? prior;
    private readonly string source, runId, scope, output;
    private Rel755c5ReadTrace(string source, string runId, string scope, string output)
    {
        this.source = source; this.runId = runId; this.scope = scope; this.output = output;
        prior = Current.Value; Current.Value = this;
    }

    internal static Rel755c5ReadTrace? Enter(string root, string source, string runId, string scope)
    {
        if (Rel755c5Experiment.Arm is null || scope is not ("D2-12-A" or "D2-12-B")) return null;
        string? output = DevSqlObserver.EvidenceDirectory(root, runId, "app02d2", scope);
        return output is null ? null : new(source, runId, scope, output);
    }

    internal static Operation? Begin(string runId, string tenant) =>
        Current.Value is { } trace && trace.runId == runId &&
        tenant == (trace.scope.EndsWith("-A", StringComparison.Ordinal) ? "tenant-a" : "tenant-b")
            ? new(trace, tenant) : null;

    internal sealed class Operation(Rel755c5ReadTrace parent, string tenant) : IDisposable
    {
        private readonly string id = Guid.NewGuid().ToString("N");
        private readonly long stamp = Stopwatch.GetTimestamp();
        private readonly DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        private string stage = "start";
        private bool failed;
        private int ordinal;
        internal void Mark(string value) { stage = value; Emit("phase", null); }
        internal void Fault(Exception error) { failed = true; Emit("fault", error); }
        private void Emit(string kind, Exception? error)
        {
            var sql = error as SqlException;
            Rel755c5Experiment.Write(parent.output, $"rel755c5-read-{id}-{++ordinal:D2}.json", new
            {
                schema = "REL755C5_READ_PHASE_V1", source = parent.source, runId = parent.runId,
                scope = parent.scope, tenant, id, ordinal, kind, stage, pid = Environment.ProcessId,
                startedUtc, utc = DateTimeOffset.UtcNow, elapsedMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds,
                sqlNumber = sql?.Number, sqlState = sql?.State, sqlSeverity = sql?.Class,
                fault = error is null ? null : error is SqlException ? "sql" :
                    error is OperationCanceledException ? "cancelled" : "other"
            });
        }
        public void Dispose() => Emit(failed ? "end-failed" : "end", null);
    }
    public void Dispose() => Current.Value = prior;
}
