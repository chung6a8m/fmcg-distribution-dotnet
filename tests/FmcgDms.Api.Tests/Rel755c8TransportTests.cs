using System.Net;
using FmcgDms.Demo;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class Rel755c8TransportTests
{
    [Fact]
    public void HandlerKeepsOriginalProxySettingAndDefaultFilterOff()
    {
        using var baseline = Rel755c8Transport.CreateHandler(false);
        using var instrumented = Rel755c8Transport.CreateHandler(true);
        Assert.False(baseline.UseProxy);
        Assert.False(instrumented.UseProxy);
        Assert.Null(baseline.PlaintextStreamFilter);
        Assert.NotNull(instrumented.PlaintextStreamFilter);
        Assert.Equal(baseline.ConnectTimeout, instrumented.ConnectTimeout);
        Assert.Equal(baseline.MaxConnectionsPerServer, instrumented.MaxConnectionsPerServer);
    }

    [Fact]
    public async Task WrappedStreamPreservesBytesAndEof()
    {
        using var inner = new MemoryStream();
        await using var stream = new Rel755c8Transport.ObservedStream(inner);
        var testToken = TestContext.Current.CancellationToken;
        await stream.WriteAsync(new byte[] { 4, 5, 6 }.AsMemory(), testToken);
        stream.Position = 0;
        var bytes = new byte[3];
        Assert.Equal(3, await stream.ReadAsync(bytes.AsMemory(), testToken));
        Assert.Equal(new byte[] { 4, 5, 6 }, bytes);
        Assert.Equal(0, await stream.ReadAsync(bytes.AsMemory(), testToken));
    }

    [Fact]
    public async Task WrappedStreamPreservesCancellation()
    {
        await using var stream = new Rel755c8Transport.ObservedStream(new MemoryStream(new byte[] { 4 }));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { Assert.Equal(1, await stream.ReadAsync(new byte[1].AsMemory(), caller.Token)); });
    }
}
