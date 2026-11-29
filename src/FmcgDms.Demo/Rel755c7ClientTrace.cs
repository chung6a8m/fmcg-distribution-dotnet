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
    private readonly List<object> transport = [];
    private int transportDropped;
    private static long unboundStream;
    private readonly long unboundStreamAtStart = Interlocked.Read(ref unboundStream);
    internal static Rel755c7ClientTrace? Active => Current.Value;
    internal static void UnboundStream() => Interlocked.Increment(ref unboundStream);
    private readonly long unboundAtStart = Interlocked.Read(ref unbound);

    internal static string? Mode =>
        OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true" &&
        Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") == "github-hosted" &&
        Environment.GetEnvironmentVariable("RUNNER_OS") == "Windows" &&
        Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "pull_request" &&
        Environment.GetEnvironmentVariable("FMCG_REL755C7_MODE") is ("sync" or "deferred") &&
        Environment.GetEnvironmentVariable("FMCG_D2_PEER_WITNESS") == "1"
            ? Environment.GetEnvironmentVariable("FMCG_REL755C7_MODE") : null;

    internal static bool C8Enabled => Mode is not null && Environment.GetEnvironmentVariable("FMCG_REL755C8_WITNESS") == "1";
    internal static bool TransportEnabled => C8Enabled && Environment.GetEnvironmentVariable("FMCG_REL755C8_TRANSPORT") == "1";

    internal void TransportMark(string phase, long? connectionId = null, double? queueMs = null,
        long? streamId = null, long? operation = null, int? bytes = null, bool? synchronous = null, string? probe = null)
    {
        try
        {
            lock (gate)
            {
                if (transport.Count >= 256) { transportDropped++; return; }
                transport.Add(new { phase, elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                    utc = DateTimeOffset.UtcNow, connectionId, queueMs, streamId, operation, bytes, synchronous, probe,
                    thread = Environment.CurrentManagedThreadId, pending = ThreadPool.PendingWorkItemCount,
                    threads = ThreadPool.ThreadCount });
            }
        }
        catch { Interlocked.Increment(ref transportDropped); }
    }

    private int pendingReadProbe;
    internal void ProbePendingRead()
    {
        if (Interlocked.Exchange(ref pendingReadProbe, 1) == 0) Probe("read-pending");
    }

    private void Probe(string label)
    {
        if (!TransportEnabled) return;
        try
        {
            TransportMark("scheduler-enqueue", probe: label);
            if (!ThreadPool.UnsafeQueueUserWorkItem(static s => s.Trace.TransportMark("scheduler-run", probe: s.Label),
                    (Trace: this, Label: label), preferLocal: false))
                TransportMark("scheduler-rejected", probe: label);
        }
        catch { Interlocked.Increment(ref transportDropped); }
    }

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
        Probe("send-enter");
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
            unboundProcessCallbacksDuringWindow = Interlocked.Read(ref unbound) - unboundAtStart,
            transport = transport.ToArray(), transportDropped,
            unboundStreamCallbacksDuringWindow = Interlocked.Read(ref unboundStream) - unboundStreamAtStart };
    }

    // Only two numeric allowlisted payload fields are read. No URI, address, SQL or exception text.
    private static object? Number(EventWrittenEventArgs e, string name)
    {
        if (e.PayloadNames is null || e.Payload is null) return null;
        for (int i = 0; i < e.PayloadNames.Count && i < e.Payload.Count; i++)
            if (string.Equals(e.PayloadNames[i], name, StringComparison.OrdinalIgnoreCase)) return e.Payload[i];
        return null;
    }

    private sealed class HttpEvents : EventListener
    {
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "System.Net.Http" || C8Enabled && eventSource.Name == "System.Net.Sockets")
                EnableEvents(eventSource, EventLevel.Informational, EventKeywords.All);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (C8Enabled && e.EventName is ("ConnectionEstablished" or "ConnectionClosed" or "ConnectStart" or "ConnectStop" or "ConnectFailed" or "RequestHeadersStart" or "RequestLeftQueue" or "ResponseHeadersStart" or "ResponseHeadersStop"))
            {
                try
                {
                    if (Current.Value is { } active)
                    {
                        active.TransportMark("event-" + e.EventName, connectionId: Number(e, "connectionId") is long id ? id : null,
                            queueMs: Number(e, "timeOnQueueMilliseconds") is double ms && double.IsFinite(ms) && ms >= 0 ? ms : null);
                    }
                    else Interlocked.Increment(ref unbound);
                }
                catch { Interlocked.Increment(ref unbound); }
            }
            if (e.EventName is not ("RequestStart" or "RequestStop" or "RequestFailed" or
                "RequestLeftQueue" or "RequestHeadersStart" or "RequestHeadersStop" or
                "ResponseHeadersStart" or "ResponseHeadersStop" or "ResponseContentStart" or "ResponseContentStop")) return;
            try
            {
                if (Current.Value is { } trace)
                {
                    trace.Mark("net-" + e.EventName);
                    if (e.EventName == "RequestHeadersStop") trace.Probe("request-headers-stop");
                }
                else Interlocked.Increment(ref unbound);
            }
            catch { }
        }
    }
}
