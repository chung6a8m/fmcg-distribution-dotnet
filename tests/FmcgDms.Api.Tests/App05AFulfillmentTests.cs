using FmcgDms.Api.Persistence;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class App05AFulfillmentTests
{
    [Fact]
    public void Successor_profile_extends_closure_with_ordered_forward_steps()
    {
        var closure = App03A1Profile.MigrationSteps(true, true, true, true, true).ToArray();
        var successor = App03A1Profile.MigrationSteps(true, true, true, true, true, successor: true).ToArray();
        // Receipt sidecars form an independent, ordered tail in both profiles.
        (string? Profile, long Version)[] receiptSidecars =
        [
            (App03GoodsReceiptSchema.Profile, App03GoodsReceiptSchema.Version),
            (App03ReceiptReadinessSchema.Profile, App03ReceiptReadinessSchema.Version),
            (App03SalesStockReadySchema.Profile, App03SalesStockReadySchema.Version),
            (App03CommercialSchema.Profile, App03CommercialSchema.Version)
        ];
        (string? Profile, long Version)[] successorSteps =
        [
            ("APP-05.3-v1", 202611250003L),
            ("APP-05.3-v1", 202611250004L),
            ("APP-05.3-v1", 202611260001L),
            ("APP-05.3-v1", 202611260002L),
            ("APP-05.3-v1", 202611260003L),
            ("APP-05.3-v1", 202611260004L),
            ("APP-05.3-v1", 202612090001L),
            ("APP-05.3-v1", 202612090002L),
            ("APP-05.3-v1", 202612090003L)
        ];
        Assert.Equal(receiptSidecars, closure[^receiptSidecars.Length..]);
        Assert.Equal(closure[..^receiptSidecars.Length].Concat(successorSteps).Concat(receiptSidecars).ToArray(), successor);
        Assert.Throws<InvalidOperationException>(() =>
            App03A1Profile.MigrationSteps(true, true, true, true, false, successor: true).ToArray());
    }
}
