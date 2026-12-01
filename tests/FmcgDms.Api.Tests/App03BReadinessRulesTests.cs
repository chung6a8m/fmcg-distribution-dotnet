using FmcgDms.Api.Persistence;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class App03BReadinessRulesTests
{
    private static App03BReadinessFacts Good() => new(true, "EA", 1, 1, true, 10, 120000, 10, 3,
        true, 7, 7, false, "CURRENT_PREPARED", "PRESENT");

    [Fact]
    public void Valid_stock_snapshot_does_not_require_every_lot_to_be_unexpired()
    {
        Assert.Empty(App03BReadinessRules.Reasons(Good() with { EligibleFree = 4 }));
    }

    [Theory]
    [InlineData(4, -1, 0)]
    [InlineData(4, 0, 4)]
    [InlineData(4, 1, 4)]
    [InlineData(0, 1, 0)]
    [InlineData(-1, 1, 0)]
    public void Expiry_and_positive_free_quantity_are_checked_at_business_day(int free, int dayOffset, int expected)
    {
        var date = new DateTime(2026, 11, 24);
        Assert.Equal((decimal)expected, App03BReadinessRules.EligibleLotQuantity(free, date.AddDays(dayOffset), date));
    }

    [Fact]
    public void Missing_facts_are_not_zero_and_receive_only_is_not_admission()
    {
        var f = Good() with { Committed = false, Quantity = null, Value = null, PoolQuantity = null,
            Allocated = null, AllLotFree = null, EligibleFree = null };
        Assert.Equal(new[] { "COMMITTED_PAIR_REQUIRED", "PHYSICAL_FACTS_MISSING",
            "POOL_FACTS_MISSING", "LOT_FACTS_MISSING" }, App03BReadinessRules.Reasons(f));
    }

    [Theory]
    [InlineData("ea", 1, 1)]
    [InlineData("EA", 0.5, 1)]
    [InlineData("EA", 1, 2)]
    public void Only_exact_base_EA_step_one_single_unit_is_supported(string uom, double step, int units)
    {
        Assert.Contains("BASE_EA_STEP_ONE_REQUIRED",
            App03BReadinessRules.Reasons(Good() with { BaseUom = uom, Step = (decimal)step, UnitCount = units }));
    }

    [Fact]
    public void No_eligible_stock_and_corrupt_right_binding_fail_closed()
    {
        var f = Good() with { NonGift = false, RightSourcesValid = false, AllLotFree = 6,
            EligibleFree = 0, NegativeLot = true, VehicleOpening = "MISSING" };
        Assert.Equal(new[] { "GIFT_UNSUPPORTED", "LOT_RIGHT_SOURCE_INVALID", "LOT_POOL_MISMATCH",
            "NO_ELIGIBLE_LOT", "VEHICLE_OPENING_REQUIRED" }, App03BReadinessRules.Reasons(f));
    }

    [Theory]
    [InlineData("TRIP_NOT_SELECTED")]
    [InlineData("TRIP_NOT_PREPARED")]
    [InlineData("TRIP_DAY_MISMATCH")]
    public void Trip_precheck_reports_current_scope(string state)
    {
        Assert.Equal(new[] { state }, App03BReadinessRules.Reasons(Good() with { TripState = state }));
    }

    [Fact]
    public void Pool_free_must_reconcile_with_all_lots_including_expired()
    {
        Assert.Contains("LOT_POOL_MISMATCH", App03BReadinessRules.Reasons(Good() with { AllLotFree = 8 }));
        Assert.Contains("POOL_FACTS_INVALID", App03BReadinessRules.Reasons(Good() with { Allocated = 11 }));
        Assert.Contains("PHYSICAL_FACTS_INVALID", App03BReadinessRules.Reasons(Good() with { Value = 0 }));
    }
}
