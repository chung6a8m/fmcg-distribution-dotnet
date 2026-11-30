using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace FmcgDms.Demo;

// Both arms retain the original stdout destination and lines. Only the
// buffered arm decouples the child stdout reader from that destination.
// Queue saturation is a visible backpressure fallback, never silent dropping.
internal sealed class Rel755c9StdoutRelay
{
    private const int MaxRecords = 8192;
    private const int MaxChars = 32 * 1024 * 1024;
    private readonly string directory, source, role, mode;
    private readonly string? sinkMode;
    private readonly List<string> sinkRows = [];
    private int sinkChars, sinkDropped;
    private readonly int childPid;
    private readonly Action<string> forward;
    private readonly long stamp = Stopwatch.GetTimestamp();
    private readonly object gate = new();
    private readonly List<string> witness = [];
    private readonly List<object> timings = [];
    private readonly BlockingCollection<Line>? queue;
    private readonly Thread? worker;
    private int dropped, witnessChars, overflow, forwardFaults;
    private long sequence;
    private sealed record Identity(string Id, string Route, string Kind, string Phase, string? LineHash = null);
    private sealed record Line(string Text, long Sequence, double ReceivedMs, Identity? Identity);

    internal static string? Mode => Rel755c7ClientTrace.C8Enabled &&
        Environment.GetEnvironmentVariable("FMCG_REL755C9_MODE") is ("inline" or "buffered")
        ? Environment.GetEnvironmentVariable("FMCG_REL755C9_MODE") : null;

    internal static Rel755c9StdoutRelay? TryCreate(string? directory, string? source, string role, int pid)
    {
        if (directory is null || source is null || Mode is not { } mode || role is not ("api" or "proxy")) return null;
        try
        {
            string? sink = Environment.GetEnvironmentVariable("FMCG_REL755C10_SINK");
            return new(directory, source, role, mode, pid, Console.WriteLine,
                role == "api" && mode == "buffered" && sink is ("sync" or "queued") ? sink : null);
        }
        catch { return null; }
    }

    internal Rel755c9StdoutRelay(string directory, string source, string role, string mode, int childPid, Action<string> forward, string? sinkMode = null)
    {
        this.directory = directory; this.source = source; this.role = role; this.mode = mode;
        this.childPid = childPid; this.forward = forward; this.sinkMode = sinkMode;
        if (mode == "buffered")
        {
            var buffer = new BlockingCollection<Line>(256);
            queue = buffer;
            worker = new Thread(() =>
            {
                foreach (var line in buffer.GetConsumingEnumerable()) Forward(line);
            }) { IsBackground = true, Name = "REL755C9 stdout relay" };
            worker.Start();
        }
    }

    private double Elapsed() => Stopwatch.GetElapsedTime(stamp).TotalMilliseconds;

    internal void Receive(string data)
    {
        double received = Elapsed();
        long seq = Interlocked.Increment(ref sequence);
        Identity? identity = null;
        try { identity = Inspect(data); }
        catch { lock (gate) dropped++; }
        var line = new Line(data, seq, received, identity);
        if (queue is null) Forward(line);
        else if (!queue.TryAdd(line))
        {
            Interlocked.Increment(ref overflow);
            // Preserve original ordering and lines if the bounded queue fills.
            queue.Add(line);
        }
    }

    private Identity? Inspect(string data)
    {
        int split = data.IndexOf(' ');
        if (split <= 0) return null;
        string kind = data[..split];
        bool isNew = kind is "REL755C9_API" or "REL755C9_PROXY";
        bool isSink = sinkMode is not null && kind == "REL755C10_SINK";
        if (!isNew && !isSink && kind is not ("D2_PEER_HTTP" or "REL755C8_SQL_TRACE" or "REL755C8_SQL_ABORT"
            or "REL755C8_SQL_COMPLETION" or "DEV_HTTP_PROXY")) return null;
        if (data.Length > 65536) { lock (gate) dropped++; return null; }
        string json = data[(split + 1)..];
        using var document = JsonDocument.Parse(json);
        var row = document.RootElement;
        string? id = row.GetProperty("id").GetString();
        string? route = row.GetProperty("route").GetString();
        if (id is null || !Guid.TryParseExact(id, "N", out var parsed) || parsed.ToString("N") != id ||
            route is not ("C1_SESSION" or "C1_SHIP_TO" or "C2_SESSION" or "C2_DRAFT" or "C2_CONFIRM" or "C2_RESERVE"
                or "D2_POST" or "D2_LOOKUP" or "D1_QUOTA" or "D1_CREDIT" or "D1_LOAD" or "C3_LOAD"
                or "C4_TRIPS" or "C4_LINES" or "C4_AR" or "C4_CASES"))
        { lock (gate) dropped++; return null; }
        string phase = "record";
        if (row.TryGetProperty("phase", out var phaseValue) || row.TryGetProperty("disposition", out phaseValue))
            phase = phaseValue.GetString() switch
            {
                "start" => "start", "end" => "end", "pipeline" => "pipeline", "completed" => "completed", "abort" => "abort",
                "ingress" => "ingress", "upstream-request" => "upstream-request", "upstream-headers" => "upstream-headers",
                "upstream-end" => "upstream-end", "upstream-aborted" => "upstream-aborted", "upstream-error" => "upstream-error",
                "client-finish" => "client-finish", "client-close" => "client-close", "proxy-error" => "proxy-error", _ => "other"
            };
        if (isSink)
        {
            lock (gate)
            {
                if (row.GetProperty("schema").GetString() != "REL755C10_SINK_V1" ||
                    row.GetProperty("apiPid").GetInt32() != childPid || row.GetProperty("mode").GetString() != sinkMode ||
                    sinkRows.Count >= MaxRecords || sinkChars + json.Length > MaxChars) sinkDropped++;
                else { sinkRows.Add(json); sinkChars += json.Length; }
            }
            // Forward the line unchanged; do not change the C9 relay inventory.
            return null;
        }
        if (isNew)
        {
            lock (gate)
            {
                if (witness.Count >= MaxRecords || witnessChars + json.Length > MaxChars) dropped++;
                else { witness.Add(json); witnessChars += json.Length; }
            }
        }
        string? hash = sinkMode is not null && kind is ("D2_PEER_HTTP" or "REL755C8_SQL_TRACE" or
            "REL755C8_SQL_ABORT" or "REL755C8_SQL_COMPLETION")
            ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(data))) : null;
        return new(id, route, kind, phase, hash);
    }

    private void Forward(Line line)
    {
        double started = Elapsed();
        bool fault = false;
        try { forward(line.Text); }
        catch { fault = true; Interlocked.Increment(ref forwardFaults); }
        double ended = Elapsed();
        if (line.Identity is not { } identity) return;
        try
        {
            lock (gate)
            {
                if (timings.Count >= MaxRecords) { dropped++; return; }
                timings.Add(new { schema = "REL755C9_RELAY_V1", id = identity.Id, route = identity.Route,
                    kind = identity.Kind, phase = identity.Phase, sequence = line.Sequence, childPid,
                    parentPid = Environment.ProcessId, receivedMs = line.ReceivedMs, forwardStartMs = started,
                    forwardEndMs = ended, fault, lineHash = identity.LineHash });
            }
        }
        catch { lock (gate) dropped++; }
    }

    internal void Finish()
    {
        // Called by the existing stdout EOF callback, not a business request.
        // A killed child or non-drained relay is an evidence gap, not success.
        bool drained = true;
        try
        {
            if (queue is not null)
            {
                queue.CompleteAdding();
                drained = worker!.Join(TimeSpan.FromSeconds(5));
                if (drained) queue.Dispose();
            }
            string captureId = Guid.NewGuid().ToString("N");
            string path = Path.Combine(directory, "rel755c9-" + role + "-" + captureId);
            string[] raw, sink; object[] relay; int lost, lostSink;
            lock (gate)
            {
                raw = witness.ToArray(); relay = timings.ToArray(); lost = dropped;
                sink = sinkRows.ToArray(); lostSink = sinkDropped;
            }
            if (sinkMode is not null)
            {
                using var output = new StreamWriter(File.Open(path + "-sink.ndjson", FileMode.CreateNew));
                foreach (var row in sink) output.WriteLine(row);
            }
            using (var output = new StreamWriter(File.Open(path + "-witness.ndjson", FileMode.CreateNew)))
                foreach (var row in raw) output.WriteLine(row);
            using (var output = new StreamWriter(File.Open(path + "-relay.ndjson", FileMode.CreateNew)))
                foreach (var row in relay) output.WriteLine(JsonSerializer.Serialize(row));
            using var receipt = File.Open(path + "-capture.json", FileMode.CreateNew);
            JsonSerializer.Serialize(receipt, new { schema = "REL755C9_CAPTURE_V1", source, runId = Path.GetFileName(directory),
                captureId, role, mode, childPid, parentPid = Environment.ProcessId, eof = true, drained,
                witnessCount = raw.Length, relayCount = relay.Length, dropped = lost,
                overflow = Volatile.Read(ref overflow), forwardFaults = Volatile.Read(ref forwardFaults),
                sinkMode, sinkCount = sink.Length, sinkDropped = lostSink });
        }
        catch { try { Console.Error.WriteLine("REL755C9 stdout receipt unavailable."); } catch { } }
    }
}
