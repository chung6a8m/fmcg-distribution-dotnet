using System.Text.Json;
using FmcgDms.Api.Persistence;
using FmcgDms.Demo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class Rel755c9ResponseTests
{
    [Fact]
    public async Task ExistingBodyWritesAndFlushesAreDelegatedOnceAndFeatureRestored()
    {
        var ct = TestContext.Current.CancellationToken;
        var context = new DefaultHttpContext();
        using var body = new CountingStream();
        context.Response.Body = body;
        var original = context.Features.Get<IHttpResponseBodyFeature>();
        var snapshots = new List<object>();
        var logs = new List<string>();
        using (var trace = new Rel755c9ResponseTrace(context, Guid.NewGuid().ToString("N"),
            "C1_SESSION", "inline", logs.Add, snapshots.Add))
        {
            Assert.NotSame(original, context.Features.Get<IHttpResponseBodyFeature>());
            await context.Response.Body.WriteAsync(new byte[] { 4, 5, 6 }.AsMemory(), ct);
            await context.Response.Body.FlushAsync(ct);
            trace.Write("D2_PEER_HTTP private-test-data");
            Assert.Equal(1, body.Writes);
            Assert.Equal(1, body.Flushes);
        }
        Assert.Same(original, context.Features.Get<IHttpResponseBodyFeature>());
        Assert.Equal(new byte[] { 4, 5, 6 }, body.ToArray());
        Assert.Single(logs);
        string json = JsonSerializer.Serialize(Assert.Single(snapshots));
        Assert.DoesNotContain("private-test-data", json);
        Assert.Contains("stream-write", json);
        Assert.Contains("stream-flush", json);
        Assert.Contains("api-log", json);
        Assert.Contains("pipeline-exit", json);
    }

    [Fact]
    public async Task ExistingPipeWriterAndCancellationRemainOriginalOperations()
    {
        var ct = TestContext.Current.CancellationToken;
        var context = new DefaultHttpContext();
        using var body = new MemoryStream();
        context.Response.Body = body;
        var snapshots = new List<object>();
        using (var trace = new Rel755c9ResponseTrace(context, Guid.NewGuid().ToString("N"),
            "C1_SESSION", "buffered", _ => { }, snapshots.Add))
        {
            var writer = context.Response.BodyWriter;
            var result = await writer.WriteAsync(new byte[] { 8, 9 }.AsMemory(), ct);
            Assert.False(result.IsCanceled);
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await context.Response.Body.WriteAsync(new byte[] { 7 }.AsMemory(), caller.Token));
        }
        Assert.Equal(new byte[] { 8, 9 }, body.ToArray());
        string json = JsonSerializer.Serialize(Assert.Single(snapshots));
        Assert.Contains("pipe-write", json);
        Assert.Contains("fault", json);
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("buffered")]
    public void RelayPreservesOriginalLinesAndBoundedCorrelationReceipts(string mode)
    {
        string dir = Path.Combine(Path.GetTempPath(), "rel755c9-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var raw = new List<string>();
            var relay = new Rel755c9StdoutRelay(dir, new string('a', 40), "api", mode, 42, raw.Add);
            string id = Guid.NewGuid().ToString("N");
            string line = "D2_PEER_HTTP " + JsonSerializer.Serialize(new { id, route = "C1_SESSION", phase = "start" });
            relay.Receive("unrelated original line");
            relay.Receive(line);
            relay.Finish();
            Assert.Equal(new[] { "unrelated original line", line }, raw);
            using var receipt = JsonDocument.Parse(File.ReadAllText(Assert.Single(Directory.GetFiles(dir, "*-capture.json"))));
            Assert.True(receipt.RootElement.GetProperty("drained").GetBoolean());
            Assert.Equal(1, receipt.RootElement.GetProperty("relayCount").GetInt32());
            Assert.Equal(0, receipt.RootElement.GetProperty("witnessCount").GetInt32());
            string timing = Assert.Single(File.ReadAllLines(Assert.Single(Directory.GetFiles(dir, "*-relay.ndjson"))));
            Assert.Contains(id, timing);
            Assert.DoesNotContain("unrelated original line", timing);
            Assert.Equal(0L, new FileInfo(Assert.Single(Directory.GetFiles(dir, "*-witness.ndjson"))).Length);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private sealed class CountingStream : MemoryStream
    {
        public int Writes { get; private set; }
        public int Flushes { get; private set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { Writes++; return base.WriteAsync(buffer, cancellationToken); }
        public override Task FlushAsync(CancellationToken cancellationToken)
        { Flushes++; return base.FlushAsync(cancellationToken); }
    }
}
