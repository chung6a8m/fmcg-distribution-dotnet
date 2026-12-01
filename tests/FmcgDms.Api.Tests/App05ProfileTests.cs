using FmcgDms.Api.Persistence;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class App05ProfileTests
{
    [Fact]
    public void Close_readiness_adds_one_forward_step_after_finance()
    {
        var predecessor = App03A1Profile.MigrationSteps(true, true, true).ToArray();
        var readiness = App03A1Profile.MigrationSteps(true, true, true, closeReadiness: true).ToArray();

        Assert.Equal(predecessor[..^4], readiness[..^5]);
        Assert.Equal((App03A1Profile.CloseReadinessName, 202611250001L), readiness[^5]);
        Assert.Equal((App03GoodsReceiptSchema.Profile, App03GoodsReceiptSchema.Version), predecessor[^4]);
        Assert.Equal(predecessor[^4..], readiness[^4..]);
        Assert.Equal((App03ReceiptReadinessSchema.Profile, App03ReceiptReadinessSchema.Version), predecessor[^3]);
    }

    [Fact]
    public void Close_readiness_requires_its_exact_history_and_preserves_finance_schema_contract()
    {
        var finance = App03A1Profile.MigrationSteps(true, true, true).Select(step => step.Version).ToArray();
        var predecessor = new App03A1Profile.SchemaState(true, true, string.Join(',', finance), true, true);
        var upgraded = predecessor with { FeatureVersions = string.Join(',', finance.Append(202611250001L)) };
        var incomplete = predecessor with { FeatureVersions = string.Join(',', finance.Where(v => v != App03OwnerSchema.Version).Append(202611250001L)) };

        App03A1Profile.RequireSchema(predecessor, complete: false, field: true, settlement: true, finance: true, closeReadiness: true);
        App03A1Profile.RequireSchema(upgraded, complete: true, field: true, settlement: true, finance: true, closeReadiness: true);
        Assert.Throws<InvalidOperationException>(() => App03A1Profile.RequireSchema(
            predecessor, complete: true, field: true, settlement: true, finance: true, closeReadiness: true));
        Assert.Throws<InvalidOperationException>(() => App03A1Profile.RequireSchema(
            upgraded, complete: true, field: true, settlement: true, finance: true));
        Assert.Throws<InvalidOperationException>(() => App03A1Profile.RequireSchema(
            incomplete, complete: false, field: true, settlement: true, finance: true, closeReadiness: true));
    }

    [Fact]
    public void Receipt_sidecar_is_required_for_runtime_but_can_precede_later_profile_upgrades()
    {
        var receipt = App03GoodsReceiptSchema.Version;
        var baseSteps = App03A1Profile.MigrationSteps(false, false, false).Select(s => s.Version).ToArray();
        var finance = App03A1Profile.MigrationSteps(true, true, true).Select(s => s.Version).ToArray();
        var successor = App03A1Profile.MigrationSteps(true, true, true, true, true, true).Select(s => s.Version).ToArray();
        App03A1Profile.SchemaState State(IEnumerable<long> versions) =>
            new(true, true, string.Join(',', versions), true, true);
        void Require(App03A1Profile.SchemaState state, bool complete) =>
            App03A1Profile.RequireSchema(state, complete, field: true, settlement: true, finance: true,
                closeReadiness: true, tripClosure: true, successor: true);

        var readiness = App03ReceiptReadinessSchema.Version;
        var salesReady = App03SalesStockReadySchema.Version;
        var commercial = App03CommercialSchema.Version;
        Assert.Equal(salesReady, baseSteps[^2]);
        Assert.Equal(salesReady, finance[^2]);
        Assert.Equal(salesReady, successor[^2]);
        Assert.Equal(App03CommercialSchema.Version, baseSteps[^1]);
        Assert.Equal(App03CommercialSchema.Version, finance[^1]);
        Assert.Equal(App03CommercialSchema.Version, successor[^1]);
        Assert.Equal(receipt, baseSteps[^4]);
        Assert.Equal(receipt, finance[^4]);
        Assert.Equal(receipt, successor[^4]);
        Assert.Equal(readiness, baseSteps[^3]);
        Assert.Equal(readiness, finance[^3]);
        Assert.Equal(readiness, successor[^3]);
        Require(State(baseSteps), false);
        Require(State(finance), false);
        Require(State(finance.Where(v => v != receipt && v != readiness && v != salesReady && v != commercial)), false);
        Require(State(successor.Where(v => v != receipt && v != readiness && v != salesReady && v != commercial)), false);
        Require(State(successor.Where(v => v != readiness && v != salesReady && v != commercial)), false);
        Require(State(successor.Where(v => v != salesReady && v != commercial)), false);
        Require(State(successor.Where(v => v != commercial)), false);
        Assert.Throws<InvalidOperationException>(() => Require(State(successor.Where(v => v != commercial)), true));
        Assert.Throws<InvalidOperationException>(() => Require(State(successor.Where(v => v != salesReady)), false));
        Assert.Throws<InvalidOperationException>(() => Require(State(successor.Where(v => v != salesReady)), true));
        Assert.Throws<InvalidOperationException>(() => Require(State(successor.Where(v => v != readiness)), false));
        Assert.Throws<InvalidOperationException>(() => Require(State(successor.Where(v => v != readiness)), true));
        Assert.Throws<InvalidOperationException>(() => Require(State(successor.Where(v => v != receipt)), false));
        Require(State(successor), true);
        Assert.Throws<InvalidOperationException>(() => Require(State(successor.Where(v => v != receipt)), true));
        Assert.Throws<InvalidOperationException>(() => Require(State(baseSteps.Where(v => v != App03A1Profile.Features[0].Version)), false));
        Assert.Throws<InvalidOperationException>(() => Require(State(baseSteps.Append(202611299999L)), false));
        Assert.Throws<InvalidOperationException>(() => Require(State(successor) with { Owned = false }, true));
        Assert.Throws<InvalidOperationException>(() => Require(State(successor) with { HasFeatureTables = false }, true));
        Assert.Throws<InvalidOperationException>(() => Require(State(successor) with { HasD1D2 = false }, true));
    }

    [Fact]
    public void Trip_closure_extends_readiness_and_requires_its_own_exact_migration_history()
    {
        var readiness = App03A1Profile.MigrationSteps(true, true, true, closeReadiness: true).ToArray();
        var closure = App03A1Profile.MigrationSteps(true, true, true, closeReadiness: true, tripClosure: true).ToArray();
        Assert.Equal(readiness[..^4], closure[..^5]);
        Assert.Equal((App03A1Profile.TripClosureName, 202611250002L), closure[^5]);
        Assert.Equal((App03GoodsReceiptSchema.Profile, App03GoodsReceiptSchema.Version), readiness[^4]);
        Assert.Equal(readiness[^4..], closure[^4..]);

        var predecessor = new App03A1Profile.SchemaState(true, true, string.Join(',', readiness.Select(step => step.Version)), true, true);
        var upgraded = predecessor with { FeatureVersions = string.Join(',', closure.Select(step => step.Version)) };
        var skippedPredecessor = predecessor with
        {
            FeatureVersions = string.Join(',', readiness.Where(step => step.Version != App05FollowUpSchema.Version).Select(step => step.Version).Append(202611250002L))
        };
        App03A1Profile.RequireSchema(predecessor, complete: false, field: true, settlement: true, finance: true,
            closeReadiness: true, tripClosure: true);
        App03A1Profile.RequireSchema(upgraded, complete: true, field: true, settlement: true, finance: true,
            closeReadiness: true, tripClosure: true);
        Assert.Throws<InvalidOperationException>(() => App03A1Profile.RequireSchema(
            predecessor, complete: true, field: true, settlement: true, finance: true, closeReadiness: true, tripClosure: true));
        Assert.Throws<InvalidOperationException>(() => App03A1Profile.RequireSchema(
            upgraded, complete: true, field: true, settlement: true, finance: true, closeReadiness: true));
        Assert.Throws<InvalidOperationException>(() => App03A1Profile.RequireSchema(
            skippedPredecessor, complete: false, field: true, settlement: true, finance: true, closeReadiness: true, tripClosure: true));
        Assert.Throws<InvalidOperationException>(() => App03A1Profile.MigrationSteps(
            true, true, true, closeReadiness: false, tripClosure: true).ToArray());
    }
}
