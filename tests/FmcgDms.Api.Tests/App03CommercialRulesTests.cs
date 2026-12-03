using FmcgDms.Api.Persistence;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class App03CommercialRulesTests
{
    private static App03CommercialProposalInput Valid() => new(Guid.NewGuid(), Guid.NewGuid(), 0,
        new DateTimeOffset(2026,11,23,0,0,0,TimeSpan.Zero),
        new DateTimeOffset(2026,12,1,0,0,0,TimeSpan.Zero), "EXCLUSIVE", "0", 0, "0",
        [new(Guid.NewGuid(), "12345.6789", "0.08")], true);

    [Fact]
    public void B_cash_only_requires_explicit_zero_terms_and_positive_whole_Vnd()
    {
        var input = Valid() with { Quotes = [new(Guid.NewGuid(), "20000", "0")] };
        Assert.NotNull(App03CommercialRules.ParseB(input));
        Assert.Null(App03CommercialRules.ParseB(input with { TermsDays = 1 }));
        Assert.Null(App03CommercialRules.ParseB(input with { TermsDays = null }));
        Assert.Null(App03CommercialRules.ParseB(input with { CreditCap = "1" }));
        Assert.Null(App03CommercialRules.ParseB(input with { CreditCap = null }));
        Assert.Null(App03CommercialRules.ParseB(input with { OrderDiscount = "1" }));
        Assert.Null(App03CommercialRules.ParseB(input with { TaxMode = "INCLUSIVE" }));
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("1.01", "0")]
    [InlineData("20000", "0.01")]
    [InlineData("-1", "0")]
    [InlineData("20000", null)]
    public void B_rejects_unsupported_cash_price(string price, string? rate)
    {
        var input = Valid() with { Quotes = [new(Guid.NewGuid(), price, rate)] };
        Assert.Null(App03CommercialRules.ParseB(input));
    }

    [Fact]
    public void Explicit_zero_and_exact_decimal_are_valid_but_missing_is_not_zero()
    {
        var input = Valid();
        var parsed = Assert.IsType<App03CommercialRules.Values>(App03CommercialRules.Parse(input));
        Assert.Equal(0m, parsed.CreditCap);
        Assert.Equal(0, parsed.TermsDays);
        Assert.Equal(12345.6789m, parsed.Quotes[0].UnitPrice);
        Assert.Null(App03CommercialRules.Parse(input with { TermsDays = null }));
        Assert.Null(App03CommercialRules.Parse(input with { CreditCap = null }));
        Assert.Null(App03CommercialRules.Parse(input with { OrderDiscount = null }));
        Assert.Null(App03CommercialRules.Parse(input with { TaxMode = null }));
        Assert.Null(App03CommercialRules.Parse(input with { ExpectedVersion = null }));
        Assert.Null(App03CommercialRules.Parse(input with { Confirmed = false }));
    }

    [Theory]
    [InlineData("-1", "0")]
    [InlineData("1e4", "0")]
    [InlineData("1,200", "0")]
    [InlineData("1.12345", "0")]
    [InlineData("1000000000000000", "0")]
    [InlineData("1", "1.000001")]
    [InlineData("1", "0.1234567")]
    [InlineData("1", null)]
    public void Reject_invalid_wire_price_or_tax(string price, string? rate)
    {
        var input = Valid();
        Assert.Null(App03CommercialRules.Parse(input with { Quotes = [new(input.Quotes![0].SkuId, price, rate)] }));
    }

    [Fact]
    public void Distinct_quotes_utc_window_and_independent_actors()
    {
        var input = Valid();
        Assert.Null(App03CommercialRules.Parse(input with { Quotes = [input.Quotes![0], input.Quotes[0]] }));
        Assert.Null(App03CommercialRules.Parse(input with { EffectiveUntilUtc = input.EffectiveFromUtc }));
        Assert.Null(App03CommercialRules.Parse(input with { EffectiveFromUtc = input.EffectiveFromUtc!.Value.ToOffset(TimeSpan.FromHours(7)) }));
        Assert.False(App03CommercialRules.Independent("Maker", "maker"));
        Assert.True(App03CommercialRules.Independent("sales-dev", "app03-commercial-checker"));
    }
}
