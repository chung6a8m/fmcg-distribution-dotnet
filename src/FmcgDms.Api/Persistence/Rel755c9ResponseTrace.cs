using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace FmcgDms.Api.Persistence;

// Nonofficial hosted diagnostic only. No extra write, flush, completion or SQL
// call on the original response. Metadata is bounded and published off-request.
internal sealed class Rel755c9ResponseTrace : IDisposable
{
    private const int MaxRows = 256;
    private readonly HttpContext context;
    private readonly string id, route, mode;
    private readonly Action<string> write;
    private readonly Action<object> publish;
    private readonly long stamp = Stopwatch.GetTimestamp();
    private readonly object gate = new();
    private readonly List<object> rows = [];
    private readonly IHttpResponseBodyFeature? original;
    private readonly BodyFeature? wrapped;
    private CancellationTokenRegistration abort;
    private long nextOperation;
    private int dropped;
    private static int publicationDrops;

    internal static string? Mode => Rel755c8SqlTrace.HostedOptIn &&
        Environment.GetEnvironmentVariable("FMCG_REL755C9_MODE") is ("inline" or "buffered")
        ? Environment.GetEnvironmentVariable("FMCG_REL755C9_MODE") : null;

    private static readonly Lazy<BlockingCollection<(Action<string> Write, object Row)>> Publisher = new(() =>
    {
        var queue = new BlockingCollection<(Action<string> Write, object Row)>(512);
        var thread = new Thread(() =>
        {
            foreach (var item in queue.GetConsumingEnumerable())
                try { item.Write("REL755C9_API " + JsonSerializer.Serialize(item.Row)); }
                catch { Interlocked.Increment(ref publicationDrops); }
        }) { IsBackground = true, Name = "REL755C9 metadata publisher" };
        thread.Start();
        return queue;
    });

    internal static Rel755c9ResponseTrace? TryBegin(HttpContext context, string id, string route, Action<string> write)
    {
        if (Mode is not { } mode) return null;
        try
        {
            return new(context, id, route, mode, write, row =>
            {
                try
                {
                    if (!Publisher.Value.TryAdd((write, row))) Interlocked.Increment(ref publicationDrops);
                }
                catch { Interlocked.Increment(ref publicationDrops); }
            });
        }
        catch { return null; }
    }

    // Injectable metadata publisher for deterministic tests; normal middleware
    // calls TryBegin only after route and canonical correlation validation.
    internal Rel755c9ResponseTrace(HttpContext context, string id, string route, string mode,
        Action<string> write, Action<object> publish)
    {
        this.context = context; this.id = id; this.route = route; this.mode = mode;
        this.write = write; this.publish = publish;
        original = context.Features.Get<IHttpResponseBodyFeature>();
        if (original is not null)
        {
            wrapped = new BodyFeature(original, this);
            context.Features.Set<IHttpResponseBodyFeature>(wrapped);
        }
        Mark("request-start");
        if (wrapped is null) Mark("body-feature-unavailable");
        try
        {
            context.Response.OnStarting(() => { Mark("response-starting"); return Task.CompletedTask; });
            context.Response.OnCompleted(() =>
            {
                Mark("response-completed");
                Snapshot("completed");
                return Task.CompletedTask;
            });
            abort = context.RequestAborted.UnsafeRegister(static state =>
            {
                var trace = (Rel755c9ResponseTrace)state!;
                trace.Mark("request-aborted");
                trace.Snapshot("abort");
            }, this);
        }
        catch { Mark("callback-unavailable"); }
    }

    private void Mark(string stage, long? operation = null, string? label = null, long? bytes = null,
        string? outcome = null)
    {
        try
        {
            lock (gate)
            {
                if (rows.Count >= MaxRows) { dropped++; return; }
                rows.Add(new { stage, operation, label, bytes, outcome,
                    elapsedMs = Stopwatch.GetElapsedTime(stamp).TotalMilliseconds,
                    thread = Environment.CurrentManagedThreadId });
            }
        }
        catch { Interlocked.Increment(ref dropped); }
    }

    private long Begin(string label, long? bytes = null)
    {
        long op = Interlocked.Increment(ref nextOperation);
        Mark("operation-start", op, label, bytes);
        return op;
    }
    private void End(long op, string label, string outcome = "returned")
        => Mark("operation-end", op, label, outcome: outcome);

    // C9 labels retain caller-side duration; in C10 queued mode this is
    // admission, not the actual sink call. The C10 record measures that separately.
    internal void Write(string line) => MeasureWrite(line, () => write(line));

    internal void WriteRecord(string kind, object row, string phase)
    {
        if (Rel755c10SinkPublisher.Active is not { } publisher)
        {
            Write(kind + " " + JsonSerializer.Serialize(row));
            return;
        }
        long started = Stopwatch.GetTimestamp();
        string line = kind + " " + JsonSerializer.Serialize(row);
        double serializationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        MeasureWrite(line, () => publisher.Dispatch(write, line, id, route, kind, phase, serializationMs));
    }

    private void MeasureWrite(string line, Action send)
    {
        string label = line.StartsWith("REL755C8_SQL_TRACE ", StringComparison.Ordinal) ? "sql-trace-log"
            : line.StartsWith("REL755C8_SQL_ABORT ", StringComparison.Ordinal) ? "sql-abort-log"
            : line.StartsWith("REL755C8_SQL_COMPLETION ", StringComparison.Ordinal) ? "sql-completion-log"
            : "api-log";
        long op = Begin(label);
        try { send(); End(op, label); }
        catch { End(op, label, "fault"); throw; }
    }

    private void Snapshot(string disposition)
    {
        try
        {
            object row;
            lock (gate)
                row = new { schema = "REL755C9_API_V1", id, route, mode, apiPid = Environment.ProcessId,
                    disposition, dropped, publicationDrops = Volatile.Read(ref publicationDrops),
                    responseStarted = context.Response.HasStarted,
                    requestAborted = context.RequestAborted.IsCancellationRequested, rows = rows.ToArray() };
            publish(row);
        }
        catch { Interlocked.Increment(ref publicationDrops); }
    }

    public void Dispose()
    {
        try
        {
            abort.Unregister();
            if (wrapped is not null)
            {
                if (ReferenceEquals(context.Features.Get<IHttpResponseBodyFeature>(), wrapped))
                    context.Features.Set<IHttpResponseBodyFeature>(original);
                else Mark("body-feature-replaced");
            }
            Mark("pipeline-exit");
            Snapshot("pipeline");
        }
        catch { /* Evidence loss must never replace the request outcome. */ }
    }

    private async Task Measure(string label, Func<Task> call, long? bytes = null)
    {
        long op = Begin(label, bytes);
        try { await call().ConfigureAwait(false); End(op, label); }
        catch { End(op, label, "fault"); throw; }
    }

    private async ValueTask<FlushResult> MeasureFlush(string label, Func<ValueTask<FlushResult>> call, long? bytes = null)
    {
        long op = Begin(label, bytes);
        try
        {
            var result = await call().ConfigureAwait(false);
            End(op, label, result.IsCanceled ? "cancelled" : result.IsCompleted ? "completed" : "returned");
            return result;
        }
        catch { End(op, label, "fault"); throw; }
    }

    private sealed class BodyFeature(IHttpResponseBodyFeature inner, Rel755c9ResponseTrace trace) : IHttpResponseBodyFeature
    {
        private Stream? stream;
        private PipeWriter? writer;
        public Stream Stream => stream ??= new BodyStream(inner.Stream, trace);
        public PipeWriter Writer => writer ??= new BodyWriter(inner.Writer, trace);
        public void DisableBuffering() => inner.DisableBuffering();
        public Task StartAsync(CancellationToken cancellationToken = default) =>
            trace.Measure("body-start", () => inner.StartAsync(cancellationToken));
        public Task CompleteAsync() => trace.Measure("body-complete", inner.CompleteAsync);
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) =>
            trace.Measure("body-send-file", () => inner.SendFileAsync(path, offset, count, cancellationToken), count);
    }

    private sealed class BodyWriter(PipeWriter inner, Rel755c9ResponseTrace trace) : PipeWriter
    {
        public override void Advance(int bytes)
        {
            long op = trace.Begin("pipe-advance", bytes);
            try { inner.Advance(bytes); trace.End(op, "pipe-advance"); }
            catch { trace.End(op, "pipe-advance", "fault"); throw; }
        }
        public override Memory<byte> GetMemory(int sizeHint = 0) => inner.GetMemory(sizeHint);
        public override Span<byte> GetSpan(int sizeHint = 0) => inner.GetSpan(sizeHint);
        public override void CancelPendingFlush() => inner.CancelPendingFlush();
        public override bool CanGetUnflushedBytes => inner.CanGetUnflushedBytes;
        public override long UnflushedBytes => inner.UnflushedBytes;
        public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default) =>
            trace.MeasureFlush("pipe-flush", () => inner.FlushAsync(cancellationToken));
        public override ValueTask<FlushResult> WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default) =>
            trace.MeasureFlush("pipe-write", () => inner.WriteAsync(source, cancellationToken), source.Length);
        public override void Complete(Exception? exception = null)
        {
            long op = trace.Begin("pipe-complete");
            try { inner.Complete(exception); trace.End(op, "pipe-complete"); }
            catch { trace.End(op, "pipe-complete", "fault"); throw; }
        }
        public override async ValueTask CompleteAsync(Exception? exception = null)
        {
            long op = trace.Begin("pipe-complete");
            try { await inner.CompleteAsync(exception).ConfigureAwait(false); trace.End(op, "pipe-complete"); }
            catch { trace.End(op, "pipe-complete", "fault"); throw; }
        }
    }

    private sealed class BodyStream(Stream inner, Rel755c9ResponseTrace trace) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanTimeout => inner.CanTimeout;
        public override int ReadTimeout { get => inner.ReadTimeout; set => inner.ReadTimeout = value; }
        public override int WriteTimeout { get => inner.WriteTimeout; set => inner.WriteTimeout = value; }
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override void Flush()
        {
            long op = trace.Begin("stream-flush");
            try { inner.Flush(); trace.End(op, "stream-flush"); }
            catch { trace.End(op, "stream-flush", "fault"); throw; }
        }
        public override Task FlushAsync(CancellationToken cancellationToken) =>
            trace.Measure("stream-flush", () => inner.FlushAsync(cancellationToken));
        public override void Write(byte[] buffer, int offset, int count)
        {
            long op = trace.Begin("stream-write", count);
            try { inner.Write(buffer, offset, count); trace.End(op, "stream-write"); }
            catch { trace.End(op, "stream-write", "fault"); throw; }
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            long op = trace.Begin("stream-write", buffer.Length);
            try { inner.Write(buffer); trace.End(op, "stream-write"); }
            catch { trace.End(op, "stream-write", "fault"); throw; }
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            trace.Measure("stream-write", () => inner.WriteAsync(buffer, offset, count, cancellationToken), count);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            long op = trace.Begin("stream-write", buffer.Length);
            try { await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false); trace.End(op, "stream-write"); }
            catch { trace.End(op, "stream-write", "fault"); throw; }
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
