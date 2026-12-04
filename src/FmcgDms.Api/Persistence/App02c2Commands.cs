using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

public sealed record C2DraftLine(Guid SkuId, decimal Quantity, string? UomCode = null);
public sealed record C2DraftInput(Guid CommandId, Guid CustomerId, Guid TripId, Guid SelectionId, C2DraftLine[]? Lines);
public sealed record C2ConfirmInput(Guid CommandId, Guid OrderId);
public sealed record C2ReserveInput(Guid CommandId, Guid OrderId, Guid LineId, Guid LocationId,
    decimal Quantity, Guid ConfirmSourceId);

public sealed partial class App01a2CommandService
{
    private const string SellerZone = "Asia/Ho_Chi_Minh";
    private sealed record C2CommandKey(string ProducerId, string CommandId, string SourceNumber) : IApp01aCommand;
    private sealed record C2Draft(Guid CustomerId, Guid TripId, Guid SelectionId);
    private sealed record C2AddressSource(string Payload, byte[] PayloadHash, byte ValidatorVersion,
        Guid? RegisteredId, int? RegisteredRevision);
    private sealed record C2SkuUnit(Guid Id, string BaseUom);
    private sealed record C2PreparedLine(int LineNumber, Guid SkuId, decimal BaseQuantity, string BaseUom,
        string CurrentBaseUom, bool IsSaleSku, string SkuCode);
    private sealed record C2CommercialPolicy(Guid Id, int Version, string Decision, DateTime EffectiveFromUtc,
        DateTime EffectiveUntilUtc, string Maker, string? Checker, DateTime? ApprovedAtUtc, string EvidenceRef,
        decimal? UnitPrice, decimal? DiscountPerUnit, decimal? TaxRate, int? TermsDays, decimal? CreditCap, string? SellerTimeZone);
    private sealed record C2FrozenLine(C2PreparedLine Line, C2CommercialPolicy Policy, string Payload, decimal Gross);

    private static string C2Producer(ClaimsPrincipal principal) =>
        "C2-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(App02a3Sql.Actor(principal))));

    private static C2CommandKey C2Key(ClaimsPrincipal principal, Guid commandId)
    {
        string producer = C2Producer(principal);
        string id = commandId == Guid.Empty ? "" : commandId.ToString("N");
        string source = "C2-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(producer + "/" + id)));
        return new(producer, id, source);
    }

    private string C2SaleSkuFilter =>
        (connections.UsesApp03Settlement ? "AND " + App03FieldB.NonGiftSku : "") + C2ReadySkuFilter;

    private string C2ReadySkuFilter => connections.UsesApp03BusinessDay ? $"""
             AND (NOT EXISTS (SELECT 1 FROM dbo.App03ReceiptReadiness rr
                 WHERE rr.TenantId=k.TenantId AND rr.SkuId=k.Id)
                OR EXISTS (SELECT 1 FROM ({App03SalesReadinessSql.CommittedStockPairs}) ready
                    WHERE ready.TenantId=k.TenantId AND ready.SkuId=k.Id))
            """ : "";

    private string C2SaleWarehouseFilter => connections.UsesApp03BusinessDay ? $"""
            AND (NOT EXISTS (SELECT 1 FROM dbo.App03ReceiptReadiness rr
                WHERE rr.TenantId=l.TenantId AND rr.LocationId=l.Id)
                OR EXISTS (SELECT 1 FROM ({App03SalesReadinessSql.CommittedStockPairs}) ready
                    WHERE ready.TenantId=l.TenantId AND ready.LocationId=l.Id))
            """ : "";

    public Task<BusinessCommandOutcome> DraftC2(ClaimsPrincipal principal, C2DraftInput input, CancellationToken ct) =>
        ExecuteAsync(principal, C2Key(principal, input.CommandId), "C2_DRAFT",
            [
                ("Customer", input.CustomerId.ToString("N")),
                ("Trip", input.TripId.ToString("N")),
                ("Selection", input.SelectionId.ToString("N")),
                ("Lines", JsonSerializer.Serialize(input.Lines?.Select(l => l is null ? null : new
                {
                    l.SkuId, Quantity = CommandPayloadHash.Decimal(l.Quantity)
                }), C1Validation.Json)),
                ..(input.Lines?.Any(l => l?.UomCode is not null) == true
                    ? new[] { ("Units", JsonSerializer.Serialize(input.Lines.Select(l => l?.UomCode), C1Validation.Json)) }
                    : [])
            ],
            async (db, tx, tenant, actor, command, token) =>
            {
                if (input.Lines is not { Length: > 0 and <= 24 } lines || lines.Any(l =>
                    l is null || l.SkuId == Guid.Empty || !ValidQuantity(l.Quantity)) ||
                    lines.Select(l => l.SkuId).Distinct().Count() != lines.Length)
                    return BusinessCommandOutcome.Rejected("C2_DRAFT_LINES_INVALID");
                var scope = new { Tenant = tenant, input.CustomerId, input.SelectionId };
                if (await db.ExecuteScalarAsync<int>(Sql("""
                    SELECT COUNT(*) FROM dbo.C1ShipToSelection s JOIN dbo.Customer c
                        ON c.TenantId=s.TenantId AND c.Id=s.CustomerId AND c.IsActive=1
                    WHERE s.TenantId=@Tenant AND s.CustomerId=@CustomerId AND s.Id=@SelectionId
                    """, scope, tx, token)) != 1)
                    return BusinessCommandOutcome.Rejected("C2_SHIP_TO_INVALID");
                var trip = await FindTrip(db, tx, tenant, input.TripId, token);
                if (!IsPreparedTrip(trip))
                    return BusinessCommandOutcome.Rejected("TRIP_NOT_PREPARED");
                if (!await IsCurrentC2Trip(db, tx, trip!, token))
                    return BusinessCommandOutcome.Rejected("TRIP_BUSINESS_DATE_MISMATCH");
                var units = (await db.QueryAsync<C2SkuUnit>(Sql($"""
                    SELECT k.Id,k.BaseUom FROM dbo.Sku k
                    WHERE k.TenantId=@Tenant AND k.IsActive=1 AND k.Id IN @Skus {C2SaleSkuFilter}
                    """, new { Tenant = tenant, Skus = lines.Select(l => l.SkuId).ToArray() }, tx, token)))
                    .ToDictionary(row => row.Id, row => row.BaseUom);
                if (units.Count != lines.Length || units.Values.Any(string.IsNullOrWhiteSpace))
                    return BusinessCommandOutcome.Rejected("C2_SKU_INVALID");

                bool lots = connections.UsesDevF03;
                if (!lots && lines.Any(line => line.UomCode is not null))
                    return BusinessCommandOutcome.Rejected("F03_UOM_INVALID");
                var quantities = new List<F03Quantity>();
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    string baseUom = units[line.SkuId];
                    var quantity = lots
                        ? await DraftQuantity(db, tx, tenant, line, i + 1, baseUom, token)
                        : new F03Quantity(i + 1, baseUom, line.Quantity, 1, 0.001m, 0.001m, false);
                    if (quantity is null) return BusinessCommandOutcome.Rejected("F03_UOM_INVALID");
                    quantities.Add(quantity);
                }

                Guid draft = await AddSource(db, tx, tenant, command, "C2_A_DRAFT",
                    C2Key(principal, input.CommandId).SourceNumber, actor, input.CustomerId, input.TripId, token);
                await db.ExecuteAsync(Sql("""
                    INSERT dbo.C2OrderDraft(TenantId,Id,CustomerId,TripId,SelectionId,CreatedBy)
                    VALUES(@Tenant,@Id,@CustomerId,@TripId,@SelectionId,@Actor)
                    """, new { Tenant = tenant, Id = draft, input.CustomerId, input.TripId, input.SelectionId, Actor = actor }, tx, token));
                for (int i = 0; i < lines.Length; i++)
                {
                    var quantity = quantities[i];
                    await AddLine(db, tx, tenant, draft, i + 1, lines[i].SkuId, quantity.BaseQuantity, null, token);
                    await db.ExecuteAsync(Sql("""
                        INSERT dbo.C2OrderDraftLine(TenantId,DraftId,LineNumber,SkuId,BaseQuantity,BaseUom)
                        VALUES(@Tenant,@Draft,@Line,@SkuId,@Quantity,@BaseUom)
                        """, new { Tenant = tenant, Draft = draft, Line = i + 1,
                            lines[i].SkuId, Quantity = quantity.BaseQuantity, BaseUom = units[lines[i].SkuId] }, tx, token));
                    if (lots)
                        await db.ExecuteAsync(Sql("""
                            INSERT dbo.F03DraftQuantity(TenantId,DraftId,LineNumber,UomCode,EnteredQuantity,Factor,
                                Step,BaseStep,LotTracked)
                            VALUES(@Tenant,@Draft,@LineNumber,@UomCode,@EnteredQuantity,@Factor,@Step,@BaseStep,@LotTracked)
                            """, new { Tenant = tenant, Draft = draft, quantity.LineNumber, quantity.UomCode,
                                quantity.EnteredQuantity, quantity.Factor, quantity.Step, quantity.BaseStep, quantity.LotTracked },
                            tx, token));
                }
                return BusinessCommandOutcome.Applied("C2_DRAFT_CREATED", draft);
            }, ct, "sales");

    private async Task<bool> IsCurrentC2Trip(SqlConnection db, SqlTransaction tx, Trip trip, CancellationToken ct) =>
        !connections.UsesApp03BusinessDay || trip.BusinessDate == await db.ExecuteScalarAsync<DateTime>(
            Sql($"SELECT {LotBusinessDate}", null, tx, ct));

    public Task<BusinessCommandOutcome> ConfirmC2(ClaimsPrincipal principal, C2ConfirmInput input, CancellationToken ct) =>
        ExecuteAsync(principal, C2Key(principal, input.CommandId), "C2_CONFIRM",
            [("OrderId", input.OrderId.ToString("N"))],
            (db, tx, tenant, actor, command, token) => ConfirmC2Core(
                db, tx, tenant, actor, command, input.OrderId, C2Key(principal, input.CommandId).SourceNumber, connections.UsesDevF03,
                connections.UsesDevF04, token), ct, "sales");

    public Task<BusinessCommandOutcome> ReserveC2(ClaimsPrincipal principal, C2ReserveInput input, CancellationToken ct)
    {
        var key = C2Key(principal, input.CommandId);
        var request = new ReserveAStockCommand(key.ProducerId, key.CommandId, key.SourceNumber,
            input.OrderId, input.LineId, input.LocationId, input.Quantity);
        return ReserveAStockCore(principal, request, input.ConfirmSourceId, ct);
    }

    private async Task<BusinessCommandOutcome> ConfirmC2Core(SqlConnection db, SqlTransaction tx,
        string tenant, string actor, Guid command, Guid orderId, string sourceNumber, bool lots, bool pricing,
        CancellationToken ct)
    {
        D2PeerHttpTrace.MarkConfirmTransaction("draft_read_enter");
        var draft = await db.QuerySingleOrDefaultAsync<C2Draft>(Sql("""
            SELECT d.CustomerId,d.TripId,d.SelectionId FROM dbo.C2OrderDraft d WITH (UPDLOCK,HOLDLOCK)
            JOIN dbo.Customer c ON c.TenantId=d.TenantId AND c.Id=d.CustomerId AND c.IsActive=1
            WHERE d.TenantId=@Tenant AND d.Id=@OrderId
            """, new { Tenant = tenant, OrderId = orderId }, tx, ct));
        D2PeerHttpTrace.MarkConfirmTransaction("draft_read_returned");
        if (draft is null) return BusinessCommandOutcome.Rejected("C2_DRAFT_UNAVAILABLE");
        D2PeerHttpTrace.MarkConfirmTransaction("trip_read_enter");
        var trip = await FindTrip(db, tx, tenant, draft.TripId, ct);
        D2PeerHttpTrace.MarkConfirmTransaction("trip_read_returned");
        if (!IsPreparedTrip(trip))
            return BusinessCommandOutcome.Rejected("TRIP_NOT_PREPARED");
        if (!await IsCurrentC2Trip(db, tx, trip!, ct))
            return BusinessCommandOutcome.Rejected("TRIP_BUSINESS_DATE_MISMATCH");
        var scope = new { Tenant = tenant, OrderId = orderId, draft.CustomerId, draft.SelectionId, draft.TripId };
        D2PeerHttpTrace.MarkConfirmTransaction("selection_read_enter");
        var selected = await db.QuerySingleOrDefaultAsync<C2AddressSource>(Sql("""
            SELECT Payload,PayloadHash,ValidatorVersion,RegisteredId,RegisteredRevision
            FROM dbo.C1ShipToSelection WITH (UPDLOCK,HOLDLOCK)
            WHERE TenantId=@Tenant AND Id=@SelectionId AND CustomerId=@CustomerId
            """, scope, tx, ct));
        D2PeerHttpTrace.MarkConfirmTransaction("selection_read_returned");
        if (selected is null || selected.ValidatorVersion != 1 ||
            !CryptographicOperations.FixedTimeEquals(selected.PayloadHash, SHA256.HashData(Encoding.UTF8.GetBytes(selected.Payload))))
            return BusinessCommandOutcome.Rejected("C2_SHIP_TO_INVALID");
        D2PeerHttpTrace.MarkConfirmTransaction("selection_binding_enter");
        if (await db.ExecuteScalarAsync<int>(Sql("""
            SELECT (SELECT COUNT(*) FROM dbo.C2Confirmation WHERE TenantId=@Tenant AND SelectionId=@SelectionId)
                + (SELECT COUNT(*) FROM dbo.C4ShipToAmendment WHERE TenantId=@Tenant AND SelectionId=@SelectionId)
            """, scope, tx, ct)) != 0)
            return BusinessCommandOutcome.Rejected("C2_SHIP_TO_ALREADY_BOUND");
        if (selected.RegisteredId is Guid registeredId &&
            selected.RegisteredRevision != await db.ExecuteScalarAsync<int?>(Sql("""
                SELECT MAX(Revision) FROM dbo.C1RegisteredShipToRevision WITH (HOLDLOCK)
                WHERE TenantId=@Tenant AND CustomerId=@CustomerId AND RegisteredId=@RegisteredId
                """, new { Tenant = tenant, draft.CustomerId, RegisteredId = registeredId }, tx, ct)))
            return BusinessCommandOutcome.Rejected("C2_SHIP_TO_STALE");
        D2PeerHttpTrace.MarkConfirmTransaction("selection_binding_returned");
        var address = JsonSerializer.Deserialize<C1Address>(selected.Payload, C1Validation.Json);
        if (address is null || C1Validation.AddressPayload(address) != selected.Payload)
            return BusinessCommandOutcome.Rejected("C2_SHIP_TO_INVALID");

        D2PeerHttpTrace.MarkConfirmTransaction("lines_read_enter");
        var lines = (await db.QueryAsync<C2PreparedLine>(Sql($"""
            SELECT l.LineNumber,l.SkuId,l.BaseQuantity,l.BaseUom,k.BaseUom AS CurrentBaseUom,
                CONVERT(bit, CASE WHEN k.IsActive=1 {C2SaleSkuFilter} THEN 1 ELSE 0 END) AS IsSaleSku,k.Code AS SkuCode
            FROM dbo.C2OrderDraftLine l JOIN dbo.Sku k ON k.TenantId=l.TenantId AND k.Id=l.SkuId
            WHERE l.TenantId=@Tenant AND l.DraftId=@OrderId ORDER BY l.LineNumber
            """, scope, tx, ct))).AsList();
        D2PeerHttpTrace.MarkConfirmTransaction("lines_read_returned");
        if (lines.Count == 0 || lines.Any(l => !l.IsSaleSku))
            return BusinessCommandOutcome.Rejected("C2_SKU_INVALID");
        if (lines.Any(l => !string.Equals(l.BaseUom, l.CurrentBaseUom, StringComparison.Ordinal)))
            return BusinessCommandOutcome.Rejected("C2_BASE_UOM_CHANGED");

        var quantities = lots ? (await db.QueryAsync<F03Quantity>(Sql("""
            SELECT LineNumber,UomCode,EnteredQuantity,Factor,Step,BaseStep,LotTracked
            FROM dbo.F03DraftQuantity WHERE TenantId=@Tenant AND DraftId=@OrderId
            """, scope, tx, ct))).ToDictionary(row => row.LineNumber) : null;
        if (quantities is not null && lines.Any(line =>
            !quantities.TryGetValue(line.LineNumber, out var quantity) || quantity.BaseQuantity != line.BaseQuantity))
            return BusinessCommandOutcome.Rejected("F03_DRAFT_QUANTITY_INVALID");

        D2PeerHttpTrace.MarkConfirmTransaction("clock_enter");
        var now = DateTime.SpecifyKind(await db.ExecuteScalarAsync<DateTime>(Sql(
            $"SELECT {App02c6Clock.SqlUtcNow}", null, tx, ct)), DateTimeKind.Utc);
        D2PeerHttpTrace.MarkConfirmTransaction("clock_returned");
        var pricePlan = pricing ? await ApprovedPricePlan(db, tx, tenant, actor, draft.CustomerId, now, ct) : null;
        if (pricing && pricePlan is null) return BusinessCommandOutcome.Rejected("F04_PRICE_PLAN_REQUIRED");
        var allowedQuotes = pricePlan is null ? null : await ApprovedPlanQuotes(db, tx, tenant, pricePlan.Id, ct);
        var frozen = new List<C2FrozenLine>();
        foreach (var line in lines)
        {
            D2PeerHttpTrace.MarkConfirmTransaction("policy_read_enter");
            var policy = await db.QuerySingleOrDefaultAsync<C2CommercialPolicy>(Sql("""
                SELECT TOP(1) Id,Version,Decision,EffectiveFromUtc,EffectiveUntilUtc,Maker,Checker,
                    ApprovedAtUtc,EvidenceRef,UnitPrice,DiscountPerUnit,TaxRate,TermsDays,CreditCap,SellerTimeZone
                FROM dbo.C2CommercialPolicy WITH (HOLDLOCK)
                WHERE TenantId=@Tenant AND CustomerId=@CustomerId AND SkuId=@SkuId
                    AND EffectiveFromUtc<=@Now AND EvidenceRef NOT LIKE 'DEV-B-SALES-READY-01C:%'
                ORDER BY Version DESC
                """, C2ClockParameters(new { Tenant = tenant, draft.CustomerId, line.SkuId }, now), tx, ct));
            D2PeerHttpTrace.MarkConfirmTransaction("policy_read_returned");
            if (!ValidC2Policy(policy, actor, now))
                return BusinessCommandOutcome.Rejected("C2_POLICY_REQUIRED");
            var approved = policy! with
            {
                EffectiveFromUtc = DateTime.SpecifyKind(policy.EffectiveFromUtc, DateTimeKind.Utc),
                EffectiveUntilUtc = DateTime.SpecifyKind(policy.EffectiveUntilUtc, DateTimeKind.Utc),
                ApprovedAtUtc = DateTime.SpecifyKind(policy.ApprovedAtUtc!.Value, DateTimeKind.Utc)
            };
            decimal gross = 0;
            if (pricePlan is null)
            {
                decimal taxableUnit = (approved.UnitPrice!.Value - approved.DiscountPerUnit!.Value)
                    * (1 + approved.TaxRate!.Value);
                if (taxableUnit > 0 && line.BaseQuantity > 999999999999999.9999m / taxableUnit)
                    return BusinessCommandOutcome.Rejected("C2_CREDIT_CAP_EXCEEDED");
                gross = decimal.Round(taxableUnit * line.BaseQuantity, 4, MidpointRounding.AwayFromZero);
            }
            else if (approved.DiscountPerUnit != 0 || allowedQuotes?.Contains(approved.Id) != true)
                return BusinessCommandOutcome.Rejected("F04_PRICE_INVALID");
            string payload = JsonSerializer.Serialize(new
            {
                Seller = tenant, draft.CustomerId, line.SkuId, line.BaseUom, Factor = 1,
                Currency = pricePlan is null ? "SYNTHETIC_UNITLESS" : SyntheticVnd,
                InvoiceEligible = false, Policy = approved
            }, C1Validation.Json);
            frozen.Add(new(line, approved, payload, gross));
        }
        Dictionary<string, F04PricedLine>? prices = null;
        if (pricePlan is not null)
        {
            try
            {
                prices = F04Pricing.Calculate(frozen.Select(line => new F04PriceInput(line.Line.SkuCode,
                    line.Line.BaseQuantity, line.Policy.UnitPrice!.Value, line.Policy.TaxRate!.Value)).ToArray(),
                    pricePlan.OrderDiscount, pricePlan.TaxMode == "INCLUSIVE")
                    .ToDictionary(line => line.Sku, StringComparer.Ordinal);
            }
            catch (ArgumentException) { return BusinessCommandOutcome.Rejected("F04_PRICE_INVALID"); }
        }
        var first = frozen[0].Policy;
        if (frozen.Any(l => l.Policy.TermsDays != first.TermsDays || l.Policy.CreditCap != first.CreditCap))
            return BusinessCommandOutcome.Rejected("C2_POLICY_SCOPE_CONFLICT");
        if (frozen.Sum(l => prices?.GetValueOrDefault(l.Line.SkuCode)?.Gross ?? l.Gross) > first.CreditCap!.Value)
            return BusinessCommandOutcome.Rejected("C2_CREDIT_CAP_EXCEEDED");

        Guid shipTo = Guid.NewGuid();
        string street = string.Join(", ", address.Line, address.Locality, address.Region, address.Country);
        D2PeerHttpTrace.MarkConfirmTransaction("order_batch_enter");
        await db.ExecuteAsync(Sql("""
            INSERT dbo.ShipToSnapshot(Id,TenantId,CustomerId,DisplayName,Address,CapturedAtUtc)
            VALUES(@ShipTo,@Tenant,@CustomerId,@DisplayName,@Address,@Now);
            INSERT dbo.AOrder(Id,TenantId,OrderNumber,CustomerId,ShipToSnapshotId,TripId,BusinessDate,Status,ConfirmedAtUtc)
            VALUES(@OrderId,@Tenant,@OrderNumber,@CustomerId,@ShipTo,@TripId,
                CAST((@Now AT TIME ZONE 'UTC') AT TIME ZONE 'SE Asia Standard Time' AS date),N'CONFIRMED',@Now);
            """, C2ClockParameters(new
        {
            ShipTo = shipTo, Tenant = tenant, draft.CustomerId, DisplayName = address.Recipient, Address = street,
            OrderId = orderId, OrderNumber = $"A-{orderId:N}", draft.TripId
        }, now), tx, ct));
        D2PeerHttpTrace.MarkConfirmTransaction("order_batch_returned");
        D2PeerHttpTrace.MarkConfirmTransaction("source_enter");
        Guid confirm = await AddSource(db, tx, tenant, command, "A_CONFIRM", sourceNumber, actor, draft.CustomerId, draft.TripId, ct);
        D2PeerHttpTrace.MarkConfirmTransaction("source_returned");
        D2PeerHttpTrace.MarkConfirmTransaction("confirmation_insert_enter");
        await db.ExecuteAsync(Sql("""
            INSERT dbo.C2Confirmation(TenantId,OrderId,CustomerId,SelectionId,ShipToSnapshotId,ConfirmSourceId)
            VALUES(@Tenant,@OrderId,@CustomerId,@SelectionId,@ShipTo,@Confirm)
            """, new { Tenant = tenant, OrderId = orderId, draft.CustomerId, draft.SelectionId, ShipTo = shipTo, Confirm = confirm }, tx, ct));
        D2PeerHttpTrace.MarkConfirmTransaction("confirmation_insert_returned");
        foreach (var entry in frozen)
        {
            var line = entry.Line;
            var approved = entry.Policy;
            var quantity = quantities?.GetValueOrDefault(line.LineNumber);
            var price = prices?.GetValueOrDefault(line.SkuCode);
            Guid lineId = Guid.NewGuid();
            D2PeerHttpTrace.MarkConfirmTransaction("source_line_enter");
            Guid sourceLine = await AddLine(db, tx, tenant, confirm, line.LineNumber, line.SkuId, line.BaseQuantity, null, ct);
            D2PeerHttpTrace.MarkConfirmTransaction("source_line_returned");
            D2PeerHttpTrace.MarkConfirmTransaction("line_batch_enter");
            await db.ExecuteAsync(Sql("""
                INSERT dbo.AOrderLine(Id,TenantId,AOrderId,LineNumber,SkuId,BaseQuantity,UomCode,UomToBaseFactor,UnitPrice)
                VALUES(@LineId,@Tenant,@OrderId,@LineNumber,@SkuId,@BaseQuantity,@OrderUom,@OrderFactor,@UnitPrice);
                INSERT dbo.AConfirmedLineSnapshot(TenantId,AOrderLineId,AOrderId,TripId,CustomerId,
                    SkuId,ConfirmBusinessSourceId,ConfirmSourceLineId,ConfirmedBaseQuantity,UnitPriceSnapshot,TermsDaysSnapshot,ConfirmedAtUtc)
                VALUES(@Tenant,@LineId,@OrderId,@TripId,@CustomerId,@SkuId,@Confirm,@SourceLine,@BaseQuantity,@UnitPrice,@TermsDays,@Now);
                INSERT dbo.C2LinePolicy(TenantId,OrderLineId,PolicyId,PolicyVersion,SourceHash,PolicyPayload,BaseUom,GrossAmount)
                VALUES(@Tenant,@LineId,@PolicyId,@Version,@Hash,@Payload,@BaseUom,@Gross);
                """, C2ClockParameters(new
            {
                LineId = lineId, Tenant = tenant, OrderId = orderId, line.LineNumber, line.SkuId, line.BaseQuantity, line.BaseUom,
                OrderUom = quantity?.UomCode ?? line.BaseUom, OrderFactor = quantity?.Factor ?? 1m,
                approved.UnitPrice, draft.TripId, draft.CustomerId, Confirm = confirm, SourceLine = sourceLine,
                approved.TermsDays, PolicyId = approved.Id, approved.Version,
                Hash = SHA256.HashData(Encoding.UTF8.GetBytes(entry.Payload)), entry.Payload, Gross = price?.Gross ?? entry.Gross
            }, now), tx, ct));
            D2PeerHttpTrace.MarkConfirmTransaction("line_batch_returned");
            if (pricePlan is not null && price is not null)
                await RecordPriceLine(db, tx, tenant, lineId, pricePlan, price, approved, ct);
        }
        return BusinessCommandOutcome.Applied("C2_ORDER_CONFIRMED", confirm);
    }

    private static DynamicParameters C2ClockParameters(object fields, DateTime now)
    {
        var parameters = new DynamicParameters(fields);
        parameters.Add("Now", now, DbType.DateTime2);
        return parameters;
    }

    private static bool ValidC2Policy(C2CommercialPolicy? policy, string actor, DateTime now) =>
        policy is { Decision: "APPROVED", UnitPrice: >= 0, DiscountPerUnit: >= 0,
            TaxRate: >= 0 and <= 1, TermsDays: >= 0 and <= 365, CreditCap: >= 0, SellerTimeZone: SellerZone }
        && policy.DiscountPerUnit <= policy.UnitPrice && policy.EffectiveUntilUtc > now
        && policy.ApprovedAtUtc is DateTime approval && approval <= now
        && !string.IsNullOrWhiteSpace(policy.Maker) && !string.IsNullOrWhiteSpace(policy.Checker)
        && !string.Equals(policy.Maker.Trim(), policy.Checker.Trim(), StringComparison.OrdinalIgnoreCase)
        && !string.Equals(actor, policy.Checker.Trim(), StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(policy.EvidenceRef);
}
