using System.Text.Json;
using FmcgDms.Api.Persistence;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class B01E3W1AddressContractTests
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly B01E3AddressInput Original = new(
        Guid.Parse("11111111-1111-4111-8111-111111111111"),
        Guid.Parse("22222222-2222-4222-8222-222222222222"),
        Guid.Parse("33333333-3333-4333-8333-333333333333"),
        Guid.Parse("44444444-4444-4444-8444-444444444444"), null);

    [Fact]
    public void Ordinary_request_has_only_server_owned_C1_identity_references()
    {
        var json = JsonSerializer.Serialize(Original, Wire);
        using var parsed = JsonDocument.Parse(json);
        Assert.Equal(new[] { "commandId", "tripId", "customerId", "selectionId", "outletId" },
            parsed.RootElement.EnumerateObject().Select(x => x.Name).ToArray());
        Assert.Equal(Original, JsonSerializer.Deserialize<B01E3AddressInput>(json, Wire));
        Assert.Equal("/api/synthetic/app03/b-address", B01OrdinaryAddressRoutes.Prefix);
    }

    [Theory]
    [InlineData("tenantId")]
    [InlineData("actorId")]
    [InlineData("shipToSnapshotId")]
    [InlineData("verificationEvidenceRef")]
    [InlineData("amount")]
    [InlineData("price")]
    public void Ordinary_wire_rejects_extra_authority_or_cash_fields(string extra)
    {
        var json = JsonSerializer.Serialize(Original, Wire);
        var withExtra = json[..^1] + $",\"{extra}\":\"untrusted\"}}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<B01E3AddressInput>(withExtra, Wire));
    }
}
