using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using Dapper;

namespace FmcgDms.Api.Persistence;

public sealed record App03ReceiptLineInput(Guid SkuId, string? Quantity, string? LotCode, string? Expiry, string? UnitCost);
public sealed record App03ReceiptInput(Guid CommandId, Guid WarehouseId, string? SourceNumber, string? Note,
    bool Confirmed, App03ReceiptLineInput?[]? Lines);
public sealed record App03ReceiptOutcome(int HttpStatus, string Code, Guid? Id = null, bool Replayed = false);
public sealed record App03ReceiptPair(Guid WarehouseId, string WarehouseCode, Guid SkuId, string SkuCode, string SkuName,
    string BaseUom, [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Step,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Quantity,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Value,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Allocated,
    bool ReceiveOnly);
public sealed record App03ReceiptCatalog(DateTime BusinessDate, DateTime AsOf, IReadOnlyList<App03ReceiptPair> Pairs);
public sealed record App03ReceiptHeader(Guid Id, string SourceNumber, string ActorId, Guid WarehouseId, string WarehouseCode,
    DateTime BusinessDate, string? Note, DateTime OccurredAtUtc,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Value, int LineCount);
public sealed record App03ReceiptLine(Guid SourceLineId, int LineNumber, Guid SkuId, string SkuCode, string BaseUom,
    string LotCode, DateTime Expiry,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Quantity,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal UnitCost,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal Amount,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal CurrentQuantity,
    [property: JsonNumberHandling(JsonNumberHandling.WriteAsString | JsonNumberHandling.AllowReadingFromString)] decimal CurrentValue);
public sealed record App03ReceiptDetail(App03ReceiptHeader Header, IReadOnlyList<App03ReceiptLine> Lines, DateTime AsOf);

public static class App03ReceiptPayload
{
    // The wire representation is deliberately independent of JSON serialization and locale.
    // Every nullable field is encoded as UTF-8 Base64 (null is "-"), in the order below.
    public static byte[] Hash(string tenant, string actor, App03ReceiptInput input)
    {
        List<string?> fields = ["APP03-GR-v1", tenant, actor, input.CommandId.ToString("D"),
            input.WarehouseId.ToString("D"), input.SourceNumber, input.Note, input.Confirmed ? "1" : "0",
            input.Lines?.Length.ToString(CultureInfo.InvariantCulture)];
        foreach (var line in input.Lines ?? [])
        {
            fields.Add(line?.SkuId.ToString("D"));
            fields.Add(line?.Quantity);
            fields.Add(line?.LotCode);
            fields.Add(line?.Expiry);
            fields.Add(line?.UnitCost);
        }
        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n",
            fields.Select(v => v is null ? "-" : Convert.ToBase64String(Encoding.UTF8.GetBytes(v))))));
    }
}

internal sealed partial class App02c1Service
{
    private const decimal ReceiptMaxQuantity = 999999999999999.999m;
    private const decimal ReceiptMaxValue = 999999999999999.9999m;
    private const string ReceiptKind = "GOODS_RECEIPT";
    private sealed record ReceiptCommand(Guid Id, short PayloadHashVersion, byte[] PayloadHash, string ActorId,
        string Status, string? OutcomeCode, string? ReasonCode, Guid? SourceId);
    private sealed record ReceiptLot(Guid Id, DateTime ExpiresOn);
    private sealed record PreparedReceiptLine(int Number, App03ReceiptPair Pair, string LotCode, Guid LotId,
        DateTime Expiry, bool NewLot, decimal Quantity, decimal UnitCost, decimal Amount);

    private Task<T> InReceiptSession<T>(ClaimsPrincipal user, Func<Session, Task<T>> run, CancellationToken ct)
    {
        if (!connections.UsesApp03BusinessDay) throw new UnauthorizedAccessException("APP-03 business day required.");
        return InSession(user, run, ct, role: "warehouse");
    }

    private string ReceiptPairsSql => $"""
        SELECT * FROM (
        SELECT l.Id AS WarehouseId,l.Code AS WarehouseCode,k.Id AS SkuId,k.Code AS SkuCode,k.Name AS SkuName,
            k.BaseUom,u.Step,b.OnHandBaseQuantity AS Quantity,b.OnHandCostAmount AS Value,p.AllocatedBaseQuantity AS Allocated,
            CAST(0 AS bit) AS ReceiveOnly
        FROM dbo.PhysicalStockBalance b
        JOIN dbo.StockPool p ON p.TenantId=b.TenantId AND p.StockLocationId=b.StockLocationId AND p.SkuId=b.SkuId
        JOIN dbo.StockLocation l ON l.TenantId=b.TenantId AND l.Id=b.StockLocationId
        JOIN dbo.Sku k ON k.TenantId=b.TenantId AND k.Id=b.SkuId
        JOIN dbo.F03Unit u ON u.TenantId=k.TenantId AND u.SkuId=k.Id AND u.UomCode=k.BaseUom COLLATE Latin1_General_100_BIN2 AND u.Factor=1
        WHERE b.TenantId=@Tenant AND l.Kind='WAREHOUSE' AND l.IsActive=1 AND k.IsActive=1
            AND p.OnHandBaseQuantity=b.OnHandBaseQuantity
            AND ((NOT EXISTS (SELECT 1 FROM dbo.App03ReceiptReadiness rx WHERE rx.TenantId=b.TenantId
                    AND (rx.LocationId=l.Id OR rx.SkuId=k.Id))
                AND EXISTS (SELECT 1 FROM dbo.F03LotOpening o JOIN dbo.F03Lot f
                    ON f.TenantId=o.TenantId AND f.Id=o.LotId
                    WHERE o.TenantId=b.TenantId AND o.LocationId=l.Id AND f.SkuId=k.Id))
                OR EXISTS (SELECT 1 FROM dbo.App03SalesStockReady sr
                    {App03SalesReadinessSql.CommittedTransitionJoins}
                    WHERE sr.TenantId=b.TenantId AND sr.LocationId=l.Id AND sr.SkuId=k.Id
                        AND CONVERT(varbinary(48),sr.BaseUom)=CONVERT(varbinary(48),u.UomCode) AND sr.BaseStep=u.Step))
            {(connections.UsesApp03Settlement ? " AND " + App03FieldB.NonGiftSku : "")}
        UNION ALL
        SELECT l.Id,l.Code,k.Id,k.Code,k.Name,r.BaseUom,r.BaseStep,b.OnHandBaseQuantity,b.OnHandCostAmount,
            CONVERT(decimal(18,3),0),CAST(1 AS bit)
        FROM dbo.App03ReceiptReadiness r
        JOIN dbo.PhysicalStockOpening o ON o.TenantId=r.TenantId AND o.StockLocationId=r.LocationId AND o.SkuId=r.SkuId
        JOIN dbo.PhysicalStockBalance b ON b.TenantId=r.TenantId AND b.StockLocationId=r.LocationId AND b.SkuId=r.SkuId
        JOIN dbo.StockLocation l ON l.TenantId=r.TenantId AND l.Id=r.LocationId
        JOIN dbo.Sku k ON k.TenantId=r.TenantId AND k.Id=r.SkuId
        WHERE r.TenantId=@Tenant AND l.Kind='WAREHOUSE' AND l.IsActive=0 AND k.IsActive=0
            AND CONVERT(varbinary(48),k.BaseUom)=CONVERT(varbinary(48),r.BaseUom)
            AND o.BaseQuantity=0 AND o.CostAmount=0
            AND o.SnapshotCode='GR-READY:'+REPLACE(LOWER(CONVERT(varchar(36),r.Id)),'-','')
            AND CONVERT(varchar(16),CONVERT(binary(8),l.RowVersion),2)=r.WarehouseVersion
            AND NOT EXISTS(SELECT 1 FROM dbo.StockPool p WHERE p.TenantId=r.TenantId
                AND p.StockLocationId=r.LocationId AND p.SkuId=r.SkuId)
            AND NOT EXISTS(SELECT 1 FROM dbo.StockRight z WHERE z.TenantId=r.TenantId
                AND z.StockLocationId=r.LocationId AND z.SkuId=r.SkuId)
            AND NOT EXISTS(SELECT 1 FROM dbo.F03Unit u WHERE u.TenantId=r.TenantId AND u.SkuId=r.SkuId)
        ) pairs WHERE 1=1
        """;

    public Task<App03ReceiptCatalog> ReceiptCatalog(ClaimsPrincipal user, CancellationToken ct) =>
        InReceiptSession(user, async s => new App03ReceiptCatalog(
            await s.Db.QuerySingleAsync<DateTime>(s.Sql($"SELECT {App03FieldB.BusinessDate}", null)),
            await s.Db.QuerySingleAsync<DateTime>(s.Sql($"SELECT {App02c6Clock.SqlUtcNow}", null)),
            (await s.Db.QueryAsync<App03ReceiptPair>(s.Sql(ReceiptPairsSql + " ORDER BY WarehouseCode,SkuCode", new { s.Tenant }))).AsList()), ct);

    private const string ReceiptHeaders = """
        SELECT h.SourceId AS Id,s.SourceNumber,s.ActorId,h.LocationId AS WarehouseId,w.Code AS WarehouseCode,
            h.BusinessDate,h.Note,s.OccurredAtUtc,CAST(SUM(d.Amount) AS decimal(28,4)) AS Value,COUNT(*) AS LineCount
        FROM dbo.App03GoodsReceipt h JOIN dbo.BusinessSource s ON s.TenantId=h.TenantId AND s.Id=h.SourceId
        JOIN dbo.StockLocation w ON w.TenantId=h.TenantId AND w.Id=h.LocationId
        JOIN dbo.App03GoodsReceiptLine d ON d.TenantId=h.TenantId AND d.SourceId=h.SourceId
        WHERE h.TenantId=@Tenant AND (@Id IS NULL OR h.SourceId=@Id)
        GROUP BY h.SourceId,s.SourceNumber,s.ActorId,h.LocationId,w.Code,h.BusinessDate,h.Note,s.OccurredAtUtc
        ORDER BY s.OccurredAtUtc DESC,h.SourceId
        """;

    public Task<IReadOnlyList<App03ReceiptHeader>> ReceiptHistory(ClaimsPrincipal user, CancellationToken ct) =>
        InReceiptSession<IReadOnlyList<App03ReceiptHeader>>(user, async s =>
            (await s.Db.QueryAsync<App03ReceiptHeader>(s.Sql(ReceiptHeaders, new { s.Tenant, Id = (Guid?)null }))).AsList(), ct);

    public Task<App03ReceiptDetail?> ReceiptDetail(ClaimsPrincipal user, Guid id, CancellationToken ct) =>
        InReceiptSession<App03ReceiptDetail?>(user, async s =>
        {
            var args = new { s.Tenant, Id = id };
            var header = await s.Db.QuerySingleOrDefaultAsync<App03ReceiptHeader>(s.Sql(ReceiptHeaders, args));
            if (header is null) return null;
            var lines = (await s.Db.QueryAsync<App03ReceiptLine>(s.Sql("""
                SELECT d.SourceLineId,d.LineNumber,d.SkuId,k.Code AS SkuCode,d.BaseUom,f.Code AS LotCode,
                    f.ExpiresOn AS Expiry,d.Quantity,d.UnitCost,d.Amount,b.OnHandBaseQuantity AS CurrentQuantity,
                    b.OnHandCostAmount AS CurrentValue
                FROM dbo.App03GoodsReceiptLine d
                JOIN dbo.Sku k ON k.TenantId=d.TenantId AND k.Id=d.SkuId
                JOIN dbo.F03Lot f ON f.TenantId=d.TenantId AND f.Id=d.LotId
                JOIN dbo.PhysicalStockBalance b ON b.TenantId=d.TenantId AND b.SkuId=d.SkuId AND b.StockLocationId=d.LocationId
                WHERE d.TenantId=@Tenant AND d.SourceId=@Id ORDER BY d.LineNumber
                """, args))).AsList();
            return new(header, lines, await s.Db.QuerySingleAsync<DateTime>(s.Sql($"SELECT {App02c6Clock.SqlUtcNow}", null)));
        }, ct);

    private static string ReceiptProducer(Session s) =>
        "APP03.GR." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s.Actor)));

    private static Task<ReceiptCommand?> FindReceiptCommand(Session s, Guid id) =>
        s.Db.QuerySingleOrDefaultAsync<ReceiptCommand>(s.Sql("""
            SELECT c.Id,c.PayloadHashVersion,c.PayloadHash,c.ActorId,c.Status,c.OutcomeCode,c.ReasonCode,h.SourceId
            FROM dbo.BusinessCommand c
            LEFT JOIN dbo.BusinessSource b ON b.TenantId=c.TenantId AND b.BusinessCommandId=c.Id AND b.SourceKind='GOODS_RECEIPT'
            LEFT JOIN dbo.App03GoodsReceipt h ON h.TenantId=b.TenantId AND h.SourceId=b.Id
            WHERE c.TenantId=@Tenant AND c.ProducerId=@Producer AND c.CommandId=@Command
            """, new { s.Tenant, Producer = ReceiptProducer(s), Command = id.ToString("N") }));

    private static App03ReceiptOutcome ReceiptReplay(Session s, ReceiptCommand stored, byte[] hash)
    {
        if (stored.ActorId != s.Actor || stored.PayloadHashVersion != 1 ||
            !CryptographicOperations.FixedTimeEquals(stored.PayloadHash, hash))
            return new(409, "COMMAND_PAYLOAD_CONFLICT");
        if (stored.Status == "APPLIED" && stored.SourceId.HasValue)
            return new(200, "APPLIED", stored.SourceId, true);
        if (stored.Status == "REJECTED" && stored.ReasonCode is not null)
            return new(stored.ReasonCode == "SOURCE_ALREADY_USED" ? 409 : 422, stored.ReasonCode, Replayed: true);
        throw new InvalidOperationException("Receipt outcome is not a committed terminal result.");
    }

    public Task<App03ReceiptOutcome?> ReceiptOutcome(ClaimsPrincipal user, Guid id, string? hash, CancellationToken ct) =>
        InReceiptSession<App03ReceiptOutcome?>(user, async s =>
        {
            if (hash is null || !Regex.IsMatch(hash, "^[0-9a-fA-F]{64}$"))
                return new(400, "PAYLOAD_HASH_REQUIRED");
            var old = await FindReceiptCommand(s, id);
            return old is null ? null : ReceiptReplay(s, old, Convert.FromHexString(hash));
        }, ct);

    public Task<App03ReceiptOutcome> PostReceipt(ClaimsPrincipal user, App03ReceiptInput input, CancellationToken ct) =>
        InReceiptSession(user, async s =>
        {
            if (input.CommandId == Guid.Empty) return new App03ReceiptOutcome(422, "COMMAND_ID_INVALID");
            var hash = App03ReceiptPayload.Hash(s.Tenant, s.Actor, input);
            await App02a3Sql.Lock(s.Db, s.Tx, "APP03:GR:WRITE:" + s.Tenant, s.Ct);
            // APP-05 Reserve takes STOCK-ALLOC before reading/writing BusinessCommand.
            // Match that order so receipt cannot hold a command key range while
            // waiting for Reserve's allocation lock. Reject malformed shapes without
            // acquiring resource locks; the normal durable rejection below is unchanged.
            Guid[] skus = input.WarehouseId != Guid.Empty && input.Lines is { Length: >= 1 and <= 100 }
                && input.Lines.All(l => l is not null && l.SkuId != Guid.Empty)
                ? input.Lines.Select(l => l!.SkuId).Distinct().Order().ToArray() : [];
            foreach (Guid sku in skus)
                await App01a2CommandService.LockStockAllocation(s.Db, s.Tx, s.Tenant, input.WarehouseId, sku, s.Ct);
            var old = await FindReceiptCommand(s, input.CommandId);
            if (old is not null) return ReceiptReplay(s, old, hash);

            Guid command = Guid.NewGuid();
            await s.Db.ExecuteAsync(s.Sql($"""
                INSERT dbo.BusinessCommand(Id,TenantId,ProducerId,CommandId,PayloadHashVersion,PayloadHash,ActorId,Status,SubmittedAtUtc)
                VALUES(@Id,@Tenant,@Producer,@Command,1,@Hash,@Actor,'RECEIVED',{App02c6Clock.SqlUtcNow});
                INSERT dbo.C2CommandScope(TenantId,CommandRowId,RoleCode,LoadTripId,DeliveryTripId,D1GrantTripId,IsD1Load)
                VALUES(@Tenant,@Id,'warehouse',NULL,NULL,NULL,0);
                """, new { Id = command, s.Tenant, Producer = ReceiptProducer(s), Command = input.CommandId.ToString("N"), Hash = hash, s.Actor }));
            async Task<App03ReceiptOutcome> Complete(string code, Guid? source = null)
            {
                bool applied = source.HasValue;
                await s.Db.ExecuteAsync(s.Sql($"""
                    UPDATE dbo.BusinessCommand SET Status=@Status,OutcomeCode=@OutcomeCode,ReasonCode=@ReasonCode,
                        CompletedAtUtc={App02c6Clock.SqlUtcNow}
                    WHERE TenantId=@Tenant AND Id=@Id
                    """, new { s.Tenant, Id = command, Status = applied ? "APPLIED" : "REJECTED",
                        OutcomeCode = applied ? "APPLIED" : "REJECTED", ReasonCode = applied ? null : code }));
                return new(applied ? 200 : code == "SOURCE_ALREADY_USED" ? 409 : 422, code, source);
            }

            string? number = ReceiptCode(input.SourceNumber, 80);
            string? note = input.Note?.Trim();
            if (number is null || note?.Length > 500 || input.WarehouseId == Guid.Empty ||
                !input.Confirmed || input.Lines is not { Length: >= 1 and <= 100 })
                return await Complete("RECEIPT_FIELDS_INVALID");
            if (await s.Db.ExecuteScalarAsync<int>(s.Sql("""
                SELECT COUNT(*) FROM dbo.BusinessSource WITH (UPDLOCK,HOLDLOCK)
                WHERE TenantId=@Tenant AND SourceKind='GOODS_RECEIPT' AND SourceNumber=@Number
                """, new { s.Tenant, Number = number })) != 0)
                return await Complete("SOURCE_ALREADY_USED");
            if (input.Lines.Any(l => l is null || l.SkuId == Guid.Empty))
                return await Complete("RECEIPT_LINE_INVALID");

            foreach (Guid sku in skus)
                await App02a3Sql.Lock(s.Db, s.Tx, $"DEVF03:RESERVE:{sku:N}:{input.WarehouseId:N}", s.Ct);

            // C3 takes physical balance then pool in SKU order. Retain that order.
            var pairs = new Dictionary<Guid, App03ReceiptPair>();
            foreach (Guid sku in skus)
            {
                var args = new { s.Tenant, Location = input.WarehouseId, Sku = sku };
                await s.Db.ExecuteScalarAsync<int>(s.Sql("""
                    SELECT COUNT(*) FROM dbo.PhysicalStockBalance WITH (UPDLOCK,HOLDLOCK)
                    WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku
                    """, args));
                await s.Db.ExecuteScalarAsync<int>(s.Sql("""
                    SELECT COUNT(*) FROM dbo.StockPool WITH (UPDLOCK,HOLDLOCK)
                    WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku
                    """, args));
                var pair = await s.Db.QuerySingleOrDefaultAsync<App03ReceiptPair>(s.Sql(
                    ReceiptPairsSql + " AND WarehouseId=@Location AND SkuId=@Sku", args));
                if (pair is null) return await Complete("RECEIPT_PAIR_NOT_READY");
                pairs.Add(sku, pair);
            }
            var date = await s.Db.QuerySingleAsync<DateTime>(s.Sql($"SELECT {App03FieldB.BusinessDate}", null));
            var prepared = new List<PreparedReceiptLine>();
            var seen = new HashSet<(Guid, string)>();
            decimal total = 0;
            foreach (var item in input.Lines)
            {
                var line = item!;
                var pair = pairs[line.SkuId];
                var lotCode = ReceiptCode(line.LotCode, 64);
                if (lotCode is null || !seen.Add((line.SkuId, lotCode)) ||
                    !TryReceiptDecimal(line.Quantity, 3, ReceiptMaxQuantity, out decimal quantity) ||
                    quantity % pair.Step != 0 ||
                    !TryReceiptDecimal(line.UnitCost, 0, ReceiptMaxValue, out decimal price) ||
                    price > ReceiptMaxValue / quantity ||
                    !DateTime.TryParseExact(line.Expiry, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry) ||
                    expiry < date)
                    return await Complete("RECEIPT_LINE_INVALID");
                decimal amount = quantity * price;
                if (amount > ReceiptMaxValue || amount != decimal.Truncate(amount) || total > ReceiptMaxValue - amount)
                    return await Complete("RECEIPT_VALUE_INVALID");
                total += amount;
                var existing = await s.Db.QuerySingleOrDefaultAsync<ReceiptLot>(s.Sql("""
                    SELECT Id,ExpiresOn FROM dbo.F03Lot WITH (UPDLOCK,HOLDLOCK)
                    WHERE TenantId=@Tenant AND SkuId=@SkuId AND Code=@Code
                    """, new { s.Tenant, line.SkuId, Code = lotCode }));
                if (existing is not null && existing.ExpiresOn != expiry)
                    return await Complete("LOT_EXPIRY_CONFLICT");
                prepared.Add(new(prepared.Count + 1, pair, lotCode, existing?.Id ?? Guid.NewGuid(), expiry,
                    existing is null, quantity, price, amount));
            }
            var groups = prepared.GroupBy(l => l.Pair.SkuId).OrderBy(g => g.Key).ToArray();
            foreach (var group in groups)
            {
                var pair = pairs[group.Key];
                if (pair.Quantity > ReceiptMaxQuantity - group.Sum(l => l.Quantity) ||
                    pair.Value > ReceiptMaxValue - group.Sum(l => l.Amount))
                    return await Complete("RECEIPT_STOCK_OVERFLOW");
            }

            // No source, lot, effect or balance mutation occurs until all lines pass validation.
            Guid source = Guid.NewGuid();
            await s.Db.ExecuteAsync(s.Sql($"""
                INSERT dbo.BusinessSource(Id,TenantId,BusinessCommandId,SourceKind,SourceNumber,ActorId,CustomerId,TripId,OccurredAtUtc,RecordedAtUtc)
                VALUES(@Source,@Tenant,@Command,'GOODS_RECEIPT',@Number,@Actor,NULL,NULL,{App02c6Clock.SqlUtcNow},{App02c6Clock.SqlUtcNow});
                INSERT dbo.App03GoodsReceipt(TenantId,SourceId,LocationId,BusinessDate,Note)
                VALUES(@Tenant,@Source,@Location,@Date,@Note);
                """, new { Source = source, s.Tenant, Command = command, Number = number, s.Actor, Location = input.WarehouseId, Date = date, Note = note }));
            foreach (var line in prepared)
            {
                var args = new { s.Tenant, Source = source, Line = Guid.NewGuid(), Effect = Guid.NewGuid(),
                    line.Number, line.Pair.SkuId, Location = input.WarehouseId, line.LotId, line.LotCode,
                    line.Expiry, line.Pair.BaseUom, line.Pair.Step, line.Quantity, line.UnitCost, line.Amount };
                if (line.NewLot)
                    await s.Db.ExecuteAsync(s.Sql("""
                        INSERT dbo.F03Lot(TenantId,Id,SkuId,Code,ExpiresOn) VALUES(@Tenant,@LotId,@SkuId,@LotCode,@Expiry)
                        """, args));
                await s.Db.ExecuteAsync(s.Sql("""
                    INSERT dbo.BusinessSourceLine(Id,TenantId,BusinessSourceId,LineNumber,SkuId,BaseQuantity,Amount)
                    VALUES(@Line,@Tenant,@Source,@Number,@SkuId,@Quantity,@Amount);
                    INSERT dbo.App03GoodsReceiptLine(TenantId,SourceId,SourceLineId,LineNumber,SkuId,LocationId,LotId,BaseUom,BaseStep,Quantity,UnitCost,Amount)
                    VALUES(@Tenant,@Source,@Line,@Number,@SkuId,@Location,@LotId,@BaseUom,@Step,@Quantity,@UnitCost,@Amount);
                    INSERT dbo.LedgerEffect(Id,TenantId,BusinessSourceLineId,EffectKey,LedgerKind,CustomerId,SkuId,StockLocationId,QuantityDelta,AmountDelta)
                    VALUES(@Effect,@Tenant,@Line,'RECEIPT-IN','PHYSICAL_STOCK',NULL,@SkuId,@Location,@Quantity,@Amount);
                    """, args));
            }
            foreach (var group in groups)
            {
                var args = new { s.Tenant, Location = input.WarehouseId, Sku = group.Key,
                    Quantity = group.Sum(l => l.Quantity), Amount = group.Sum(l => l.Amount) };
                if (await s.Db.ExecuteAsync(s.Sql("""
                    UPDATE dbo.PhysicalStockBalance SET OnHandBaseQuantity=OnHandBaseQuantity+@Quantity,
                        OnHandCostAmount=OnHandCostAmount+@Amount
                    WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku
                    """, args)) != 1)
                    throw new InvalidOperationException("Receipt physical stock row disappeared.");
                if (!pairs[group.Key].ReceiveOnly &&
                    await s.Db.ExecuteAsync(s.Sql("""
                    UPDATE dbo.StockPool SET OnHandBaseQuantity=OnHandBaseQuantity+@Quantity
                    WHERE TenantId=@Tenant AND StockLocationId=@Location AND SkuId=@Sku
                    """, args)) != 1)
                    throw new InvalidOperationException("Receipt allocation pool row disappeared.");
            }
            return await Complete("APPLIED", source);
        }, ct);

    private static string? ReceiptCode(string? value, int limit)
    {
        string? normalized = value?.Trim().ToUpperInvariant();
        return normalized is not null && normalized.Length <= limit &&
            Regex.IsMatch(normalized, @"\A[A-Z0-9][A-Z0-9_-]*\z") ? normalized : null;
    }

    private static bool TryReceiptDecimal(string? text, int scale, decimal max, out decimal value)
    {
        value = 0;
        return text is not null && text.Length <= 24 &&
            Regex.IsMatch(text, scale == 0 ? @"\A[0-9]+\z" : @"\A[0-9]+(\.[0-9]{1,3})?\z") &&
            decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) &&
            value > 0 && value <= max;
    }
}

internal static class App03GoodsReceiptRoutes
{
    internal static void Map(RouteGroupBuilder app03)
    {
        var routes = app03.MapGroup("/goods-receipts").RequireAuthorization("SyntheticWarehouse");
        routes.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
        routes.MapGet("/readiness", async (ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            Results.Ok(await service.ReceiptReadinessCatalog(user, ct)));
        routes.MapPost("/readiness", async (App03PrepareReceipt input, ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
        {
            var result = await service.PrepareReceipt(user, input, ct);
            return Results.Json(result, statusCode: result.HttpStatus);
        });
        routes.MapGet("/sales-readiness", async (ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            Results.Ok(await service.SalesReadinessCatalog(user, ct)));
        routes.MapPost("/sales-readiness", async (App03PromoteSalesStock input, ClaimsPrincipal user,
            App02c1Service service, CancellationToken ct) =>
        {
            var outcome = await service.PromoteSalesStock(user, input, ct);
            return Results.Json(outcome, statusCode: outcome.HttpStatus);
        });
        routes.MapGet("/catalog", async (ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            Results.Ok(await service.ReceiptCatalog(user, ct)));
        routes.MapGet("", async (ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            Results.Ok(await service.ReceiptHistory(user, ct)));
        routes.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
            await service.ReceiptDetail(user, id, ct) is { } result ? Results.Ok(result) : Results.NotFound());
        routes.MapPost("/post", async (App03ReceiptInput input, ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
        {
            var result = await service.PostReceipt(user, input, ct);
            return Results.Json(result, statusCode: result.HttpStatus);
        });
        routes.MapGet("/commands/{id:guid}", async (Guid id, string? hash, ClaimsPrincipal user, App02c1Service service, CancellationToken ct) =>
        {
            var result = await service.ReceiptOutcome(user, id, hash, ct);
            return result is null ? Results.NotFound() : Results.Json(result, statusCode: result.HttpStatus == 400 || result.Code == "COMMAND_PAYLOAD_CONFLICT" ? result.HttpStatus : 200);
        });
    }
}
