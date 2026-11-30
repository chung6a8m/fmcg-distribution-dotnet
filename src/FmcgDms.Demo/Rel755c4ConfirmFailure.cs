using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// One bounded read-only point-in-time observation. Missing rows while the original
// request may still be running are not proof of rollback or final outcome.
internal static class Rel755c4ConfirmFailure
{
    internal static async Task Capture(string output, string source, DemoRun run,
        D2PeerWitness.Ticket ticket, string actor, C2ConfirmInput input)
    {
        var startedUtc = DateTimeOffset.UtcNow;
        string status = "UNAVAILABLE", stage = "guard";
        int? sqlNumber = null;
        object? observed = null;
        try
        {
            if (!D2PeerWitness.EarlyEnabled || ticket.Route != "C2_CONFIRM" ||
                ticket.Tenant is not ("tenant-a" or "tenant-b")) return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var ct = deadline.Token;
            var settings = new SqlConnectionStringBuilder(run.Connection(ticket.Tenant))
            { ConnectTimeout = 2, ConnectRetryCount = 0, Pooling = false, ApplicationName = "DEV confirm failure reader" };
            await using var db = new SqlConnection(settings.ConnectionString);
            stage = "open";
            await db.OpenAsync(ct);
            stage = "ownership";
            var identity = new { name = run.Name(ticket.Tenant), id = run.Id, tenant = ticket.Tenant };
            if (await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT CASE WHEN DB_NAME()=@name
                    AND (SELECT COUNT(*) FROM dbo.LocalDemoOwner o JOIN dbo.App00ScratchMarker m ON m.Nonce=o.RunId WHERE o.RunId=@id)=1
                    AND (SELECT COUNT(*) FROM dbo.AppTenantBinding WHERE Slot=1 AND TenantId=@tenant)=1
                    THEN 1 ELSE 0 END
                """, identity, commandTimeout: 1, cancellationToken: ct)) != 1) throw new InvalidOperationException();
            stage = "read-only";
            await db.ExecuteAsync(new CommandDefinition("EXECUTE AS USER = 'App02C6SqlOracle';",
                commandTimeout: 1, cancellationToken: ct));
            if (await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT IIF(USER_NAME()='App02C6SqlOracle' AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','SELECT')=1 AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','INSERT')=0 AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','UPDATE')=0 AND
                    HAS_PERMS_BY_NAME('dbo','SCHEMA','DELETE')=0,1,0)
                """, commandTimeout: 1, cancellationToken: ct)) != 1) throw new InvalidOperationException();
            stage = "snapshot";
            string producer = "C2-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actor)));
            var args = new { tenant = ticket.Tenant, producer, command = input.CommandId.ToString("N"), order = input.OrderId };
            observed = await db.QuerySingleAsync(new CommandDefinition("""
                SELECT
                    (SELECT COUNT(*) FROM dbo.BusinessCommand WHERE TenantId=@tenant AND ProducerId=@producer AND CommandId=@command) AS commandCount,
                    (SELECT MAX(Status) FROM dbo.BusinessCommand WHERE TenantId=@tenant AND ProducerId=@producer AND CommandId=@command) AS commandStatus,
                    (SELECT COUNT(*) FROM dbo.BusinessSource s JOIN dbo.BusinessCommand c ON c.TenantId=s.TenantId AND c.Id=s.BusinessCommandId
                        WHERE c.TenantId=@tenant AND c.ProducerId=@producer AND c.CommandId=@command) AS sourceCount,
                    (SELECT COUNT(*) FROM dbo.C2Confirmation WHERE TenantId=@tenant AND OrderId=@order) AS confirmationCount,
                    (SELECT COUNT(*) FROM dbo.AOrder WHERE TenantId=@tenant AND Id=@order) AS orderCount,
                    (SELECT COUNT(*) FROM dbo.AConfirmedLineSnapshot WHERE TenantId=@tenant AND AOrderId=@order) AS frozenLineCount,
                    (SELECT COUNT(*) FROM dbo.LedgerEffect e JOIN dbo.BusinessSourceLine l ON l.TenantId=e.TenantId AND l.Id=e.BusinessSourceLineId
                        JOIN dbo.BusinessSource s ON s.TenantId=l.TenantId AND s.Id=l.BusinessSourceId
                        JOIN dbo.BusinessCommand c ON c.TenantId=s.TenantId AND c.Id=s.BusinessCommandId
                        WHERE c.TenantId=@tenant AND c.ProducerId=@producer AND c.CommandId=@command) AS ledgerCount
                """, args, commandTimeout: 1, cancellationToken: ct));
            status = "OBSERVED_POINT_IN_TIME";
        }
        catch (SqlException ex) { sqlNumber = ex.Number; }
        catch { /* Original failure always wins. */ }
        finally
        {
            try
            {
                using var file = File.Open(Path.Combine(output, $"rel755c4-confirm-{ticket.Id}-failure.json"), FileMode.CreateNew);
                JsonSerializer.Serialize(file, new { schema = "REL755C4_CONFIRM_FAILURE_V1", source, runId = run.Id,
                    id = ticket.Id, tenant = ticket.Tenant, commandId = input.CommandId, orderId = input.OrderId,
                    status, stage, sqlNumber, startedUtc, endedUtc = DateTimeOffset.UtcNow, observed,
                    disposition = "POINT_IN_TIME_NOT_FINAL_OUTCOME" });
            }
            catch { /* Evidence unavailable is not business success. */ }
        }
    }
}
