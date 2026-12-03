using FmcgDms.Api.Persistence;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class B01BLotExitTests
{
    private static readonly Guid Early = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Late = Guid.Parse("00000000-0000-0000-0000-000000000002");

    [Fact]
    public void Partial_load_releases_held_one_and_returns_loaded_four_without_double_counting()
    {
        var plan = Assert.IsType<B01BLotExitItem[]>(B01BLotExit.Plan(
            [new(Early, 1, 1), new(Late, 4, 3)], 5, 4));
        Assert.Equal(new[] { new B01BLotExitItem(Early, 0, 1), new B01BLotExitItem(Late, 1, 3) }, plan);
        Assert.Equal(1m, plan.Sum(row => row.NeverLoaded));
        Assert.Equal(4m, plan.Sum(row => row.Returned));
        Assert.Equal(5m, plan.Sum(row => row.NeverLoaded + row.Returned));
    }

    [Fact]
    public void Partial_sale_returns_only_unissued_lots_and_releases_only_unused_right()
    {
        var plan = Assert.IsType<B01BLotExitItem[]>(B01BLotExit.Plan(
            [new(Early, 1, 1, 1), new(Late, 4, 3, 1)], 5, 4, 2));
        Assert.Equal(new[] { new B01BLotExitItem(Early, 0, 0), new B01BLotExitItem(Late, 1, 2) }, plan);
        Assert.Equal(3m, plan.Sum(row => row.NeverLoaded + row.Returned));
        Assert.Null(B01BLotExit.Plan([new(Early, 1, 1, 2), new(Late, 4, 3, 0)], 5, 4, 2));
        Assert.Null(B01BLotExit.Plan([new(Early, 1, 1, 1), new(Late, 4, 3, 0)], 5, 4, 2));
        var soldOut = Assert.IsType<B01BLotExitItem[]>(B01BLotExit.Plan([new(Early, 1, 1, 1), new(Late, 4, 3, 3)], 5, 4, 4));
        Assert.Equal(0m, soldOut.Sum(row => row.Returned));
        Assert.Equal(1m, soldOut.Sum(row => row.NeverLoaded));
    }

    [Fact]
    public void Quota_only_exit_has_no_physical_return()
    {
        var plan = Assert.IsType<B01BLotExitItem[]>(B01BLotExit.Plan(
            [new(Early, 1, 0), new(Late, 4, 0)], 5, 0));
        Assert.Equal(5m, plan.Sum(row => row.NeverLoaded));
        Assert.All(plan, row => Assert.Equal(0m, row.Returned));
    }

    [Fact]
    public void Fully_loaded_exit_has_no_never_loaded_release()
    {
        var plan = Assert.IsType<B01BLotExitItem[]>(B01BLotExit.Plan(
            [new(Early, 1, 1), new(Late, 4, 4)], 5, 5));
        Assert.All(plan, row => Assert.Equal(0m, row.NeverLoaded));
        Assert.Equal(5m, plan.Sum(row => row.Returned));
    }

    [Fact]
    public void Rejects_invalid_or_cross_lot_facts_even_if_aggregate_totals_match()
    {
        Assert.Null(B01BLotExit.Plan([], 5, 4));
        Assert.Null(B01BLotExit.Plan([new(Early, 1, 2), new(Late, 4, 2)], 5, 4));
        Assert.Null(B01BLotExit.Plan([new(Early, 1, 1), new(Early, 4, 3)], 5, 4));
        Assert.Null(B01BLotExit.Plan([new(Early, 1, 1), new(Late, 4, 2)], 5, 4));
        Assert.Null(B01BLotExit.Plan([new(Early, 1, 1), new(Late, 3, 3)], 5, 4));
        Assert.Null(B01BLotExit.Plan([new(Early, 1, 1), new(Late, 4, 3.5m)], 5, 4.5m));
        Assert.Null(B01BLotExit.Plan([new(Guid.Empty, 5, 4)], 5, 4));
        Assert.Null(B01BLotExit.Plan([new(Early, 5, -1)], 5, 0));
        Assert.Null(B01BLotExit.Plan([new(Early, 5, 5)], 5, 6));
    }
}
