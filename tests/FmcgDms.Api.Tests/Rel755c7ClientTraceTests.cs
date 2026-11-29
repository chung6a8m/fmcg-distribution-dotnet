using System.Diagnostics;
using System.Net;
using System.Text.Json;
using FmcgDms.Demo;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class Rel755c7ClientTraceTests
{
    private sealed class Handler : HttpMessageHandler
    {
        internal int Calls;
        internal CancellationToken Token;
        internal bool FailTransport;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Token = ct;
            ct.ThrowIfCancellationRequested();
            if (FailTransport) return Task.FromException<HttpResponseMessage>(new HttpRequestException("controlled transport failure"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("synthetic-response") });
        }
    }

    [Fact]
    public async Task OriginalSendOnceAndDefaultBodyBuffering()
    {
        using var handler = new Handler();
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
        using var caller = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/private");
        var trace = new Rel755c7ClientTrace(Stopwatch.GetTimestamp());
        using var response = await trace.Send(client, request, caller.Token);
        Assert.Equal("synthetic-response", await response.Content.ReadAsStringAsync(caller.Token));
        Assert.Equal(1, handler.Calls);
        Assert.True(handler.Token.CanBeCanceled);
        Assert.Equal(TimeSpan.FromSeconds(3), client.Timeout);
        var json = JsonSerializer.Serialize(trace.Snapshot());
        Assert.Contains("send-enter", json);
        Assert.Contains("send-complete", json);
        Assert.DoesNotContain("private", json);
        Assert.DoesNotContain("synthetic-response", json);
    }

    [Fact]
    public async Task DroppedAckSendFaultPreservesOriginalExceptionAndSingleSend()
    {
        using var handler = new Handler { FailTransport = true };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
        using var caller = new CancellationTokenSource();
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost/drop-ack");
        var trace = new Rel755c7ClientTrace(Stopwatch.GetTimestamp());
        await Assert.ThrowsAsync<HttpRequestException>(() => trace.Send(client, request, caller.Token));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(TimeSpan.FromSeconds(3), client.Timeout);
        var json = JsonSerializer.Serialize(trace.Snapshot());
        Assert.Contains("send-enter", json);
        Assert.Contains("send-task-return", json);
        Assert.Contains("send-fault", json);
        Assert.DoesNotContain("send-complete", json);
    }

    [Fact]
    public void BoundedTraceReportsOverflow()
    {
        var trace = new Rel755c7ClientTrace(Stopwatch.GetTimestamp());
        for (int i = 0; i < 150; i++) trace.Mark("test");
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(trace.Snapshot()));
        Assert.Equal(128, document.RootElement.GetProperty("rows").GetArrayLength());
        Assert.Equal(22, document.RootElement.GetProperty("dropped").GetInt32());
    }

    [Fact]
    public async Task CallerCancellationStillPropagates()
    {
        using var handler = new Handler();
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://localhost/private");
        var trace = new Rel755c7ClientTrace(Stopwatch.GetTimestamp());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => trace.Send(client, request, caller.Token));
        Assert.Contains("send-fault", JsonSerializer.Serialize(trace.Snapshot()));
    }
}
