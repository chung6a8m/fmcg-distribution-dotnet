using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FmcgDms.Api.Persistence;

// C10 only: move the original redacted diagnostic line, not a business action,
// off the request thread. Both arms serialize once on the caller and use the
// identical original sink. Metadata is normally published off the caller.
internal sealed class Rel755c10SinkPublisher
{
    private const int MaxLineChars = 65536;
    private readonly string mode;
    private readonly BlockingCollection<Action> queue;
    private readonly Thread worker;
    private readonly long stamp = Stopwatch.GetTimestamp();
    private long sequence;
    private static readonly Lazy<Rel755c10SinkPublisher?> Shared = new(() =>
    {
        string? mode = Environment.GetEnvironmentVariable("FMCG_REL755C10_SINK");
        if (Rel755c9ResponseTrace.Mode != "buffered" || mode is not ("sync" or "queued")) return null;
        try { return new(mode); }
        catch { return null; } // Original C9 behavior remains; verifier detects missing C10 records.
    });

    // The C9 fence already requires hosted Windows PR synthetic opt-in.
    internal static Rel755c10SinkPublisher? Active => Shared.Value;

    private sealed record Work(Action<string> Sink, string Line, string Id, string Route, string Kind,
        string Phase, long Sequence, double SerializationMs, double DispatchMs, int CallerThread);
    private sealed record Result(string Delivery, double SinkStartMs, double SinkEndMs, int SinkThread, bool Fault);

    internal Rel755c10SinkPublisher(string mode, int capacity = 256)
    {
        if (mode is not ("sync" or "queued")) throw new ArgumentOutOfRangeException(nameof(mode));
        this.mode = mode;
        queue = new(capacity);
        worker = new Thread(() =>
        {
            foreach (var work in queue.GetConsumingEnumerable())
                try { work(); } catch { /* Missing metadata remains a gap. */ }
        }) { IsBackground = true, Name = "REL755C10 API diagnostic sink" };
        worker.Start();
    }

    private double Elapsed() => Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;
    private bool Admit(Action work)
    {
        try { return queue.TryAdd(work); }
        catch (InvalidOperationException) { return false; }
    }

    internal void Dispatch(Action<string> sink, string line, string id, string route, string kind, string phase,
        double serializationMs)
    {
        var work = new Work(sink, line, id, route, kind, phase, Interlocked.Increment(ref sequence),
            serializationMs, Elapsed(), Environment.CurrentManagedThreadId);
        if (mode == "queued" && line.Length <= MaxLineChars && Admit(() => ExecuteQueued(work))) return;

        // Saturation/oversize is explicitly invalid for the contrast. Preserve
        // the original line once, even if this means inline fallback/reordering.
        double started = Elapsed();
        int thread = Environment.CurrentManagedThreadId;
        bool fault = false;
        try { sink(line); }
        catch { fault = true; throw; }
        finally
        {
            var result = new Result(mode == "sync" ? "sync" : "overflow-inline", started, Elapsed(), thread, fault);
            if (line.Length > MaxLineChars || !Admit(() => Publish(work, result, false)))
                Publish(work, result, true);
        }
    }

    private void ExecuteQueued(Work work)
    {
        double started = Elapsed();
        int thread = Environment.CurrentManagedThreadId;
        bool fault = false;
        try { work.Sink(work.Line); }
        catch { fault = true; } // Same diagnostic-only fault boundary; never retry the sink.
        Publish(work, new("queued", started, Elapsed(), thread, fault), false);
    }

    private void Publish(Work work, Result result, bool metadataFallback)
    {
        try
        {
            string lineHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(work.Line)));
            work.Sink("REL755C10_SINK " + JsonSerializer.Serialize(new
            {
                schema = "REL755C10_SINK_V1", mode, apiPid = Environment.ProcessId, id = work.Id,
                route = work.Route, kind = work.Kind, phase = work.Phase, sequence = work.Sequence, lineHash,
                serializationMs = work.SerializationMs, dispatchMs = work.DispatchMs, callerThread = work.CallerThread,
                delivery = result.Delivery, sinkStartMs = result.SinkStartMs, sinkEndMs = result.SinkEndMs,
                sinkThread = result.SinkThread, fault = result.Fault, metadataFallback
            }));
        }
        catch { /* Missing record is fail-closed against original relay and C9 call inventory. */ }
    }

    // Test-only controlled drain. Hosted child lifetimes remain unchanged;
    // a kill before the queue drains is missing evidence, not success.
    internal bool CompleteForTest(TimeSpan timeout)
    {
        queue.CompleteAdding();
        bool drained = worker.Join(timeout);
        if (drained) queue.Dispose();
        return drained;
    }
}
