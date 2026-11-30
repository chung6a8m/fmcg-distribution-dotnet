using System.Text.Json;
using FmcgDms.Api.Persistence;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed class C3ReceiptWireContractTests
{
    [Fact]
    public void Held_lot_view_round_trips_exact_string_quantities()
    {
        var view = new C3RightView(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "C2-MAIN",
            Guid.NewGuid(), "R-05", "EA", 2m, 0m, 2m)
        {
            Lots = [new F03LotView("GR-EARLY", new DateTime(2026, 11, 29), 2m)],
            EligibleWarehouseHeld = 2m
        };
        var json = JsonSerializer.Serialize(view, JsonSerializerOptions.Web);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.String, document.RootElement.GetProperty("lots")[0].GetProperty("quantity").ValueKind);
        Assert.Equal(JsonValueKind.String, document.RootElement.GetProperty("eligibleWarehouseHeld").ValueKind);
        var roundTrip = JsonSerializer.Deserialize<C3RightView>(json, JsonSerializerOptions.Web);
        Assert.NotNull(roundTrip);
        Assert.Equal(2m, Assert.Single(roundTrip.Lots!).Quantity);
        Assert.Equal(2m, roundTrip.EligibleWarehouseHeld);
        Assert.Equal(view.Id, roundTrip.Id);
    }
}
