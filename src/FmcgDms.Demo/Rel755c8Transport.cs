using System.Net;

namespace FmcgDms.Demo;

// Preserve original handler settings and cancellation. Only the transport arm
// wraps already-connected HTTP/1.x loopback plaintext. No bytes or addresses retained.
internal static class Rel755c8Transport
{
    private static long nextStream;
    internal static SocketsHttpHandler CreateHandler(bool enabled)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        if (enabled)
            handler.PlaintextStreamFilter = (context, _) => ValueTask.FromResult(
                context.InitialRequestMessage.RequestUri?.IsLoopback == true &&
                context.NegotiatedHttpVersion.Major == 1
                    ? (Stream)new ObservedStream(context.PlaintextStream) : context.PlaintextStream);
        return handler;
    }

    internal sealed class ObservedStream(Stream inner) : Stream
    {
        private readonly long streamId = Interlocked.Increment(ref nextStream);
        private long operation;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanTimeout => inner.CanTimeout;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override int ReadTimeout { get => inner.ReadTimeout; set => inner.ReadTimeout = value; }
        public override int WriteTimeout { get => inner.WriteTimeout; set => inner.WriteTimeout = value; }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);

        private (Rel755c7ClientTrace? Trace, long Op) BeginRead()
        {
            var trace = Rel755c7ClientTrace.Active;
            long op = Interlocked.Increment(ref operation);
            if (trace is null) Rel755c7ClientTrace.UnboundStream();
            trace?.TransportMark("stream-read-start", streamId: streamId, operation: op);
            return (trace, op);
        }
        private void ReadMark(Rel755c7ClientTrace? trace, long op, string phase, int? bytes = null, bool? sync = null)
            => trace?.TransportMark(phase, streamId: streamId, operation: op, bytes: bytes, synchronous: sync);
        private void WriteMark()
        {
            var trace = Rel755c7ClientTrace.Active;
            if (trace is null) Rel755c7ClientTrace.UnboundStream();
            trace?.TransportMark("stream-write-start", streamId: streamId);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var (trace, op) = BeginRead();
            try
            {
                int n = inner.Read(buffer, offset, count);
                ReadMark(trace, op, "stream-read-complete", n, true);
                return n;
            }
            catch { ReadMark(trace, op, "stream-read-fault"); throw; }
        }
        public override int Read(Span<byte> buffer)
        {
            var (trace, op) = BeginRead();
            try
            {
                int n = inner.Read(buffer);
                ReadMark(trace, op, "stream-read-complete", n, true);
                return n;
            }
            catch { ReadMark(trace, op, "stream-read-fault"); throw; }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var (trace, op) = BeginRead();
            try
            {
                var pending = inner.ReadAsync(buffer, ct);
                ReadMark(trace, op, "stream-read-issued", sync: pending.IsCompleted);
                int n = await pending.ConfigureAwait(false);
                ReadMark(trace, op, "stream-read-complete", n);
                return n;
            }
            catch { ReadMark(trace, op, "stream-read-fault"); throw; }
        }
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            var (trace, op) = BeginRead();
            try
            {
                var pending = inner.ReadAsync(buffer, offset, count, ct);
                ReadMark(trace, op, "stream-read-issued", sync: pending.IsCompleted);
                int n = await pending.ConfigureAwait(false);
                ReadMark(trace, op, "stream-read-complete", n);
                return n;
            }
            catch { ReadMark(trace, op, "stream-read-fault"); throw; }
        }
        public override void Write(byte[] buffer, int offset, int count)
        { WriteMark(); inner.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer)
        { WriteMark(); inner.Write(buffer); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        { WriteMark(); return inner.WriteAsync(buffer, offset, count, ct); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        { WriteMark(); return inner.WriteAsync(buffer, ct); }
        protected override void Dispose(bool disposing)
        { if (disposing) inner.Dispose(); base.Dispose(disposing); }
        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
