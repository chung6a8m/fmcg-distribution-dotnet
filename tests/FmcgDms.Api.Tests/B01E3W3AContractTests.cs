using System.Text.Json;
using FmcgDms.Api.Persistence;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class B01E3W3AContractTests
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly B01E3AtomicSaleInput Sale = new(
        "b01b-sales", "w3a-command", "w3a-source",
        Guid.Parse("11111111-1111-4111-8111-111111111111"),
        Guid.Parse("22222222-2222-4222-8222-222222222222"),
        Guid.Parse("33333333-3333-4333-8333-333333333333"),
        Guid.Parse("44444444-4444-4444-8444-444444444444"),
        null, Guid.Parse("55555555-5555-4555-8555-555555555555"),
        Guid.Parse("66666666-6666-4666-8666-666666666666"),
        2, 40000, "VND", true);

    [Fact]
    public void Sale_wire_has_no_client_supplied_verified_cash_or_price_fields()
    {
        string json = JsonSerializer.Serialize(Sale, Wire);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(new[] { "producerId", "commandId", "sourceNumber", "tripId",
            "customerId", "shipToSnapshotId", "selectionId", "outletId",
            "tripManifestLineId", "skuId", "baseQuantity", "countedCashAmount",
            "currency", "counted" },
            doc.RootElement.EnumerateObject().Select(e => e.Name).ToArray());
        Assert.Equal(Sale, JsonSerializer.Deserialize<B01E3AtomicSaleInput>(json, Wire));
        Assert.Equal("/api/synthetic/app03/b-cash", B01OrdinaryCashRoutes.Prefix);
    }

    [Theory]
    [InlineData("verificationEvidenceRef")]
    [InlineData("verifiedBy")]
    [InlineData("unitPrice")]
    [InlineData("customerCreditReservationId")]
    [InlineData("pendingBankEvidenceRef")]
    [InlineData("tenantId")]
    [InlineData("actorId")]
    [InlineData("cashierAccepted")]
    public void External_verification_or_other_payment_lanes_cannot_be_smuggled(string property)
    {
        string json = JsonSerializer.Serialize(Sale, Wire);
        string attack = json[..^1] + ",\"" + property + "\":\"external\"}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<B01E3AtomicSaleInput>(attack, Wire));
    }

    [Theory]
    [InlineData("VND", true, 40000, true)]
    [InlineData("VND", false, 40000, false)]
    [InlineData("USD", true, 40000, false)]
    [InlineData("vnd", true, 40000, false)]
    [InlineData("VND", true, 0, false)]
    [InlineData("VND", true, -1, false)]
    [InlineData("VND", true, 40000.5, false)]
    public void Writer_count_must_be_positive_whole_vnd_confirmed(
        string currency, bool counted, double amount, bool valid)
    {
        Assert.Equal(valid, App01c2BPostingService.ValidW3ACashCount((decimal)amount, currency, counted));
    }

    [Fact]
    public void Source_reference_is_server_derived_and_exact_command_scoped()
    {
        string a = App01c2BPostingService.W3AReference("tenant-a", Sale.ProducerId, Sale.CommandId);
        Assert.True(App01c2BPostingService.IsW3AReference(a));
        Assert.Equal(a, App01c2BPostingService.W3AReference("tenant-a", Sale.ProducerId, Sale.CommandId));
        Assert.NotEqual(a, App01c2BPostingService.W3AReference("tenant-b", Sale.ProducerId, Sale.CommandId));
        Assert.NotEqual(a, App01c2BPostingService.W3AReference("tenant-a", Sale.ProducerId, "other-command"));
        Assert.NotEqual(a, App01c2BPostingService.W3AReference("tenant-a", "other-producer", Sale.CommandId));
        Assert.False(App01c2BPostingService.IsW3AReference(App02c1Service.B01E3CashRef(Guid.NewGuid())));
        Assert.Equal(74, a.Length);
    }
}
