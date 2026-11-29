using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace FmcgDms.Demo;

// No payloads, URL, headers, exception strings or EventSource payloads retained.
// Transport callbacks are execution-context witnesses, not a guaranteed mapping
// for background connection events; unbound callbacks are explicitly counted.
internal sealed class Rel755c7ClientTrace(long start)
{
    private const int MaxRows = 128;
    private static readonly AsyncLocal<Rel755c7ClientTrace?> Current = new();
    private static readonly Lazy<HttpEvents> Listener = new(() => new HttpEvents());
    private static long unbound;
    private readonly object gate = new();
    private readonly List<object> rows = [];
    private int dropped;
    private readonly long unboundAtStart = Interlocked.Read(ref unbound);

    internal static string? Mode =>
        OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
        Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows" &&
        Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "pull_request" &&
        Environment.GetEnvironmentVariable("FMCG_REL755C7_MODE") is ("sync" or "deferred") &&
        Environment.GetEnvironmentVariable("FMCG_D2_PEER_WITNESS") == "1"
            ? Environment.GetEnvironmentVariable("FMCG_REL755C7_MODE") : null;

    internal static void Warmup() { try { _ = Listener.Value; } catch { } }

    internal void Mark(string phase, bool? taskCompleted = null)
    {
        try
        {
            lock (gate)
            {
                if (rows.Count >= MaxRows) { dropped++; return; }
                rows.Add(new { phase, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                    utc = DateTimeOffset.UtcNow, thread = Environment.CurrentManagedThreadId,
                    pending = ThreadPool.PendingWorkItemCount, threads = ThreadPool.ThreadCount,
                    completed = ThreadPool.CompletedWorkItemCount,
                    gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2),
                    taskCompleted });
            }
        }
        catch { Interlocked.Increment(ref dropped); }
    }

    // The original default ResponseContentRead overload, timeout and caller token
    // stay intact. Task return is not headers received; EventSource is separate.
    internal async Task<HttpResponseMessage> Send(HttpClient client, HttpRequestMessage request, CancellationToken ct)
    {
        var prior = Current.Value;
        Current.Value = this;
        Mark("send-enter");
        try
        {
            var task = client.SendAsync(request, ct);
            Mark("send-task-return", task.IsCompleted);
            var response = await task;
            Mark("send-complete");
            return response;
        }
        catch { Mark("send-fault"); throw; }
        finally { Current.Value = prior; }
    }

    internal object Snapshot()
    {
        lock (gate) return new { rows = rows.ToArray(), dropped,
            unboundProcessCallbacksDuringWindow = Interlocked.Read(ref unbound) - unboundAtStart };
    }

    private sealed class HttpEvents : EventListener
    {
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "System.Net.Http")
                EnableEvents(eventSource, EventLevel.Informational, EventKeywords.All);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventName is not ("RequestStart" or "RequestStop" or "RequestFailed" or
                "RequestLeftQueue" or "RequestHeadersStart" or "RequestHeadersStop" or
                "ResponseHeadersStart" or "ResponseHeadersStop" or "ResponseContentStart" or "ResponseContentStop")) return;
            try
            {
                if (Current.Value is { } trace) trace.Mark("net-" + e.EventName);
                else Interlocked.Increment(ref unbound);
            }
            catch { }
        }
    }
}
