using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class B01BCommandJourneyTests
{
    private enum ScratchDrift { SuccessorDestination, HistoricalReturn, ActiveHold }

    // Test-only, fixed fault arms. The fixture supplies the generated database
    // name/nonce; never accept a free-form target or arbitrary SQL. Keep every
    // FK/check constraint enabled and restore the immutable trigger inside the
    // same transaction, before the deliberately inconsistent row is visible
    // to a runtime connection. No repair or migration path in application code.
    private async Task InjectScratchDrift(SqlConnection db, SqlScratchFixture scratch, string tenant,
        ScratchDrift fault, Guid key, Guid first, Guid second, bool restore)
    {
        string name = tenant switch
        {
            "tenant-a" => scratch.TenantADb,
            "tenant-b" => scratch.TenantBDb,
            _ => throw new InvalidOperationException("Unknown scratch tenant.")
        };
        var connection = new SqlConnectionStringBuilder(db.ConnectionString);
        Assert.StartsWith(@"(localdb)\", connection.DataSource, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(scratch.SqlServer, connection.DataSource);
        Assert.Equal(name, db.Database);
        Assert.Equal(name, connection.InitialCatalog);
        Assert.Matches(@"\AFmcg_App00_[a-f0-9]{32}_[AB]\z", name);
        Assert.NotEqual(Guid.Empty, key);
        Assert.NotEqual(Guid.Empty, first);
        if (fault != ScratchDrift.ActiveHold) Assert.NotEqual(first, second);

        // Restore must also run if the test was canceled.
        CancellationToken token = restore ? CancellationToken.None : ct;
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(token);
        var scope = new { Tenant = tenant, Name = name, scratch.Nonce, Key = key, First = first, Second = second,
            Restore = restore, Old = restore ? 2 : 1, New = restore ? 1 : 2 };
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT CASE WHEN DB_NAME()=@Name AND
                (SELECT COUNT(*) FROM dbo.App00ScratchMarker WHERE Nonce=@Nonce)=1 AND
                (SELECT COUNT(*) FROM dbo.LocalDemoOwner WHERE RunId=@Nonce)=1 AND
                (SELECT COUNT(*) FROM dbo.AppTenantBinding WHERE TenantId=@Tenant)=1 THEN 1 ELSE 0 END
            """, scope, tx, cancellationToken: token)));
        string trigger = fault switch
        {
            ScratchDrift.SuccessorDestination => "TR_App05ASuccessor_Immutable",
            ScratchDrift.HistoricalReturn => "TR_App03LotUnload_Immutable",
            ScratchDrift.ActiveHold => "TR_F03LotHold_Immutable",
            _ => throw new InvalidOperationException("Unknown fault arm.")
        };
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM sys.triggers WHERE name=@Trigger AND is_disabled=0", new { Trigger = trigger }, tx, cancellationToken: token)));
        string sql = fault switch
        {
            ScratchDrift.SuccessorDestination => """
                DISABLE TRIGGER dbo.TR_App05ASuccessor_Immutable ON dbo.App05ASuccessor;
                UPDATE dbo.App05ASuccessor SET DestinationTripId=CASE WHEN @Restore=1 THEN @First ELSE @Second END
                WHERE TenantId=@Tenant AND BindingId=@Key
                    AND DestinationTripId=CASE WHEN @Restore=1 THEN @Second ELSE @First END
                    AND EXISTS(SELECT 1 FROM dbo.App05AHeldTransfer h
                        WHERE h.TenantId=@Tenant AND h.BindingId=@Key
                        AND NOT EXISTS(SELECT 1 FROM dbo.App05AHeldExecution e
                            WHERE e.TenantId=h.TenantId AND e.RightId=h.SuccessorRightId));
                IF @@ROWCOUNT<>1 THROW 51991,'B01B scratch binding scope mismatch.',1;
                ENABLE TRIGGER dbo.TR_App05ASuccessor_Immutable ON dbo.App05ASuccessor;
                """,
            ScratchDrift.HistoricalReturn => """
                DISABLE TRIGGER dbo.TR_App03LotUnload_Immutable ON dbo.App03LotUnload;
                UPDATE dbo.App03LotUnload SET Quantity=CASE WHEN LotId=@First THEN @Old ELSE @New END
                WHERE TenantId=@Tenant AND ManifestLineId=@Key AND (
                    (LotId=@First AND Quantity=@New) OR (LotId=@Second AND Quantity=@Old))
                    AND EXISTS(SELECT 1 FROM dbo.D3TripUnloadLine d WHERE d.TenantId=@Tenant
                        AND d.TripManifestLineId=@Key AND d.RightKind='B');
                IF @@ROWCOUNT<>2 THROW 51992,'B01B scratch return scope mismatch.',1;
                ENABLE TRIGGER dbo.TR_App03LotUnload_Immutable ON dbo.App03LotUnload;
                """,
            ScratchDrift.ActiveHold => """
                DISABLE TRIGGER dbo.TR_F03LotHold_Immutable ON dbo.F03LotHold;
                UPDATE dbo.F03LotHold SET Quantity=@New
                WHERE TenantId=@Tenant AND StockRightId=@Key AND LotId=@First AND Quantity=@Old
                    AND EXISTS(SELECT 1 FROM dbo.StockRight r WHERE r.TenantId=@Tenant AND r.Id=@Key
                        AND r.RightKind='B' AND r.Status='HELD' AND r.GrantedBaseQuantity=1
                        AND r.ConsumedBaseQuantity=0 AND r.ReleasedBaseQuantity=0)
                    AND NOT EXISTS(SELECT 1 FROM dbo.TripManifestLine m WHERE m.TenantId=@Tenant AND m.StockRightId=@Key);
                IF @@ROWCOUNT<>1 THROW 51993,'B01B scratch hold scope mismatch.',1;
                ENABLE TRIGGER dbo.TR_F03LotHold_Immutable ON dbo.F03LotHold;
                """,
            _ => throw new InvalidOperationException("Unknown fault arm.")
        };
        await db.ExecuteAsync(new CommandDefinition(sql, scope, tx, cancellationToken: token));
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM sys.triggers WHERE name=@Trigger AND is_disabled=0", new { Trigger = trigger }, tx, cancellationToken: token)));
        await tx.CommitAsync(token);
    }

    // Exclude command receipt tables: a valid rejection may be durable.
    // Compare ordered row images, not just counts, for all business evidence
    // affected by successor, opening, allocation, loading and D3 return.
    private async Task<string> DefensiveEffectDigest(string cs)
    {
        await using var db = new SqlConnection(cs);
        var rows = new List<string>();
        foreach (string table in new[] { "Trip", "AOrder", "AOrderLine", "StockRight", "StockPool", "AReservation", "BQuota",
            "BusinessSource", "BusinessSourceLine", "LedgerEffect", "PhysicalStockOpening", "PhysicalStockBalance",
            "PhysicalStockMovement", "TripManifest", "TripManifestLine", "F03LotHold", "F03LotLoad", "F03LotIssue",
            "App03LotUnload", "D3BQuotaRelease", "D3TripUnload", "D3TripUnloadLine", "SaleDelivery", "ReceivableOpenItem",
            "App05ASuccessor", "App05AHeldTransfer", "App05AHeldTransferLot", "App05AHeldExecution",
            "App05ASuccessorReserve", "App05TripClosure", "App05FollowUpAssignment", "F05ReturnCase", "F05ReturnStage" })
        {
            string key = await db.QuerySingleAsync<string>(new CommandDefinition("""
                SELECT STRING_AGG(QUOTENAME(c.name),',') WITHIN GROUP(ORDER BY ic.key_ordinal)
                FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
                JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
                WHERE i.object_id=OBJECT_ID(@Name) AND i.is_primary_key=1 AND ic.key_ordinal>0;
                """, new { Name = "dbo." + table }, cancellationToken: ct));
            Assert.False(string.IsNullOrWhiteSpace(key));
            string json = string.Concat(await db.QueryAsync<string>(new CommandDefinition(
                $"SELECT * FROM dbo.[{table}] ORDER BY {key} FOR JSON PATH, INCLUDE_NULL_VALUES",
                cancellationToken: ct)));
            rows.Add(table + ":" + json);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", rows))));
    }
}
