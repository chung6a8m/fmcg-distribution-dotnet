using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using FmcgDms.Api.Authentication;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

/// <summary>
/// APP-01C.2: one synthetic B sale+delivery+verified receipt+AR/COGS/stock/
/// entitlement transaction. No offline writes, real cash API, legal invoice,
/// tax/revenue accounting, A partial delivery or production authorization.
/// </summary>
public sealed partial class App01c2BPostingService(TenantConnections connections)
{
    private const decimal MaximumQuantity = 999999999999999.999m;
    private const decimal MaximumAmount = 999999999999999.9999m;
    private const string Kind = "B_SALE_DELIVERY";

    private static CommandDefinition Sql(string query, object? parameters, IDbTransaction tx, CancellationToken ct) =>
        new(query, parameters, tx, cancellationToken: ct);

    private static bool ValidKey(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max
        && string.Equals(value, value.Trim(), StringComparison.Ordinal)
        && !value.Any(char.IsControl);

    private static bool ValidQuantity(decimal value) =>
        value > 0 && value <= MaximumQuantity && decimal.Round(value, 3) == value;

    private static bool ValidMoney(decimal value) =>
        value > 0 && value <= MaximumAmount && decimal.Round(value, 4) == value;

    private sealed class ExistingCommand
    {
        public Guid Id { get; set; }
        public short PayloadHashVersion { get; set; }
        public byte[] PayloadHash { get; set; } = [];
        public string Status { get; set; } = "";
        public string OutcomeCode { get; set; } = "";
        public string? ReasonCode { get; set; }
    }

    private sealed class TripScope
    {
        public Guid VehicleLocationId { get; set; }
        public DateTime BusinessDate { get; set; }
        public string Status { get; set; } = "";
        public string VehicleKind { get; set; } = "";
        public bool VehicleActive { get; set; }
    }

    private sealed class ManifestRight
    {
        public Guid ManifestLineId { get; set; }
        public string SkuLabel { get; set; } = "";
        public Guid WarehouseLocationId { get; set; }
        public Guid VehicleLocationId { get; set; }
        public Guid LoadSourceLineId { get; set; }
        public Guid StockRightId { get; set; }
        public Guid SkuId { get; set; }
        public decimal LoadedBaseQuantity { get; set; }
        public decimal GrantedBaseQuantity { get; set; }
        public decimal ConsumedBaseQuantity { get; set; }
        public decimal ReleasedBaseQuantity { get; set; }
        public string RightStatus { get; set; } = "";
    }

    private sealed class Balance
    {
        public decimal OnHandBaseQuantity { get; set; }
        public decimal OnHandCostAmount { get; set; }
        public decimal SourceBaseQuantity { get; set; }
        public decimal SourceCostAmount { get; set; }
    }

    private sealed class VerifiedCash
    {
        public Guid TripId { get; set; }
        public Guid CustomerId { get; set; }
        public Guid ShipToSnapshotId { get; set; }
        public decimal VerifiedAmount { get; set; }
        public string PaymentMethod { get; set; } = "";
        public string VerificationStatus { get; set; } = "";
        public string? VerifiedBy { get; set; }
        public DateTime? VerifiedAtUtc { get; set; }
    }

    private sealed class CreditGrant
    {
        public Guid Id { get; set; }
        public Guid? ApprovalId { get; set; }
        public bool D1Source { get; set; }
        public decimal GrantedAmount { get; set; }
        public decimal ConsumedAmount { get; set; }
        public decimal ReleasedAmount { get; set; }
        public decimal RecordedConsumption { get; set; }
        public string Status { get; set; } = "";
        public bool Approved { get; set; }
    }

    private sealed record GrantUse(Guid GrantId, decimal Amount);

    /// <summary>
    /// A valid command identity has exactly one persisted outcome (including
    /// business rejections). SQL faults roll back the command row as well.
    /// Cross-kind idempotency shares APP-01A's persisted key and app-lock name.
    /// </summary>
    public Task<BusinessCommandOutcome> PostBSaleDeliveryReceiptAsync(
        ClaimsPrincipal principal, PostBSaleDeliveryReceiptCommand request, CancellationToken ct) =>
        PostSale(principal, request, null, ct);

    private async Task<BusinessCommandOutcome> PostSale(ClaimsPrincipal principal,
        PostBSaleDeliveryReceiptCommand request, D2PostingContext? d2, CancellationToken ct)
    {
        if (!ValidKey(request.ProducerId, 128) || !ValidKey(request.CommandId, 128)
            || !ValidKey(request.SourceNumber, 80))
            return BusinessCommandOutcome.Rejected("INVALID_COMMAND_IDENTITY");
        if (!principal.HasClaim("synthetic_role", "sales"))
            throw new UnauthorizedAccessException("Synthetic sales role required.");
        string tenant = SyntheticAuth.GetTenantId(principal);
        string actor = principal.FindFirst("actor_id")?.Value
            ?? throw new UnauthorizedAccessException("Validated actor identity required.");
        if (!ValidKey(actor, 128) || !string.Equals(actor, principal.FindFirst("sub")?.Value,
                StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Invalid actor identity.");
        if (d2 is { Field: true } && !string.Equals(request.ProducerId, actor, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The field command producer must match the current actor.");

        var fields = new List<(string Key, string Value)>
        {
            ("TripId", request.TripId.ToString("N")),
            ("CustomerId", request.CustomerId.ToString("N")),
            ("ShipToSnapshotId", request.ShipToSnapshotId.ToString("N")),
            ("TripManifestLineId", request.TripManifestLineId.ToString("N")),
            ("SkuId", request.SkuId.ToString("N")),
            ("BaseQuantity", CommandPayloadHash.Decimal(request.BaseQuantity)),
            ("UnitPrice", CommandPayloadHash.Decimal(request.UnitPrice)),
            ("ReceivedCashAmount", CommandPayloadHash.Decimal(request.ReceivedCashAmount)),
            ("VerificationEvidenceRef", request.VerificationEvidenceRef ?? "")
        };
        if (request.PendingBankEvidenceRef is not null)
            fields.Add(("PendingBankEvidenceRef", request.PendingBankEvidenceRef));
        if (request.CustomerCreditReservationId is Guid reservationId)
            fields.Add(("CustomerCreditReservationId", reservationId.ToString("N")));
        if (d2 is not null)
        {
            fields.Add(("SelectionId", d2.SelectionId.ToString("N")));
            fields.Add(("OutletId", d2.OutletId?.ToString("N") ?? ""));
            if (d2.AtomicCash is { } counted)
            {
                fields.Add(("Profile", "B01E3_W3A_ATOMIC_CASH_V1"));
                fields.Add(("CashCurrency", counted.Currency ?? ""));
                fields.Add(("CashCounted", counted.Counted ? "true" : "false"));
            }
            else if (d2.B01D) fields.Add(("Profile", "B01D_LOT_VND_V1"));
        }
        await using SqlConnection db = d2 is null
            ? await connections.OpenSyntheticScratchAsync(principal, ct)
            : await OpenD2(principal, ct);
        D2PeerHttpTrace.MarkSaleTransaction("connection_open", db);
        await using SqlTransaction tx =
            (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        D2PeerHttpTrace.MarkSaleTransaction("transaction_started");
        try
        {
            string key = "APP01A2:" + Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(tenant + "\0" + request.ProducerId + "\0" + request.CommandId)));
            bool mixedRuntime = d2 is not null && (connections.UsesApp02d3 || d2.Field);
            // Same receipt/load/lot domain order as the B01B warehouse commands.
            if (d2 is { B01D: true })
            {
                await App02a3Sql.RequireRole(db, tx, tenant, actor, "sales", ct);
                await LockAsync(db, tx, "APP03:GR:WRITE:" + tenant, ct);
            }
            if (mixedRuntime)
                await RequireD2Writer(db, tx, tenant, actor, request.TripId, ct);
            await LockAsync(db, tx, key, ct);
            if (d2 is not null)
            {
                if (mixedRuntime)
                    await LockAsync(db, tx, "APP01C:TRIP:" + tenant + ":" + request.TripId.ToString("N"), ct);
                else
                    await RequireD2Writer(db, tx, tenant, actor, request.TripId, ct);
                d2 = d2 with { D3Mode = await IsD3Trip(db, tx, tenant, request.TripId, ct), D3Runtime = connections.UsesApp02d3 };
            }

            string commandKind = d2 is null ? Kind : d2.Field ? "APP03_B_SALE_DELIVERY"
                : d2.D3Mode ? "APP02D3_B_SALE_DELIVERY" : "APP02D2_B_SALE_DELIVERY";
            byte[] hash = CommandPayloadHash.Compute(commandKind, tenant, actor, request.SourceNumber, fields.ToArray());
            var existing = await db.QuerySingleOrDefaultAsync<ExistingCommand>(Sql("""
                SELECT Id,PayloadHashVersion,PayloadHash,Status,OutcomeCode,ReasonCode
                FROM dbo.BusinessCommand WITH (UPDLOCK,HOLDLOCK)
                WHERE TenantId=@Tenant AND ProducerId=@Producer AND CommandId=@Command
                """, new { Tenant = tenant, Producer = request.ProducerId,
                    Command = request.CommandId }, tx, ct));
            if (existing is not null)
            {
                if (existing.PayloadHashVersion != CommandPayloadHash.Version
                    || !CryptographicOperations.FixedTimeEquals(existing.PayloadHash, hash))
                {
                    D2PeerHttpTrace.MarkSaleTransaction("rollback_enter");
                    await tx.RollbackAsync(ct);
                    D2PeerHttpTrace.MarkSaleTransaction("rollback_returned");
                    return BusinessCommandOutcome.Conflict();
                }
                if (existing.Status is not ("APPLIED" or "REJECTED"))
                    throw new InvalidOperationException("Persisted command is incomplete.");
                Guid? source = await db.QuerySingleOrDefaultAsync<Guid?>(Sql("""
                    SELECT Id FROM dbo.BusinessSource
                    WHERE TenantId=@Tenant AND BusinessCommandId=@Command
                    """, new { Tenant = tenant, Command = existing.Id }, tx, ct));
                D2PeerHttpTrace.MarkSaleTransaction("commit_enter");
                await tx.CommitAsync(ct);
                D2PeerHttpTrace.MarkSaleTransaction("commit_returned");
                return new BusinessCommandOutcome(existing.Status, existing.OutcomeCode,
                    existing.ReasonCode, true, source);
            }

            Guid commandId = Guid.NewGuid();
            await db.ExecuteAsync(Sql("""
                INSERT dbo.BusinessCommand(Id,TenantId,ProducerId,CommandId,
                    PayloadHashVersion,PayloadHash,ActorId,Status)
                VALUES(@Id,@Tenant,@Producer,@Command,@Version,@Hash,@Actor,N'RECEIVED')
                """, new { Id = commandId, Tenant = tenant, Producer = request.ProducerId,
                    Command = request.CommandId, Version = CommandPayloadHash.Version,
                    Hash = hash, Actor = actor }, tx, ct));

            if (d2 is not null)
                await db.ExecuteAsync(Sql("""
                    INSERT dbo.D2SaleCommandScope(TenantId,CommandRowId,TripId) VALUES(@Tenant,@Command,@Trip)
                    """, new { Tenant = tenant, Command = commandId, Trip = request.TripId }, tx, ct));
            D2PeerHttpTrace.MarkSaleTransaction("validate_enter");
            BusinessCommandOutcome result = await ValidateAndPost(db, tx, tenant, actor, commandId, request, d2, ct);
            D2PeerHttpTrace.MarkSaleTransaction("validate_returned");

            if (result.Status is not ("APPLIED" or "REJECTED"))
                throw new InvalidOperationException("Command cannot persist an incomplete outcome.");
            // Persist a W3A-specific outcome code for BOTH terminal statuses.
            // A payload hash alone cannot prove the original command's profile
            // during a read-only ID lookup, especially for rejected sales.
            if (d2?.AtomicCash is not null)
                result = new BusinessCommandOutcome(result.Status,
                    result.Status == "APPLIED" ? W3APostedCode : W3ARejectedCode,
                    result.ReasonCode, result.Replayed, result.SourceId);
            if (await db.ExecuteAsync(Sql($"""
                UPDATE dbo.BusinessCommand SET
                    Status=@Status,OutcomeCode=@Outcome,ReasonCode=@Reason,
                    CompletedAtUtc={(d2 is null ? "SYSUTCDATETIME()" : App02c6Clock.SqlUtcNow)}
                WHERE TenantId=@Tenant AND Id=@Id AND Status=N'RECEIVED'
                """, new { Tenant = tenant, Id = commandId, result.Status,
                    Outcome = result.OutcomeCode, Reason = result.ReasonCode }, tx, ct)) != 1)
                throw new InvalidOperationException("Command completion was not unique.");
            D2PeerHttpTrace.MarkSaleTransaction("commit_enter");
            await tx.CommitAsync(ct);
            D2PeerHttpTrace.MarkSaleTransaction("commit_returned");
            return result;
        }
        catch (Exception ex)
        {
            D2PeerHttpTrace.MarkSaleTransaction("fault", fault: ex);
            D2PeerHttpTrace.MarkSaleTransaction("rollback_enter");
            try
            {
                await tx.RollbackAsync(CancellationToken.None);
                D2PeerHttpTrace.MarkSaleTransaction("rollback_returned");
            }
            catch (InvalidOperationException rollback)
            {
                D2PeerHttpTrace.MarkSaleTransaction("rollback_not_confirmed", fault: rollback);
                /* SQL Server already rolled back. */
            }
            catch (Exception rollback)
            {
                D2PeerHttpTrace.MarkSaleTransaction("rollback_not_confirmed", fault: rollback);
                throw;
            }
            throw;
        }
    }

    private async Task<BusinessCommandOutcome> ValidateAndPost(SqlConnection db, SqlTransaction tx,
        string tenant, string actor, Guid commandId, PostBSaleDeliveryReceiptCommand request,
        D2PostingContext? d2, CancellationToken ct)
    {
        if (request.TripId == Guid.Empty || request.CustomerId == Guid.Empty
            || request.ShipToSnapshotId == Guid.Empty || request.TripManifestLineId == Guid.Empty
            || request.SkuId == Guid.Empty)
            return BusinessCommandOutcome.Rejected("INVALID_REFERENCE");
        // An atomic writer count is never an externally supplied, independently
        // VERIFIED witness. Other posting lanes must not consume this namespace.
        if (IsW3AReference(request.VerificationEvidenceRef) != (d2?.AtomicCash is not null))
            return BusinessCommandOutcome.Rejected("B01E3_W3A_EVIDENCE_SCOPE_INVALID");
        if (d2?.AtomicCash is { } writerCount &&
            (!d2.Field || !d2.B01D || !ValidW3ACashCount(
                request.ReceivedCashAmount, writerCount.Currency, writerCount.Counted)
             || request.PendingBankEvidenceRef is not null || request.CustomerCreditReservationId is not null))
            return BusinessCommandOutcome.Rejected("B01E3_W3A_CASH_COUNT_INVALID");
        if (request.PendingBankEvidenceRef is not null
            && (!ValidKey(request.PendingBankEvidenceRef, 128) || request.ReceivedCashAmount != 0
                || !string.IsNullOrEmpty(request.VerificationEvidenceRef) || request.CustomerCreditReservationId is not null))
            return BusinessCommandOutcome.Rejected("BANK_PENDING_INPUT_INVALID");
        if (request.PendingBankEvidenceRef is null && !ValidKey(request.VerificationEvidenceRef, 128))
            return BusinessCommandOutcome.Rejected("CASH_EVIDENCE_INVALID");
        if (d2 is { Field: true })
        {
            if (!string.Equals(request.ProducerId, actor, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("The field command producer must match the current actor.");
            if (!await db.ExecuteScalarAsync<bool>(Sql($"""
                SELECT CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM dbo.Trip WITH (HOLDLOCK)
                    WHERE TenantId=@Tenant AND Id=@TripId AND BusinessDate={App03FieldB.BusinessDate})
                    THEN 1 ELSE 0 END);
                """, new { Tenant = tenant, request.TripId }, tx, ct)))
                return BusinessCommandOutcome.Rejected("APP03_B_TRIP_DAY_CLOSED");
            if (request.PendingBankEvidenceRef is not null || request.CustomerCreditReservationId is not null
                || request.BaseQuantity != decimal.Truncate(request.BaseQuantity))
                return BusinessCommandOutcome.Rejected("APP03_B_UNSUPPORTED_INPUT");
            if (!d2.B01D && !await db.ExecuteScalarAsync<bool>(Sql($"""
                SELECT CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM dbo.Sku k WITH (HOLDLOCK)
                    WHERE k.TenantId=@Tenant AND k.Id=@SkuId AND k.IsActive=1 AND {App03FieldB.EligibleSku(connections.UsesApp03Settlement)})
                    THEN 1 ELSE 0 END);
                """, new { Tenant = tenant, request.SkuId }, tx, ct)))
                return BusinessCommandOutcome.Rejected("APP03_B_SKU_UNSUPPORTED");
            var price = d2.B01D
                ? await App01a2CommandService.ReadB01CPrice(db, tx, tenant, actor, request.CustomerId, request.SkuId, ct)
                : await App01a2CommandService.ReadFieldBPrice(db, tx, tenant, actor, request.CustomerId, request.SkuId, ct);
            if (price is null) return BusinessCommandOutcome.Rejected("APP03_B_PRICE_PLAN_REQUIRED");
            d2 = d2 with { FieldPrice = price };
            request = request with { UnitPrice = price.UnitPrice };
        }
        if (d2 is { D3Mode: true })
        {
            var price = await EffectiveD3Price(db, tx, tenant, request.TripId, request.SkuId, ct);
            if (price is null)
                return BusinessCommandOutcome.Rejected("D3_PRICE_PROFILE_INVALID");
            request = request with { UnitPrice = price.UnitPrice };
            d2 = d2 with { Price = price };
        }

        if (!ValidQuantity(request.BaseQuantity) || !ValidMoney(request.UnitPrice)
            || (request.PendingBankEvidenceRef is null && !ValidMoney(request.ReceivedCashAmount)))
            return BusinessCommandOutcome.Rejected("AMOUNT_OR_QUANTITY_INVALID");

        decimal payable;
        try { payable = checked(request.BaseQuantity * request.UnitPrice); }
        catch (OverflowException) { return BusinessCommandOutcome.Rejected("PAYABLE_OR_RECEIPT_INVALID"); }
        if (!ValidMoney(payable))
            return BusinessCommandOutcome.Rejected("PAYABLE_OR_RECEIPT_INVALID");
        if (d2 is { Field: true } && request.ReceivedCashAmount != payable)
            return BusinessCommandOutcome.Rejected("APP03_B_EXACT_CASH_REQUIRED");

        await LockAsync(db, tx, "APP01C:TRIP:" + tenant + ":" + request.TripId.ToString("N"), ct);
        return await PostAsync(db, tx, tenant, actor, commandId, request, payable, d2, ct);
    }

    private static async Task LockAsync(SqlConnection db, SqlTransaction tx,
        string key, CancellationToken ct)
    {
        int result = await db.ExecuteScalarAsync<int>(Sql("""
            DECLARE @r int;
            EXEC @r=sys.sp_getapplock @Resource=@Resource,
                @LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
            SELECT @r;
            """, new { Resource = key }, tx, ct));
        if (result < 0) throw new TimeoutException("Posting app-lock was not granted.");
    }

    private static async Task<BusinessCommandOutcome> PostAsync(
        SqlConnection db, SqlTransaction tx, string tenant, string actor,
        Guid commandId, PostBSaleDeliveryReceiptCommand request,
        decimal payable, D2PostingContext? d2, CancellationToken ct)
    {
        // Source identity is globally unique by tenant/kind/number; check it
        // before mutable quota/credit preflight so a reused source never gets
        // misreported as an ordinary stock or grant insufficiency.
        bool sourceUsed = await db.ExecuteScalarAsync<bool>(Sql("""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM dbo.BusinessSource WITH (UPDLOCK,HOLDLOCK)
                WHERE TenantId=@Tenant AND SourceKind=N'B_SALE_DELIVERY'
                    AND SourceNumber=@Number
            ) THEN 1 ELSE 0 END AS bit)
            """, new { Tenant = tenant, Number = request.SourceNumber }, tx, ct));
        if (sourceUsed)
            return BusinessCommandOutcome.Rejected("SOURCE_ALREADY_USED");

        var p = new
        {
            Tenant = tenant, Trip = request.TripId, Customer = request.CustomerId,
            ShipTo = request.ShipToSnapshotId, ManifestLine = request.TripManifestLineId,
            request.SkuId, Evidence = request.VerificationEvidenceRef, D2 = d2 is not null
        };
        var trip = await db.QuerySingleOrDefaultAsync<TripScope>(Sql("""
            SELECT t.VehicleLocationId,t.BusinessDate,t.Status,
                v.Kind AS VehicleKind,v.IsActive AS VehicleActive
            FROM dbo.Trip t WITH (UPDLOCK,HOLDLOCK)
            JOIN dbo.StockLocation v WITH (HOLDLOCK)
                ON v.TenantId=t.TenantId AND v.Id=t.VehicleLocationId
            WHERE t.TenantId=@Tenant AND t.Id=@Trip
            """, p, tx, ct));
        if (trip is null || trip.Status is not ("PREPARED" or "IN_PROGRESS")
            || trip.VehicleKind != "VEHICLE" || !trip.VehicleActive)
            return BusinessCommandOutcome.Rejected("TRIP_NOT_ELIGIBLE");

        bool customerSkuEligible = await db.ExecuteScalarAsync<bool>(Sql("""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM dbo.Customer c WITH (HOLDLOCK)
                JOIN dbo.ShipToSnapshot sh WITH (HOLDLOCK)
                    ON sh.TenantId=c.TenantId AND sh.CustomerId=c.Id
                JOIN dbo.Sku k WITH (HOLDLOCK) ON k.TenantId=c.TenantId
                    AND k.Id=@SkuId
                WHERE c.TenantId=@Tenant AND c.Id=@Customer AND sh.Id=@ShipTo
                    AND c.IsActive=1 AND k.IsActive=1 AND (@D2=0 OR k.BaseUom=N'EA')
            ) THEN 1 ELSE 0 END AS bit)
            """, p, tx, ct));
        if (!customerSkuEligible)
            return BusinessCommandOutcome.Rejected("CUSTOMER_SHIPTO_OR_SKU_NOT_ELIGIBLE");

        if (d2 is not null && !await MatchesD2Selection(db, tx, tenant, request, d2, ct))
            return BusinessCommandOutcome.Rejected("D2_SHIPTO_SELECTION_INVALID");

        // Ordinary W3A must consume a genuine, actor-owned W1 address binding
        // for this exact trip. The legacy D2 snapshot match alone does not
        // prove the immutable W1 command's actor, trip or request hash.
        if (d2?.AtomicCash is not null &&
            !await App02c1Service.HasB01E3W3AAddressProof(
                db, tx, tenant, actor, request.TripId, request.CustomerId,
                request.ShipToSnapshotId, d2.SelectionId, d2.OutletId, ct))
            return BusinessCommandOutcome.Rejected("B01E3_W3A_ADDRESS_PROVENANCE_INVALID");

        var right = await db.QuerySingleOrDefaultAsync<ManifestRight>(Sql($"""
            SELECT l.Id AS ManifestLineId,l.LoadSourceLineId,l.StockRightId,
                l.SkuId,l.WarehouseLocationId,l.VehicleLocationId,l.LoadedBaseQuantity,
                r.GrantedBaseQuantity,r.ConsumedBaseQuantity,r.ReleasedBaseQuantity,
                r.Status AS RightStatus
            FROM dbo.TripManifestLine l WITH (UPDLOCK,HOLDLOCK)
            JOIN dbo.TripManifest m WITH (HOLDLOCK)
                ON m.TenantId=l.TenantId AND m.Id=l.TripManifestId
                AND m.TripId=l.TripId AND m.Status=N'LOADED' AND m.IsC3=@D2 AND l.IsC3=@D2
            JOIN dbo.StockRight r WITH (UPDLOCK,HOLDLOCK)
                ON r.TenantId=l.TenantId AND r.Id=l.StockRightId
                AND r.TripId=l.TripId AND r.SkuId=l.SkuId AND r.RightKind='B'
            JOIN dbo.BQuota b WITH (HOLDLOCK)
                ON b.TenantId=r.TenantId AND b.StockRightId=r.Id
            JOIN dbo.BusinessSourceLine al WITH (HOLDLOCK)
                ON al.TenantId=r.TenantId AND al.Id=r.BusinessSourceLineId
                AND al.SkuId=l.SkuId AND al.BaseQuantity=r.GrantedBaseQuantity
            JOIN dbo.BusinessSource a WITH (HOLDLOCK)
                ON a.TenantId=al.TenantId AND a.Id=al.BusinessSourceId
                AND a.SourceKind=N'STOCK_ALLOC' AND a.TripId=l.TripId
            JOIN dbo.PhysicalStockMovement mv WITH (HOLDLOCK)
                ON mv.TenantId=l.TenantId AND mv.TripManifestLineId=l.Id
                AND mv.LoadSourceLineId=l.LoadSourceLineId
                AND mv.BaseQuantity=l.LoadedBaseQuantity
                AND mv.CostAmount=l.LoadedCostAmount
            WHERE l.TenantId=@Tenant AND l.Id=@ManifestLine AND l.TripId=@Trip
                AND l.SkuId=@SkuId AND l.RightKind='B'
                AND l.LoadSourceLineId IS NOT NULL AND l.LoadedBaseQuantity>0
                {(d2 is null ? "" : D2ManifestProof)}
            """, p, tx, ct));
        if (right is null)
            return BusinessCommandOutcome.Rejected("B_LOADED_RIGHT_NOT_FOUND");

        // Reconcile the mutable right counter with immutable source-backed
        // deliveries. Serializable predicate locks prevent a parallel oversale.
        decimal postedQty = await db.ExecuteScalarAsync<decimal>(Sql("""
            SELECT COALESCE(SUM(BaseQuantity),0)
            FROM dbo.SaleDelivery WITH (UPDLOCK,HOLDLOCK)
            WHERE TenantId=@Tenant AND TripManifestLineId=@ManifestLine
            """, p, tx, ct));
        decimal rightPosted = d2 is null ? postedQty : await db.ExecuteScalarAsync<decimal>(Sql("""
            SELECT COALESCE(SUM(BaseQuantity),0)
            FROM dbo.SaleDelivery WITH (UPDLOCK,HOLDLOCK)
            WHERE TenantId=@Tenant AND StockRightId=@Right AND RightKind='B'
            """, new { Tenant = tenant, Right = right.StockRightId }, tx, ct));
        if (rightPosted != right.ConsumedBaseQuantity)
            return BusinessCommandOutcome.Rejected("B_RIGHT_SOURCE_DRIFT");
        if (right.RightStatus != "HELD"
            || right.LoadedBaseQuantity - postedQty < request.BaseQuantity
            || right.GrantedBaseQuantity - right.ConsumedBaseQuantity
                - right.ReleasedBaseQuantity < request.BaseQuantity)
            return BusinessCommandOutcome.Rejected("B_QUOTA_INSUFFICIENT");

        B01DLotPick[]? lotPicks = null;
        if (d2 is { B01D: true })
        {
            lotPicks = await PlanB01DLotIssue(db, tx, tenant, request, right, trip, ct);
            if (lotPicks is null)
                return BusinessCommandOutcome.Rejected("B01D_LOT_SOURCE_OR_FEFO_INVALID");
        }

        var vehicle = await db.QuerySingleOrDefaultAsync<Balance>(Sql($"""
            SELECT b.OnHandBaseQuantity,b.OnHandCostAmount,
                o.BaseQuantity + COALESCE(loaded.Qty,0) - COALESCE(issued.Qty,0)
                    - COALESCE(unloaded.Qty,0)
                    AS SourceBaseQuantity,
                o.CostAmount + COALESCE(loaded.Cost,0) - COALESCE(issued.Cost,0)
                    - COALESCE(unloaded.Cost,0)
                    AS SourceCostAmount
            FROM dbo.PhysicalStockBalance b WITH (UPDLOCK,HOLDLOCK)
            JOIN dbo.PhysicalStockOpening o WITH (HOLDLOCK)
                ON o.TenantId=b.TenantId AND o.StockLocationId=b.StockLocationId
                AND o.SkuId=b.SkuId
            OUTER APPLY (
                SELECT SUM(mv.BaseQuantity) AS Qty,SUM(mv.CostAmount) AS Cost
                FROM dbo.PhysicalStockMovement mv WITH (HOLDLOCK)
                JOIN dbo.TripManifestLine l WITH (HOLDLOCK)
                    ON l.TenantId=mv.TenantId AND l.Id=mv.TripManifestLineId
                WHERE mv.TenantId=b.TenantId AND l.VehicleLocationId=b.StockLocationId
                    AND l.SkuId=b.SkuId
            ) loaded
            OUTER APPLY (
                SELECT SUM(i.BaseQuantity) AS Qty,SUM(i.CostAmount) AS Cost
                FROM dbo.DeliveryStockIssue i WITH (HOLDLOCK)
                JOIN dbo.TripManifestLine l WITH (HOLDLOCK)
                    ON l.TenantId=i.TenantId AND l.Id=i.TripManifestLineId
                WHERE i.TenantId=b.TenantId AND l.VehicleLocationId=b.StockLocationId
                    AND i.SkuId=b.SkuId
            ) issued
            -- Reused vehicles must subtract completed T6 unloads from the
            -- immutable opening + load - delivery source reconciliation.
            OUTER APPLY (
                SELECT SUM(returnLine.BaseQuantity) AS Qty,SUM(returnLine.CostAmount) AS Cost
                FROM (
                    SELECT ul.BaseQuantity,ul.CostAmount
                    FROM dbo.TripUnloadLine ul WITH (HOLDLOCK)
                    JOIN dbo.TripUnload u WITH (HOLDLOCK)
                        ON u.TenantId=ul.TenantId AND u.Id=ul.TripUnloadId
                    WHERE ul.TenantId=b.TenantId AND u.VehicleLocationId=b.StockLocationId
                        AND ul.SkuId=b.SkuId
                    {App02d3Runtime.VehicleReturns(d2?.D3Runtime == true)}
                ) returnLine
            ) unloaded
            WHERE b.TenantId=@Tenant AND b.StockLocationId=@Vehicle AND b.SkuId=@Sku
            """, new { Tenant = tenant, Vehicle = trip.VehicleLocationId,
                Sku = request.SkuId }, tx, ct));
        if (vehicle is null || vehicle.OnHandBaseQuantity < request.BaseQuantity
            || vehicle.OnHandCostAmount < 0)
            return BusinessCommandOutcome.Rejected("VEHICLE_STOCK_INSUFFICIENT");
        // A positive balance alone is not proof of stock. Reconcile the
        // mutable vehicle counter with immutable T0, loads and posted issues.
        // Both quantity and four-decimal custody cost must match exactly.
        if (vehicle.OnHandBaseQuantity != vehicle.SourceBaseQuantity
            || vehicle.OnHandCostAmount != vehicle.SourceCostAmount)
            return BusinessCommandOutcome.Rejected("VEHICLE_STOCK_SOURCE_DRIFT");
        decimal cost = request.BaseQuantity == vehicle.OnHandBaseQuantity
            ? vehicle.OnHandCostAmount
            : decimal.Round(vehicle.OnHandCostAmount / vehicle.OnHandBaseQuantity
                * request.BaseQuantity, 4, MidpointRounding.AwayFromZero);
        if (cost > vehicle.OnHandCostAmount) cost = vehicle.OnHandCostAmount;
        if (cost < 0 || cost > MaximumAmount)
            return BusinessCommandOutcome.Rejected("VEHICLE_COST_INVALID");

        DateTime? d2Now = d2 is null ? null : await db.ExecuteScalarAsync<DateTime>(
            Sql($"SELECT {App02c6Clock.SqlUtcNow}", null, tx, ct));
        if (d2?.AtomicCash is not null)
        {
            // Create the existing receipt-FK witness only after ALL stock, FEFO,
            // price, scope and exact-cash preflight has passed. The witness,
            // sale, delivery, receipt, ledger and command share one SQL tx.
            int existingEvidence = await db.ExecuteScalarAsync<int>(Sql("""
                SELECT COUNT(*) FROM dbo.VerifiedCashEvidence WITH (UPDLOCK,HOLDLOCK)
                WHERE TenantId=@Tenant AND EvidenceRef=@Evidence;
                """, new { Tenant = tenant, Evidence = request.VerificationEvidenceRef }, tx, ct));
            if (existingEvidence != 0)
                return BusinessCommandOutcome.Rejected("B01E3_W3A_EVIDENCE_ALREADY_EXISTS");
            if (d2Now is null)
                throw new InvalidOperationException("W3A requires the server-controlled business clock.");
            int inserted = await db.ExecuteAsync(Sql("""
                INSERT dbo.VerifiedCashEvidence(TenantId,EvidenceRef,TripId,CustomerId,
                    ShipToSnapshotId,PaymentMethod,VerificationStatus,VerifiedAmount,VerifiedBy,VerifiedAtUtc)
                VALUES(@Tenant,@Evidence,@Trip,@Customer,@ShipTo,'CASH','VERIFIED',@Amount,@Actor,@At);
                """, new { Tenant = tenant, Evidence = request.VerificationEvidenceRef,
                    Trip = request.TripId, Customer = request.CustomerId,
                    ShipTo = request.ShipToSnapshotId, Amount = request.ReceivedCashAmount,
                    Actor = actor, At = d2Now.Value }, tx, ct));
            if (inserted != 1)
                throw new InvalidOperationException("W3A writer count was not recorded exactly once.");
        }
        var (payment, rejection) = await ResolvePaymentAsync(db, tx, tenant, actor, request, payable,
            d2Now, d2?.AtomicCash is not null, ct);
        if (payment is null)
        {
            if (d2?.AtomicCash is not null)
                throw new InvalidOperationException("W3A atomic writer count failed receipt reconciliation: " + rejection);
            return BusinessCommandOutcome.Rejected(rejection!);
        }
        // Operational witness references are not interchangeable with the older
        // fixture witness namespace. Check original address, maker and checker
        // commands in this same posting transaction before applying any effects.
        if (App02c1Service.IsB01E3CashReference(request.VerificationEvidenceRef)
            && (d2 is not { B01D: true } || !await App02c1Service.HasB01E3CashProof(
                db, tx, tenant, actor, request.TripId, request.CustomerId, request.ShipToSnapshotId,
                d2.SelectionId, d2.OutletId, request.VerificationEvidenceRef, request.ReceivedCashAmount, ct)))
            return BusinessCommandOutcome.Rejected("B01E3_CASH_PROVENANCE_INVALID");
        decimal creditDue = payable - payment.TotalApplied;
        Guid? d2Approval = null;
        if (d2 is not null && creditDue > 0)
        {
            var (approvalId, error) = await EffectiveD2Approval(db, tx, tenant, request, ct);
            if (error is not null) return BusinessCommandOutcome.Rejected(error);
            d2Approval = approvalId;
        }
        List<CreditGrant> grants = d2 is not null && creditDue == 0 ? [] : (await db.QueryAsync<CreditGrant>(Sql($"""
            SELECT g.Id,g.ApprovalId,g.GrantedAmount,g.ConsumedAmount,g.ReleasedAmount,g.Status,
                {(d2 is null ? "CAST(0 AS bit)" : D2GrantProof)} AS D1Source,
                (SELECT COALESCE(SUM(c.ConsumedAmount),0)
                 FROM dbo.BGrantConsumption c WITH (HOLDLOCK)
                 WHERE c.TenantId=g.TenantId AND c.BCreditGrantId=g.Id)
                 AS RecordedConsumption,
                CAST(CASE WHEN a.Id IS NOT NULL
                        AND a.Decision=N'APPROVED' AND a.EvidenceRef IS NOT NULL
                        AND LEN(LTRIM(RTRIM(a.EvidenceRef)))>0
                        AND a.ProposedBy<>a.CheckedBy
                    THEN 1 ELSE 0 END AS bit) AS Approved
            FROM dbo.BCreditGrant g WITH (UPDLOCK,HOLDLOCK)
            LEFT JOIN dbo.CreditPolicyApproval a WITH (HOLDLOCK)
                ON a.TenantId=g.TenantId AND a.Id=g.ApprovalId
            WHERE g.TenantId=@Tenant AND g.TripId=@Trip
                AND g.CustomerId=@Customer AND g.ShipToSnapshotId=@ShipTo
                AND g.PoolCode=N'B' AND g.CurrencyUnit=N'SYNTHETIC_UNITLESS'
            ORDER BY g.Id
            """, p, tx, ct))).AsList();
        if (grants.Any(g => g.ConsumedAmount != g.RecordedConsumption))
            return BusinessCommandOutcome.Rejected("B_CREDIT_SOURCE_DRIFT");

        // Deterministically spend only the necessary residual AR, across
        // independent source grants; no held+AR double count.
        var uses = new List<GrantUse>();
        decimal uncovered = creditDue;
        foreach (var g in grants)
        {
            if (uncovered == 0) break;
            if (g.Status != "HELD" || !g.Approved
                || (d2 is not null && (!g.D1Source || g.ApprovalId != d2Approval || g.ReleasedAmount != 0))) continue;
            decimal remaining = g.GrantedAmount - g.ConsumedAmount - g.ReleasedAmount;
            if (remaining <= 0) continue;
            decimal spend = Math.Min(remaining, uncovered);
            uses.Add(new GrantUse(g.Id, spend));
            uncovered -= spend;
        }
        if (uncovered > 0)
            return BusinessCommandOutcome.Rejected("B_CREDIT_INSUFFICIENT");

        if (d2?.Preview is { } preview)
        {
            preview.Value = new D2SalePreview(payable, payment.CashReceived, payment.CashApplied,
                payment.CreditApplied, creditDue, payment.CreditIssued, cost, payment.PendingBank);
            return BusinessCommandOutcome.Applied("D2_PREVIEW_READY", Guid.Empty);
        }

        // All writes below are covered by the SAME explicit Serializable tx.
        Guid sourceId = Guid.NewGuid(), sourceLine = Guid.NewGuid();
        Guid deliveryId = Guid.NewGuid(), itemId = Guid.NewGuid(), receiptId = Guid.NewGuid();
        await db.ExecuteAsync(Sql($"""
            INSERT dbo.BusinessSource(Id,TenantId,BusinessCommandId,SourceKind,
                SourceNumber,ActorId,CustomerId,TripId,OccurredAtUtc,RecordedAtUtc)
            VALUES(@Id,@Tenant,@Command,N'B_SALE_DELIVERY',@Number,@Actor,
                @Customer,@Trip,COALESCE(@Now,SYSUTCDATETIME()),{App02c6Clock.SqlUtcNow});
            INSERT dbo.BusinessSourceLine(Id,TenantId,BusinessSourceId,LineNumber,
                SkuId,BaseQuantity,Amount)
            VALUES(@Line,@Tenant,@Id,1,@Sku,@Qty,@Payable);
            """, new { Id = sourceId, Line = sourceLine, Tenant = tenant,
                Command = commandId, Number = request.SourceNumber, Actor = actor,
                Customer = request.CustomerId, Trip = request.TripId,
                Sku = request.SkuId, Qty = request.BaseQuantity, Payable = payable, Now = d2Now }, tx, ct));

        if (await db.ExecuteAsync(Sql("""
            UPDATE dbo.StockRight SET ConsumedBaseQuantity=ConsumedBaseQuantity+@Qty,
                Status=CASE WHEN GrantedBaseQuantity=ConsumedBaseQuantity+ReleasedBaseQuantity+@Qty
                    THEN N'CONSUMED' ELSE N'HELD' END
            WHERE TenantId=@Tenant AND Id=@Right AND RightKind='B' AND Status=N'HELD'
                AND GrantedBaseQuantity-ConsumedBaseQuantity-ReleasedBaseQuantity>=@Qty;
            """, new { Tenant = tenant, Right = right.StockRightId,
                Qty = request.BaseQuantity }, tx, ct)) != 1)
            throw new InvalidOperationException("B right changed under lock.");

        if (await db.ExecuteAsync(Sql("""
            UPDATE dbo.PhysicalStockBalance SET
                OnHandBaseQuantity=OnHandBaseQuantity-@Qty,
                OnHandCostAmount=OnHandCostAmount-@Cost
            WHERE TenantId=@Tenant AND StockLocationId=@Vehicle AND SkuId=@Sku
                AND OnHandBaseQuantity>=@Qty AND OnHandCostAmount>=@Cost;
            """, new { Tenant = tenant, Vehicle = trip.VehicleLocationId,
                Sku = request.SkuId, Qty = request.BaseQuantity, Cost = cost }, tx, ct)) != 1)
            throw new InvalidOperationException("Vehicle custody changed under lock.");

        D2PeerHttpTrace.MarkSaleTransaction("delivery_batch_enter");
        await db.ExecuteAsync(Sql($"""
            INSERT dbo.SaleDelivery(Id,TenantId,TripId,CustomerId,ShipToSnapshotId,
                TripManifestLineId,LoadSourceLineId,StockRightId,RightKind,SkuId,
                BusinessSourceId,BusinessSourceKind,BusinessSourceLineId,
                BaseQuantity,PayableAmount,CostAmount,CostBasisVersion,BusinessDate,InvoiceEligible{(d2 is null ? "" : ",D2SelectionId")})
            VALUES(@Delivery,@Tenant,@Trip,@Customer,@ShipTo,@ManifestLine,
                @LoadLine,@Right,'B',@Sku,@Source,N'B_SALE_DELIVERY',@SourceLine,
                @Qty,@Payable,@Cost,N'SYNTHETIC_MA_V1',@Date,0{(d2 is null ? "" : ",@D2Selection")});
            INSERT dbo.DeliveryStockIssue(Id,TenantId,SaleDeliveryId,
                BusinessSourceLineId,TripManifestLineId,SkuId,BaseQuantity,CostAmount)
            VALUES(@Issue,@Tenant,@Delivery,@SourceLine,@ManifestLine,@Sku,@Qty,@Cost);
            INSERT dbo.ReceivableOpenItem(Id,TenantId,SaleDeliveryId,CustomerId,
                BusinessSourceLineId,RightKind,OriginalAmount,AppliedAmount)
            VALUES(@Item,@Tenant,@Delivery,@Customer,@SourceLine,'B',@Payable,0);
            """, new { Delivery = deliveryId, Issue = Guid.NewGuid(), Item = itemId,
                Tenant = tenant, Trip = request.TripId, Customer = request.CustomerId,
                ShipTo = request.ShipToSnapshotId, ManifestLine = right.ManifestLineId,
                LoadLine = right.LoadSourceLineId, Right = right.StockRightId,
                Sku = request.SkuId, Source = sourceId, SourceLine = sourceLine,
                Qty = request.BaseQuantity, Payable = payable, Cost = cost,
                Date = trip.BusinessDate, D2Selection = d2?.SelectionId }, tx, ct));
        D2PeerHttpTrace.MarkSaleTransaction("delivery_batch_returned");

        if (lotPicks is not null)
            await WriteB01DLotIssue(db, tx, tenant, deliveryId, lotPicks, ct);

        if (d2?.Price is { } price)
            await RecordD3Price(db, tx, tenant, deliveryId, request, price, ct);
        if (d2?.FieldPrice is { } fieldPrice)
            await db.ExecuteAsync(Sql("""
                INSERT dbo.App03BSalePricing(TenantId,SaleDeliveryId,PlanId,QuotePolicyId,Currency,UnitPrice,TaxAmount)
                VALUES(@Tenant,@Delivery,@PlanId,@QuotePolicyId,'VND',@UnitPrice,0)
                """, new { Tenant = tenant, Delivery = deliveryId, fieldPrice.PlanId, fieldPrice.QuotePolicyId,
                    fieldPrice.UnitPrice }, tx, ct));

        if (payment.CashReceived > 0)
        {
            await db.ExecuteAsync(Sql("""
                INSERT dbo.CashReceipt(Id,TenantId,SaleDeliveryId,TripId,CustomerId,
                    BusinessSourceLineId,VerificationEvidenceRef,ReceivedAmount,AppliedAmount,VerifiedAtUtc)
                VALUES(@Receipt,@Tenant,@Delivery,@Trip,@Customer,@SourceLine,
                    @Evidence,@CashReceived,0,@VerifiedAt);
                INSERT dbo.ReceiptAllocation(Id,TenantId,CashReceiptId,
                    ReceivableOpenItemId,CustomerId,AppliedAmount)
                VALUES(NEWID(),@Tenant,@Receipt,@Item,@Customer,@CashApplied);
                """, new { Receipt = receiptId, Tenant = tenant, Delivery = deliveryId, Trip = request.TripId,
                    Customer = request.CustomerId, SourceLine = sourceLine, Item = itemId,
                    Evidence = request.VerificationEvidenceRef, payment.CashReceived, payment.CashApplied,
                    VerifiedAt = payment.CashVerifiedAt }, tx, ct));
            if (await db.ExecuteAsync(Sql("""
                UPDATE dbo.CashReceipt SET AppliedAmount=AppliedAmount+@Cash
                WHERE TenantId=@Tenant AND Id=@Receipt AND ReceivedAmount-AppliedAmount>=@Cash;
                """, new { Tenant = tenant, Receipt = receiptId, Cash = payment.CashApplied }, tx, ct)) != 1)
                throw new InvalidOperationException("Receipt allocation counter changed.");
        }
        if (payment.TotalApplied > 0 && await db.ExecuteAsync(Sql("""
                UPDATE dbo.ReceivableOpenItem SET AppliedAmount=AppliedAmount+@Applied
                WHERE TenantId=@Tenant AND Id=@Item AND OutstandingAmount>=@Applied;
                """, new { Tenant = tenant, Item = itemId, Applied = payment.TotalApplied }, tx, ct)) != 1)
            throw new InvalidOperationException("AR allocation counter changed.");

        if (payment.IsExtended)
            await db.ExecuteAsync(Sql("""
                INSERT dbo.BLocalSalePayment(TenantId,SaleDeliveryId,PendingBankEvidenceRef,
                    CreditReservationId,CreditApplied,CreditIssued)
                VALUES(@Tenant,@Delivery,@Bank,@Reservation,@CreditApplied,@CreditIssued);
                """, new { Tenant = tenant, Delivery = deliveryId, Bank = request.PendingBankEvidenceRef,
                    Reservation = request.CustomerCreditReservationId, payment.CreditApplied, payment.CreditIssued }, tx, ct));

        foreach (var use in uses)
        {
            if (await db.ExecuteAsync(Sql("""
                UPDATE dbo.BCreditGrant SET ConsumedAmount=ConsumedAmount+@Amount,
                    Status=CASE WHEN GrantedAmount=ConsumedAmount+ReleasedAmount+@Amount
                        THEN N'CONSUMED' ELSE N'HELD' END
                WHERE TenantId=@Tenant AND Id=@Grant AND Status=N'HELD'
                    AND GrantedAmount-ConsumedAmount-ReleasedAmount>=@Amount;
                """, new { Tenant = tenant, Grant = use.GrantId, use.Amount }, tx, ct)) != 1)
                throw new InvalidOperationException("Credit grant changed under lock.");
            await db.ExecuteAsync(Sql("""
                INSERT dbo.BGrantConsumption(Id,TenantId,SaleDeliveryId,
                    BCreditGrantId,TripId,CustomerId,ShipToSnapshotId,ConsumedAmount)
                VALUES(@Id,@Tenant,@Delivery,@Grant,@Trip,@Customer,@ShipTo,@Amount);
                """, new { Id = Guid.NewGuid(), Tenant = tenant, Delivery = deliveryId,
                    Grant = use.GrantId, Trip = request.TripId, Customer = request.CustomerId,
                    ShipTo = request.ShipToSnapshotId, use.Amount }, tx, ct));
        }

        var effects = new List<PostingEffect>
        {
            new("PHYSICAL-OUT", "PHYSICAL_STOCK", -request.BaseQuantity, -cost,
                null, request.SkuId, trip.VehicleLocationId),
            new("COGS", "COGS", 0m, cost, null, request.SkuId, null),
            new("AR-GROSS", "AR", 0m, payable, request.CustomerId, null, null),
            new("RIGHT-B-USED", "RIGHT_B_CONSUMED", -request.BaseQuantity, 0m, null, request.SkuId, null)
        };
        if (payment.CashReceived > 0)
        {
            effects.Add(new("AR-CASH-ALLOC", "AR", 0m, -payment.CashApplied, request.CustomerId, null, null));
            effects.Add(new("CASH-CUSTODY", "CUSTODY", 0m, payment.CashReceived, request.CustomerId, null, null));
        }
        if (payment.CreditApplied > 0)
        {
            effects.Add(new("AR-CREDIT-ALLOC", "AR", 0m, -payment.CreditApplied, request.CustomerId, null, null));
            effects.Add(new("CUSTOMER-CREDIT-USED", "CUSTOMER_CREDIT", 0m, -payment.CreditApplied, request.CustomerId, null, null));
        }
        if (payment.CreditIssued > 0)
            effects.Add(new("CUSTOMER-CREDIT-ISSUED", "CUSTOMER_CREDIT", 0m, payment.CreditIssued, request.CustomerId, null, null));
        if (creditDue > 0)
            effects.Add(new("CREDIT-B-USED", "RIGHT_CREDIT_B_CONSUMED", 0m, -creditDue, request.CustomerId, null, null));
        foreach (var effect in effects)
            await AddEffectAsync(db, tx, tenant, sourceLine, effect, ct);

        // Compare physical/AR/cash/grant source aggregates with their mutable
        // counters *before* committing. A later APP-01C.4 oracle is independent.
        var posted = await db.QuerySingleAsync<PostingTotals>(Sql("""
            SELECT
                (SELECT COUNT(*) FROM dbo.DeliveryStockIssue
                    WHERE TenantId=@Tenant AND SaleDeliveryId=@Delivery) AS Issues,
                (SELECT COALESCE(SUM(AppliedAmount),0) FROM dbo.ReceiptAllocation
                    WHERE TenantId=@Tenant AND CashReceiptId=@Receipt
                        AND ReceivableOpenItemId=@Item) AS Allocated,
                (SELECT COALESCE(SUM(AppliedAmount),0) FROM dbo.CashReceipt
                    WHERE TenantId=@Tenant AND Id=@Receipt) AS ReceiptApplied,
                (SELECT AppliedAmount FROM dbo.ReceivableOpenItem
                    WHERE TenantId=@Tenant AND Id=@Item) AS ArApplied,
                (SELECT COALESCE(SUM(ConsumedAmount),0) FROM dbo.BGrantConsumption
                    WHERE TenantId=@Tenant AND SaleDeliveryId=@Delivery) AS CreditUsed,
                (SELECT COUNT(*) FROM dbo.LedgerEffect
                    WHERE TenantId=@Tenant AND BusinessSourceLineId=@SourceLine) AS EffectCount
            """, new { Tenant = tenant, Delivery = deliveryId, Receipt = receiptId,
                Item = itemId, SourceLine = sourceLine }, tx, ct));
        if (posted.Issues != 1 || posted.Allocated != payment.CashApplied
            || posted.ReceiptApplied != payment.CashApplied
            || posted.ArApplied != payment.TotalApplied
            || posted.CreditUsed != creditDue || posted.EffectCount != effects.Count)
            throw new InvalidOperationException("B source-ledger posting is incomplete.");

        return BusinessCommandOutcome.Applied(d2 is not null && payment.PendingBank
            ? "D2_BANK_PENDING_POSTED" : "B_SALE_DELIVERY_POSTED", sourceId);
    }

    private sealed record PostingEffect(string Key, string Kind,
        decimal Quantity, decimal Amount, Guid? Customer, Guid? Sku, Guid? Location);

    private sealed class PostingTotals
    {
        public int Issues { get; set; }
        public decimal Allocated { get; set; }
        public decimal ReceiptApplied { get; set; }
        public decimal ArApplied { get; set; }
        public decimal CreditUsed { get; set; }
        public int EffectCount { get; set; }
    }

    private static Task<int> AddEffectAsync(SqlConnection db, SqlTransaction tx,
        string tenant, Guid sourceLine, PostingEffect effect, CancellationToken ct) =>
        db.ExecuteAsync(Sql("""
            INSERT dbo.LedgerEffect(Id,TenantId,BusinessSourceLineId,EffectKey,
                LedgerKind,CustomerId,SkuId,StockLocationId,QuantityDelta,AmountDelta)
            VALUES(@Id,@Tenant,@Line,@Key,@Kind,@Customer,@Sku,@Location,@Qty,@Amount);
            """, new { Id = Guid.NewGuid(), Tenant = tenant, Line = sourceLine,
                effect.Key, effect.Kind, effect.Customer, effect.Sku,
                effect.Location, Qty = effect.Quantity, effect.Amount }, tx, ct));
}
