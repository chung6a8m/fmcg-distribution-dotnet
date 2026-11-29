using System.Text.Json;
using FmcgDms.Api.Persistence;
using FmcgDms.Demo;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class Rel755c4DiagnosticTests
{
    [Theory]
    [InlineData("pre-upgrade-A", true)]
    [InlineData("pre-upgrade-B", true)]
    [InlineData("pre-browser-D2-02-A", true)]
    [InlineData("pre-browser-D2-17-B", true)]
    [InlineData("pre-browser-D2-09-A", false)]
    [InlineData("../pre-browser-D2-02-A", false)]
    [InlineData("pre-upgrade-tenant-a", false)]
    public void EarlyScopesAreFixed(string scope, bool expected)
    {
        Assert.Equal(expected, DevSqlObserverProtocol.IsEarlyD2Scope(scope));
        Assert.Equal(expected, DevSqlObserverProtocol.IsScope("app02d2", scope));
        Assert.False(DevSqlObserverProtocol.IsScope("app02c4", scope));
    }

    [Fact]
    public void PhaseRecordsAreOptInScopedAndRedacted()
    {
        var logs = new List<string>();
        string id = Guid.NewGuid().ToString("N");
        using (Rel755c4SqlTrace.Begin(id, "C1_SESSION", false, logs.Add))
            Rel755c4SqlTrace.Mark("connection-open-start");
        using (Rel755c4SqlTrace.Begin(id, "D2_POST", true, logs.Add))
            Rel755c4SqlTrace.Mark("connection-open-start");
        Assert.Empty(logs);
        using (Rel755c4SqlTrace.Begin(id, "C2_CONFIRM", true, logs.Add))
        {
            Rel755c4SqlTrace.Mark("connection-open-start");
            Rel755c4SqlTrace.Fault(new InvalidOperationException("SECRET"));
            Rel755c4SqlTrace.Fault(new Exception("SECOND"));
        }
        Rel755c4SqlTrace.Mark("outside-request");
        Assert.Equal(2, logs.Count);
        foreach (string log in logs)
        {
            using var doc = JsonDocument.Parse(log["REL755C4_SQL ".Length..]);
            Assert.Equal(id, doc.RootElement.GetProperty("id").GetString());
            Assert.Equal("C2_CONFIRM", doc.RootElement.GetProperty("route").GetString());
            Assert.DoesNotContain("SECRET", log);
            Assert.DoesNotContain("SECOND", log);
        }
    }
}
