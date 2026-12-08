using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Dapper;
using FmcgDms.Api.Authentication;

namespace FmcgDms.Api.Persistence;

// W3A: cash counted by the assigned Trip Writer at sale time.
// No client-controlled evidence reference, price, tenant or verification actor.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record B01E3AtomicSaleInput(
    string ProducerId, string CommandId, string SourceNumber,
    Guid TripId, Guid CustomerId, Guid ShipToSnapshotId,
    Guid SelectionId, Guid? OutletId, Guid TripManifestLineId,
    Guid SkuId, decimal BaseQuantity, decimal CountedCashAmount,
    string Currency, bool Counted);

public sealed partial class App01c2BPostingService
{
    private const string W3AEvidencePrefix = "B01E3-W3A-";
    private const string W3APostedCode = "B01E3_W3A_POSTED";
    private const string W3ARejectedCode = "B01E3_W3A_REJECTED";

    private sealed record B01E3WriterCount(string Currency, bool Counted);

    internal static bool IsW3AReference(string? value) =>
        value?.StartsWith(W3AEvidencePrefix, StringComparison.OrdinalIgnoreCase) == true;

    // The reference is deterministic for original-command recovery, but is
    // never accepted from the W3A wire contract. BusinessCommand remains the
    // authoritative exact-payload idempotency store.
    internal static string W3AReference(string tenant, string producer, string command) =>
        W3AEvidencePrefix + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(tenant + "\0" + producer + "\0" + command)));

    internal static bool ValidW3ACashCount(decimal amount, string? currency, bool counted) =>
        counted && string.Equals(currency, "VND", StringComparison.Ordinal)
        && amount > 0 && amount <= 999_999_999_999_999m
        && amount == decimal.Truncate(amount);

    internal Task<BusinessCommandOutcome> PostB01E3AtomicCashSale(
        ClaimsPrincipal user, B01E3AtomicSaleInput input, CancellationToken ct)
    {
        if (!connections.UsesOwnerB01Warehouse || !connections.UsesB01CCommercial
            || !connections.UsesApp05Successor || !connections.UsesApp02d2
            || !connections.UsesApp02d3)
            throw new UnauthorizedAccessException("W3A requires the owned ordinary synthetic successor session.");

        string tenant = SyntheticAuth.GetTenantId(user);
        var sale = new D2SaleInput(input.ProducerId, input.CommandId, input.SourceNumber,
            input.TripId, input.CustomerId, input.ShipToSnapshotId, input.SelectionId,
            input.OutletId, input.TripManifestLineId, input.SkuId, input.BaseQuantity,
            input.CountedCashAmount, W3AReference(tenant, input.ProducerId, input.CommandId));
        return PostSale(user, D2Command(sale),
            new D2PostingContext(input.SelectionId, input.OutletId, D3Runtime: true,
                Field: true, B01D: true,
                AtomicCash: new B01E3WriterCount(input.Currency, input.Counted)), ct);
    }

    // Query the original posted/rejected command only with current live Sales
    // and trip-writer authority. The hash profile is W3A-specific; no other
    // actor/tenant/command is visible and no POST occurs on lookup.
    internal Task<BusinessCommandOutcome?> GetB01E3AtomicCashOutcome(
        ClaimsPrincipal user, Guid tripId, string producerId, string commandId, CancellationToken ct)
    {
        if (!connections.UsesOwnerB01Warehouse || !connections.UsesB01CCommercial
            || !connections.UsesApp05Successor || !connections.UsesApp02d2
            || !connections.UsesApp02d3)
            throw new UnauthorizedAccessException("W3A outcome lookup is disabled.");
        return ReadD2(user, tripId, async (db, tx, tenant, actor) =>
        {
            if (!ValidKey(producerId, 128) || !ValidKey(commandId, 128)
                || !string.Equals(producerId, actor, StringComparison.Ordinal))
                return null;
            var row = await db.QuerySingleOrDefaultAsync<D2StoredOutcome>(Sql("""
                SELECT c.Status,c.OutcomeCode,c.ReasonCode,s.Id AS SourceId
                FROM dbo.BusinessCommand c WITH(HOLDLOCK)
                JOIN dbo.D2SaleCommandScope d WITH(HOLDLOCK) ON d.TenantId=c.TenantId AND d.CommandRowId=c.Id
                LEFT JOIN dbo.BusinessSource s WITH(HOLDLOCK) ON s.TenantId=c.TenantId AND s.BusinessCommandId=c.Id
                WHERE c.TenantId=@Tenant AND c.ActorId COLLATE Latin1_General_100_BIN2=@Actor
                    AND c.ProducerId COLLATE Latin1_General_100_BIN2=@Producer
                    AND c.CommandId COLLATE Latin1_General_100_BIN2=@Command AND d.TripId=@Trip
                    AND ((c.Status='APPLIED' AND c.OutcomeCode=@Posted)
                        OR (c.Status='REJECTED' AND c.OutcomeCode=@Rejected))
                    AND c.PayloadHashVersion=@Version
                """, new { Tenant = tenant, Actor = actor, Producer = producerId, Command = commandId,
                    Trip = tripId, Version = CommandPayloadHash.Version,
                    Posted = W3APostedCode, Rejected = W3ARejectedCode }, tx, ct));
            // Never return a legacy D2/field/B01D outcome as a W3A cash sale,
            // even for the same current writer and trip.
            return row is null ? null : new BusinessCommandOutcome(row.Status, row.OutcomeCode,
                row.ReasonCode, true, row.SourceId);
        }, ct);
    }
}
