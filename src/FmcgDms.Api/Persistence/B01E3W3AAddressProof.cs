using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

// Reuse the immutable C1 W1 binding hash verifier, never reimplement
// address lineage using only a mutable D2ShipToBinding row.
internal sealed partial class App02c1Service
{
    internal static async Task<bool> HasB01E3W3AAddressProof(
        SqlConnection db, SqlTransaction tx, string tenant, string actor,
        Guid trip, Guid customer, Guid snapshot, Guid selection, Guid? outlet,
        CancellationToken ct)
    {
        var proof = await BoundAddress(new Session(db, tx, tenant, actor, ct), trip, snapshot);
        return proof is not null
            && string.Equals(proof.ActorId, actor, StringComparison.Ordinal)
            && proof.CustomerId == customer
            && proof.SelectionId == selection
            && proof.OutletId == outlet;
    }
}
