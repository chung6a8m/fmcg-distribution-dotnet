using FmcgDms.Demo;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class OwnerPreparationFinalizationTests
{
    [Fact]
    public async Task Success_runs_all_phases_and_exports_complete()
    {
        var calls = new List<string>();
        await OwnerPreparationFinalization.Run(null,
            () => Record("Stop"), () => Record("Remove"),
            clean => Record(clean ? "complete" : "incomplete"),
            (phase, _) => calls.Add("secondary:" + phase));
        Assert.Equal(new[] { "Stop", "Remove", "complete" }, calls);

        Task Record(string phase) { calls.Add(phase); return Task.CompletedTask; }
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    public async Task First_phase_failure_survives_and_all_phases_are_attempted(
        bool failStop, bool failRemove, bool failExport)
    {
        var calls = new List<string>();
        var stop = new InvalidOperationException("stop");
        var remove = new InvalidOperationException("remove");
        var export = new InvalidOperationException("export");
        var first = failStop ? stop : failRemove ? remove : export;
        var observed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            OwnerPreparationFinalization.Run(null,
                () => Record("Stop", failStop ? stop : null),
                () => Record("Remove", failRemove ? remove : null),
                clean => Record(clean ? "complete" : "incomplete", failExport ? export : null),
                (_, _) => { }));
        Assert.Same(first, observed);
        Assert.Equal(new[] { "Stop", "Remove", failStop || failRemove ? "incomplete" : "complete" }, calls);

        Task Record(string phase, Exception? failure)
        {
            calls.Add(phase);
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }
    }

    [Fact]
    public async Task Journey_failure_is_not_replaced_by_cleanup_export_or_logging_faults()
    {
        var original = new InvalidOperationException("journey");
        var calls = new List<string>();
        var secondary = new List<string>();
        var observed = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            try { throw original; }
            finally
            {
                await OwnerPreparationFinalization.Run(original,
                    () => Fail("Stop"), () => Fail("Remove"),
                    clean => Fail(clean ? "complete" : "incomplete"),
                    (phase, type) =>
                    {
                        secondary.Add(phase + ":" + type);
                        throw new IOException("logging");
                    });
            }
        });
        Assert.Same(original, observed);
        Assert.Equal(new[] { "Stop", "Remove", "incomplete" }, calls);
        Assert.Equal(new[] { "Stop:IOException", "Remove:IOException", "export:IOException" }, secondary);

        Task Fail(string phase) { calls.Add(phase); return Task.FromException(new IOException(phase)); }
    }
}
