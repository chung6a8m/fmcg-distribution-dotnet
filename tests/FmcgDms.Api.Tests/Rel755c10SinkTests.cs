using System.Collections.Concurrent;
using System.Text.Json;
using FmcgDms.Api.Persistence;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class Rel755c10SinkTests
{
    [Theory]
    [InlineData("sync")]
    [InlineData("queued")]
    public async Task ControlledBlockedSinkSeparatesCallerAdmissionFromSinkCompletion(string mode)
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var originals = new ConcurrentQueue<string>();
        var metadata = new ConcurrentQueue<string>();
        var publisher = new Rel755c10SinkPublisher(mode);
        string id = Guid.NewGuid().ToString("N");
        const string original = "D2_PEER_HTTP private-test-line";
        void Sink(string line)
        {
            if (line == original)
            {
                started.TrySetResult(true);
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                originals.Enqueue(line);
            }
            else metadata.Enqueue(line);
        }
        var call = Task.Run(() => publisher.Dispatch(Sink, original, id, "C1_SESSION", "D2_PEER_HTTP", "start", 1), ct);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            if (mode == "queued") await call.WaitAsync(TimeSpan.FromSeconds(5), ct);
            else Assert.False(call.IsCompleted);
            Assert.Empty(originals);
        }
        finally { release.Set(); }
        await call.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(publisher.CompleteForTest(TimeSpan.FromSeconds(5)));
        Assert.Equal(original, Assert.Single(originals));
        string json = Assert.Single(metadata);
        Assert.DoesNotContain("private-test-line", json);
        using var doc = JsonDocument.Parse(json["REL755C10_SINK ".Length..]);
        Assert.Equal(id, doc.RootElement.GetProperty("id").GetString());
        Assert.Equal(mode, doc.RootElement.GetProperty("delivery").GetString());
        Assert.False(doc.RootElement.GetProperty("fault").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("metadataFallback").GetBoolean());
    }

    [Fact]
    public async Task FullQueueFallsBackOnceAndMarksContrastInvalid()
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var lines = new ConcurrentQueue<string>();
        var publisher = new Rel755c10SinkPublisher("queued", capacity: 1);
        string id = Guid.NewGuid().ToString("N");
        void Sink(string line)
        {
            if (line == "first")
            {
                started.TrySetResult(true);
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
            }
            lines.Enqueue(line);
        }
        void Send(string line) => publisher.Dispatch(Sink, line, id, "C1_SESSION", "D2_PEER_HTTP", "start", 0);
        try
        {
            Send("first");
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Send("second");
            Send("third");
            Assert.Contains("third", lines);
        }
        finally { release.Set(); }
        Assert.True(publisher.CompleteForTest(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, lines.Count(x => x == "first"));
        Assert.Equal(1, lines.Count(x => x == "second"));
        Assert.Equal(1, lines.Count(x => x == "third"));
        Assert.Equal(3, lines.Count(x => x.StartsWith("REL755C10_SINK ", StringComparison.Ordinal)));
        Assert.Contains(lines, x => x.Contains("\"delivery\":\"overflow-inline\"", StringComparison.Ordinal));
    }
}
