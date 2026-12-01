using FmcgDms.Api.Persistence;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class App03SalesReadinessRulesTests
{
    private static App03SalesReadinessFacts Good() => new(true, true, true, 2, 4m, 54000m, 4m,
        54000m, 4m, 0, true, true);

    [Fact]
    public void Complete_receive_only_snapshot_passes_precheck_only()
    {
        Assert.Empty(App03SalesReadinessRules.Reasons(Good()));
    }

    [Fact]
    public void Zero_opening_without_receipt_does_not_pass()
    {
        var f = Good() with { ReceiptLines = 0, Quantity = 0m, Value = 0m, ReceiptQuantity = 0m,
            ReceiptValue = 0m, LotQuantity = 0m };
        Assert.Equal(new[] { "NO_RECEIPT_STOCK" }, App03SalesReadinessRules.Reasons(f));
    }

    [Fact]
    public void Missing_balance_is_not_zero()
    {
        var f = Good() with { Quantity = null, Value = null };
        Assert.Equal(new[] { "NO_RECEIPT_STOCK", "Q_V_MISMATCH", "LOT_MISMATCH" },
            App03SalesReadinessRules.Reasons(f));
    }

    [Fact]
    public void Precheck_reports_each_independent_blocker()
    {
        var f = Good() with { ReceivePairValid = false, ProvenanceValid = false, IsolatedPair = false,
            ReceiptValue = 53999m, LotQuantity = 3.5m, ExpiredLots = 1, ProfileMatches = false, LedgerMatches = false };
        Assert.Equal(new[] { "RECEIVE_PAIR_INVALID", "READINESS_PROVENANCE_INVALID", "PAIR_NOT_ISOLATED",
            "Q_V_MISMATCH", "LOT_MISMATCH", "EXPIRED_LOT", "PROFILE_MISMATCH", "LEDGER_MISMATCH" },
            App03SalesReadinessRules.Reasons(f));
    }
}
