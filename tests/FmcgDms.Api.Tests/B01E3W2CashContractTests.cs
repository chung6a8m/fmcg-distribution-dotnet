using System.Text.Json;
using FmcgDms.Api.Persistence;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class B01E3W2CashContractTests
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly B01E3CashInput Original = new(
        Guid.Parse("11111111-1111-4111-8111-111111111111"),
        Guid.Parse("22222222-2222-4222-8222-222222222222"),
        Guid.Parse("33333333-3333-4333-8333-333333333333"),
        Guid.Parse("44444444-4444-4444-8444-444444444444"),
        Guid.Parse("55555555-5555-4555-8555-555555555555"),
        null, "VND", 20000m, true);

    [Fact]
    public void Ordinary_proposal_wire_is_exactly_the_isolated_original_command_contract()
    {
        string json = JsonSerializer.Serialize(Original, Wire);
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal(new[]
        {
            "commandId", "tripId", "customerId", "selectionId", "shipToSnapshotId",
            "outletId", "currency", "amount", "counted"
        }, parsed.RootElement.EnumerateObject().Select(x => x.Name).ToArray());
        Assert.Equal(Original, JsonSerializer.Deserialize<B01E3CashInput>(json, Wire));
        Assert.Equal("/api/synthetic/app03/b-cash", B01OrdinaryCashRoutes.Prefix);
    }

    [Theory]
    [InlineData("tenantId")]
    [InlineData("actorId")]
    [InlineData("verifiedBy")]
    [InlineData("checkerId")]
    [InlineData("checkerRole")]
    [InlineData("isVerified")]
    [InlineData("ledgerId")]
    [InlineData("saleId")]
    public void Proposal_does_not_accept_external_authority_or_posting_fields(string name)
    {
        string json = JsonSerializer.Serialize(Original, Wire);
        string mutated = json[..^1] + $",\"{name}\":\"untrusted\"}}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<B01E3CashInput>(mutated, Wire));
    }

    [Fact]
    public void Checker_authority_is_explicitly_unapproved_and_never_implicitly_inherited()
    {
        Assert.Equal("OWNER_DECISION_REQUIRED", B01OrdinaryCashRoutes.CheckerAuthority);
        Assert.NotEqual(B01OrdinaryCashRoutes.Prefix, "/__b01e3-witness");
    }

    [Fact]
    public void Verification_wire_remains_a_different_command_with_an_original_proposal_identity()
    {
        var check = new B01E3VerifyCashInput(
            Guid.Parse("66666666-6666-4666-8666-666666666666"),
            Original.CommandId, Original.TripId, Original.CustomerId, Original.SelectionId,
            Original.ShipToSnapshotId, Original.OutletId, Original.Currency, Original.Amount, true);
        Assert.NotEqual(Original.CommandId, check.CommandId);
        Assert.Equal(Original.CommandId, check.ProposalCommandId);
        Assert.NotEqual(typeof(B01E3CashInput), typeof(B01E3VerifyCashInput));
    }
}
