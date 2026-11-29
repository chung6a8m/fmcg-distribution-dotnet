using System.Text.Json;
using FmcgDms.Api.Persistence;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class Rel755c6TraceTests
{
    [Fact]
    public void RequiresOptInAndKnownRouteAndCanonicalId()
    {
        var id = Guid.NewGuid().ToString("N");
        Assert.Null(Rel755c6Trace.Begin(id, "C1_SESSION", false, _ => { }));
        Assert.Null(Rel755c6Trace.Begin(id, "C2_CONFIRM", true, _ => { }));
        Assert.Null(Rel755c6Trace.Begin(id.ToUpperInvariant(), "D2_POST", true, _ => { }));
    }
    [Fact]
    public async Task BufferRetainsOrderAndWrapsOriginalResultOnce()
    {
        var lines = new List<string>();
        var id = Guid.NewGuid().ToString("N");
        var result = new CountingResult();
        Assert.Same(result, Rel755c6Trace.WrapResult(result));
        using (Rel755c6Trace.Begin(id, "C1_SESSION", true, lines.Add))
        {
            Rel755c6Trace.Mark("commit-complete");
            Rel755c6Trace.Mark("endpoint-service-return");
            await Rel755c6Trace.WrapResult(result).ExecuteAsync(new DefaultHttpContext());
            Assert.Empty(lines);
        }
        Assert.Equal(1, result.Count);
        using var doc = JsonDocument.Parse(Assert.Single(lines)["REL755C6_TRACE ".Length..]);
        Assert.Equal(id, doc.RootElement.GetProperty("id").GetString());
        Assert.Equal(new[] { "request-start", "commit-complete", "endpoint-service-return",
            "result-execute-start", "result-execute-complete" },
            doc.RootElement.GetProperty("rows").EnumerateArray().Select(x => x.GetProperty("stage").GetString()).ToArray());
        Rel755c6Trace.Mark("outside");
        Assert.Single(lines);
    }
    [Fact]
    public void BoundedAndRedacted()
    {
        var lines = new List<string>();
        using (Rel755c6Trace.Begin(Guid.NewGuid().ToString("N"), "D2_POST", true, lines.Add))
        {
            Rel755c6Trace.Fault(new InvalidOperationException("SECRET"));
            for (int i=0; i<100; i++) Rel755c6Trace.Mark("commit-start");
        }
        string line = Assert.Single(lines);
        Assert.DoesNotContain("SECRET", line);
        using var doc = JsonDocument.Parse(line["REL755C6_TRACE ".Length..]);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(80, doc.RootElement.GetProperty("rows").GetArrayLength());
    }
    private sealed class CountingResult : IResult
    {
        public int Count { get; private set; }
        public Task ExecuteAsync(HttpContext context) { Count++; return Task.CompletedTask; }
    }
}
