using System.Text.Json;
using FmcgDms.Api.Persistence;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class Rel755c8SqlTraceTests
{
    [Fact]
    public void RequiresOptInAndKnownRouteAndCanonicalId()
    {
        var id = Guid.NewGuid().ToString("N");
        Assert.Null(Rel755c8SqlTrace.Begin(id, "C1_SESSION", false, _ => { }));
        Assert.Null(Rel755c8SqlTrace.Begin(id, "D1_LOAD", true, _ => { }));
        using var c2 = Rel755c8SqlTrace.Begin(id, "C2_CONFIRM", true, _ => { });
        Assert.NotNull(c2);
        Assert.Null(Rel755c8SqlTrace.Begin(id.ToUpperInvariant(), "D2_POST", true, _ => { }));
    }
    [Fact]
    public async Task BufferRetainsOrderAndWrapsOriginalResultOnce()
    {
        var lines = new List<string>();
        var id = Guid.NewGuid().ToString("N");
        var result = new CountingResult();
        Assert.Same(result, Rel755c8SqlTrace.WrapResult(result));
        using (Rel755c8SqlTrace.Begin(id, "C1_SESSION", true, lines.Add))
        {
            Rel755c8SqlTrace.Mark("commit-complete");
            Rel755c8SqlTrace.Mark("endpoint-service-return");
            await Rel755c8SqlTrace.WrapResult(result).ExecuteAsync(new DefaultHttpContext());
            Assert.Empty(lines);
        }
        Assert.Equal(1, result.Count);
        using var doc = JsonDocument.Parse(Assert.Single(lines)["REL755C8_SQL_TRACE ".Length..]);
        Assert.Equal(id, doc.RootElement.GetProperty("id").GetString());
        Assert.Equal(new[] { "request-start", "commit-complete", "endpoint-service-return",
            "result-execute-start", "result-execute-complete" },
            doc.RootElement.GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("stage").GetString()).ToArray());
        Rel755c8SqlTrace.Mark("outside");
        Assert.Single(lines);
    }
    [Fact]
    public void BoundedAndRedacted()
    {
        var lines = new List<string>();
        using (Rel755c8SqlTrace.Begin(Guid.NewGuid().ToString("N"), "D2_POST", true, lines.Add))
        {
            Rel755c8SqlTrace.Fault(new InvalidOperationException("SECRET"));
            for (int i=0; i<100; i++) Rel755c8SqlTrace.Mark("commit-start");
        }
        string line = Assert.Single(lines);
        Assert.DoesNotContain("SECRET", line);
        using var doc = JsonDocument.Parse(line["REL755C8_SQL_TRACE ".Length..]);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(80, doc.RootElement.GetProperty("rows").GetArrayLength());
    }
    [Fact]
    public void AbortedRequestRetainsLastPhaseWithoutSqlObserver()
    {
        var lines = new List<string>();
        var id = Guid.NewGuid().ToString("N");
        using var caller = new CancellationTokenSource();
        using (var trace = Rel755c8SqlTrace.Begin(id, "C2_CONFIRM", true, lines.Add)!)
        {
            using var reg = trace.RegisterAbort(caller.Token);
            Rel755c8SqlTrace.Mark("command-apply-start");
            caller.Cancel();
            using var doc = JsonDocument.Parse(Assert.Single(lines)["REL755C8_SQL_ABORT ".Length..]);
            Assert.Equal(id, doc.RootElement.GetProperty("id").GetString());
            Assert.Equal("command-apply-start", doc.RootElement.GetProperty("last").GetProperty("stage").GetString());
        }
        Assert.Equal(2, lines.Count);
    }

    private sealed class CountingResult : IResult
    {
        public int Count { get; private set; }
        public Task ExecuteAsync(HttpContext context) { Count++; return Task.CompletedTask; }
    }
}
