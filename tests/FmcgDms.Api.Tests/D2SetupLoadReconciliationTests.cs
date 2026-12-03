using FmcgDms.Demo;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class D2SetupLoadReconciliationTests
{
    [Fact]
    public void Exact_committed_load_requires_complete_bound_effects_and_balance_deltas()
    {
        Guid trip = Guid.NewGuid(), sku = Guid.NewGuid(), main = Guid.NewGuid(), truck = Guid.NewGuid();
        Guid right = Guid.NewGuid(), source = Guid.NewGuid(), line = Guid.NewGuid(), manifest = Guid.NewGuid(), sourceLine = Guid.NewGuid();
        const string number = "C2-TEST";
        D2LoadSubmitted[] submitted = [new(right, 2)];
        var before = new D2LoadSnapshot([], [], [], [], [], [new(main, sku, 10, 100), new(truck, sku, 0, 0)]);
        var after = new D2LoadSnapshot(
            [new(Guid.NewGuid(), "APPLIED", "MANIFEST_LOADED", null, DateTime.UtcNow, source, "MANIFEST_LOAD", number, trip)],
            [new(manifest, line, 1, right, sku, "B", 2, 2, 20, source, sourceLine, "LOADED", main, truck)],
            [new(sourceLine, 1, sku, 2, 20)],
            [new(sourceLine, Guid.NewGuid(), "PHYSICAL-OUT", "PHYSICAL_STOCK", sku, main, -2, -20),
             new(sourceLine, Guid.NewGuid(), "PHYSICAL-IN", "PHYSICAL_STOCK", sku, truck, 2, 20)],
            [new(Guid.NewGuid(), line, sourceLine, 2, 20)],
            [new(main, sku, 8, 80), new(truck, sku, 2, 20)]);
        string Verify(D2LoadSnapshot? b, D2LoadSnapshot? a) =>
            D2SetupLoadReconciliation.Verify(b, a, trip, sku, main, truck, number, submitted).State;
        Assert.Equal("COMMITTED_APPLIED_EXACT", Verify(before, after));
        Assert.Equal("UNKNOWN_SQL_UNAVAILABLE", Verify(null, after));
        Assert.Equal("NO_COMMITTED_COMMAND_AT_OBSERVATION_UNKNOWN", Verify(before, before));
        var rejected = before with { Commands = [after.Commands[0] with { Status = "REJECTED", SourceId = null,
            SourceKind = null, SourceNumber = null, TripId = null }] };
        Assert.Equal("COMMITTED_REJECTION_EXACT", Verify(before, rejected));
        foreach (var corrupt in new[] {
            after with { Movements = [] },
            after with { Movements = [after.Movements[0], after.Movements[0]] },
            after with { Movements = [after.Movements[0] with { LoadSourceLineId = Guid.NewGuid() }] },
            after with { Movements = [after.Movements[0] with { CostAmount = 21 }] },
            after with { Effects = [after.Effects[0]] },
            after with { Effects = [after.Effects[0], after.Effects[0]] },
            after with { Effects = [after.Effects[0], after.Effects[1] with { StockLocationId = main }] },
            after with { Effects = [after.Effects[0], after.Effects[1] with { LedgerKind = "AR" }] },
            after with { SourceLines = [after.SourceLines[0] with { Amount = 19 }] },
            after with { Balances = [after.Balances[0], after.Balances[1] with { OnHandBaseQuantity = 3 }] },
            after with { Manifests = [after.Manifests[0] with { LoadBusinessSourceId = Guid.NewGuid() }] },
            rejected with { Effects = after.Effects }
        })
            Assert.Equal("INCONSISTENT_OR_UNRESOLVED", Verify(before, corrupt));
    }
}
