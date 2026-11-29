using FmcgDms.Api.Persistence;
using FmcgDms.Demo;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class Rel755c5DiagnosticTests
{
    [Theory]
    [InlineData("lightweight", 0, false)]
    [InlineData("delay-only", 12000, false)]
    [InlineData("observer", 12000, true)]
    public void ArmPlanIsFixed(string arm, int delay, bool observer)
    {
        Assert.Equal(arm, Rel755c5Experiment.ParseArm(arm));
        Assert.Null(Rel755c5Experiment.ParseArm("unknown"));
        Assert.Equal(delay, Rel755c5Experiment.PreparationMs(arm));
        Assert.Equal(observer, Rel755c5Experiment.HasObservers(arm));
    }

    [Theory]
    [InlineData("D2-12-A", true)]
    [InlineData("D2-13-B", true)]
    [InlineData("pre-upgrade-A", true)]
    [InlineData("pre-browser-D2-17-B", true)]
    [InlineData("D2-14-A", false)]
    [InlineData("../D2-12-A", false)]
    public void ControlledScopesAreFixed(string scope, bool expected)
    {
        Assert.Equal(expected, Rel755c5Experiment.IsControlledScope(scope));
        if (expected) Assert.True(DevSqlObserverProtocol.IsScope("app02d2", scope));
        Assert.False(DevSqlObserverProtocol.IsScope("app02c4", scope));
    }

    [Fact]
    public void D2TraceRequiresSeparateOptInAndDoesNotLeakExceptionText()
    {
        string id = Guid.NewGuid().ToString("N");
        var logs = new List<string>();
        Assert.Null(Rel755c4SqlTrace.Begin(id, "D2_POST", true, logs.Add));
        Assert.Null(Rel755c4SqlTrace.Begin(id, "D2_POST", false, logs.Add, includeD2: true));
        using (Rel755c4SqlTrace.Begin(id, "D2_POST", true, logs.Add, includeD2: true))
        {
            Rel755c4SqlTrace.Mark("customer-sku-check-start");
            Rel755c4SqlTrace.Fault(new InvalidOperationException("private message"));
        }
        Assert.Equal(2, logs.Count);
        Assert.All(logs, line => { Assert.Contains(id, line); Assert.DoesNotContain("private message", line); });
    }
}
