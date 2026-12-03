namespace FmcgDms.Demo;

// Diagnostic-only independent read model. Never used to admit or replay a command.
internal sealed record D2LoadSubmitted(Guid RightId, decimal Quantity);
internal sealed record D2LoadCommandRow(Guid Id, string Status, string? OutcomeCode, string? ReasonCode,
    DateTime? CompletedAtUtc, Guid? SourceId, string? SourceKind, string? SourceNumber, Guid? TripId);
internal sealed record D2LoadManifestRow(Guid ManifestId, Guid LineId, int LineNumber, Guid StockRightId,
    Guid SkuId, string RightKind, decimal PlannedBaseQuantity, decimal LoadedBaseQuantity,
    decimal LoadedCostAmount, Guid? LoadBusinessSourceId, Guid? LoadSourceLineId,
    string ManifestStatus, Guid WarehouseLocationId, Guid VehicleLocationId);
internal sealed record D2LoadSourceLine(Guid Id, int LineNumber, Guid? SkuId, decimal? BaseQuantity, decimal? Amount);
internal sealed record D2LoadEffect(Guid SourceLineId, Guid EffectId, string EffectKey, string LedgerKind,
    Guid? SkuId, Guid? StockLocationId, decimal? QuantityDelta, decimal? AmountDelta);
internal sealed record D2LoadMovement(Guid Id, Guid TripManifestLineId, Guid LoadSourceLineId,
    decimal BaseQuantity, decimal CostAmount);
internal sealed record D2LoadBalance(Guid StockLocationId, Guid SkuId, decimal OnHandBaseQuantity, decimal OnHandCostAmount);
internal sealed record D2LoadSnapshot(D2LoadCommandRow[] Commands, D2LoadManifestRow[] Manifests,
    D2LoadSourceLine[] SourceLines, D2LoadEffect[] Effects, D2LoadMovement[] Movements, D2LoadBalance[] Balances);
internal sealed record D2LoadObservation(DateTimeOffset StartedUtc, DateTimeOffset EndedUtc,
    D2LoadSnapshot? Sql, string? Error);
internal sealed record D2LoadDisposition(string State, string? Gap);

internal static class D2SetupLoadReconciliation
{
    internal static D2LoadDisposition Verify(D2LoadSnapshot? before, D2LoadSnapshot? after,
        Guid trip, Guid sku, Guid main, Guid truck, string sourceNumber, D2LoadSubmitted[] submitted)
    {
        D2LoadDisposition Bad(string gap) => new("INCONSISTENT_OR_UNRESOLVED", gap);
        if (before is null || after is null) return new("UNKNOWN_SQL_UNAVAILABLE", "snapshot");
        bool Empty(D2LoadSnapshot s) => s.Commands.Length == 0 && s.Manifests.Length == 0 &&
            s.SourceLines.Length == 0 && s.Effects.Length == 0 && s.Movements.Length == 0;
        if (!Empty(before)) return Bad("original_command_not_fresh");
        if (main == truck || submitted.Length == 0 || submitted.Any(x => x.RightId == Guid.Empty || x.Quantity <= 0)
            || submitted.Select(x => x.RightId).Distinct().Count() != submitted.Length)
            return Bad("submission_shape");
        D2LoadBalance? Balance(D2LoadSnapshot s, Guid loc) =>
            s.Balances.Count(x => x.StockLocationId == loc && x.SkuId == sku) == 1
                ? s.Balances.Single(x => x.StockLocationId == loc && x.SkuId == sku) : null;
        var bm = Balance(before, main); var bv = Balance(before, truck);
        var am = Balance(after, main); var av = Balance(after, truck);
        if (before.Balances.Length != 2 || after.Balances.Length != 2 ||
            bm is null || bv is null || am is null || av is null)
            return Bad("balance_inventory");
        bool NoChange() => bm == am && bv == av;
        if (Empty(after))
            return NoChange() ? new("NO_COMMITTED_COMMAND_AT_OBSERVATION_UNKNOWN", null) : Bad("unbound_balance_change");
        if (after.Commands.Length != 1) return Bad("command_inventory");
        var command = after.Commands[0];
        if (command.Status == "REJECTED" && command.SourceId is null && command.CompletedAtUtc.HasValue
            && after.Manifests.Length == 0 && after.SourceLines.Length == 0 &&
            after.Effects.Length == 0 && after.Movements.Length == 0 && NoChange())
            return new("COMMITTED_REJECTION_EXACT", null);
        if (command is not { Status: "APPLIED", OutcomeCode: "MANIFEST_LOADED",
                SourceId: not null, SourceKind: "MANIFEST_LOAD", CompletedAtUtc: not null }
            || command.SourceNumber != sourceNumber || command.TripId != trip)
            return Bad("command_source");
        int n = submitted.Length;
        if (after.Manifests.Length != n || after.SourceLines.Length != n ||
            after.Movements.Length != n || after.Effects.Length != 2 * n ||
            after.Manifests.Select(x => x.ManifestId).Distinct().Count() != 1 ||
            after.Manifests.Select(x => x.LineId).Distinct().Count() != n ||
            after.Manifests.Select(x => x.LoadSourceLineId).Distinct().Count() != n ||
            after.SourceLines.Select(x => x.Id).Distinct().Count() != n ||
            after.Movements.Select(x => x.Id).Distinct().Count() != n ||
            after.Effects.Select(x => x.EffectId).Distinct().Count() != 2 * n)
            return Bad("effect_inventory");
        decimal quantity = submitted.Sum(x => x.Quantity);
        if (bm.OnHandBaseQuantity < quantity || bm.OnHandCostAmount < 0) return Bad("opening_stock");
        decimal totalCost = quantity == bm.OnHandBaseQuantity ? bm.OnHandCostAmount :
            Math.Min(bm.OnHandCostAmount, Math.Round(bm.OnHandCostAmount / bm.OnHandBaseQuantity * quantity, 4, MidpointRounding.AwayFromZero));
        decimal assigned = 0;
        var ordered = after.Manifests.OrderBy(x => x.LineNumber).ToArray();
        for (int i = 0; i < n; i++)
        {
            var m = ordered[i];
            var input = submitted.SingleOrDefault(x => x.RightId == m.StockRightId);
            if (input is null || m.LineNumber != i + 1 || m.SkuId != sku || m.RightKind != "B" ||
                m.PlannedBaseQuantity != input.Quantity || m.LoadedBaseQuantity != input.Quantity ||
                m.LoadBusinessSourceId != command.SourceId || m.LoadSourceLineId is null ||
                m.ManifestStatus != "LOADED" || m.WarehouseLocationId != main || m.VehicleLocationId != truck)
                return Bad("manifest_lineage");
            decimal cost = i == n - 1 ? totalCost - assigned : Math.Min(totalCost - assigned,
                Math.Round(totalCost / quantity * input.Quantity, 4, MidpointRounding.AwayFromZero));
            if (m.LoadedCostAmount != cost) return Bad("manifest_cost");
            assigned += cost;
            var lines = after.SourceLines.Where(x => x.Id == m.LoadSourceLineId).ToArray();
            if (lines.Length != 1 || lines[0].LineNumber != m.LineNumber || lines[0].SkuId != sku ||
                lines[0].BaseQuantity != input.Quantity || lines[0].Amount != cost)
                return Bad("source_line");
            var moves = after.Movements.Where(x => x.TripManifestLineId == m.LineId).ToArray();
            if (moves.Length != 1 || moves[0].LoadSourceLineId != m.LoadSourceLineId ||
                moves[0].BaseQuantity != input.Quantity || moves[0].CostAmount != cost)
                return Bad("movement");
            var legs = after.Effects.Where(x => x.SourceLineId == m.LoadSourceLineId).ToArray();
            if (legs.Length != 2 || legs.Any(x => x.LedgerKind != "PHYSICAL_STOCK" || x.SkuId != sku)
                || legs.Count(x => x.EffectKey == "PHYSICAL-OUT" && x.StockLocationId == main &&
                    x.QuantityDelta == -input.Quantity && x.AmountDelta == -cost) != 1
                || legs.Count(x => x.EffectKey == "PHYSICAL-IN" && x.StockLocationId == truck &&
                    x.QuantityDelta == input.Quantity && x.AmountDelta == cost) != 1)
                return Bad("ledger_legs");
        }
        if (ordered.Select(x => x.StockRightId).Distinct().Count() != n ||
            am.OnHandBaseQuantity != bm.OnHandBaseQuantity - quantity || av.OnHandBaseQuantity != bv.OnHandBaseQuantity + quantity ||
            am.OnHandCostAmount != bm.OnHandCostAmount - totalCost || av.OnHandCostAmount != bv.OnHandCostAmount + totalCost)
            return Bad("balance_delta");
        return new("COMMITTED_APPLIED_EXACT", null);
    }
}
