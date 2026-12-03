using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Xunit;

namespace FmcgDms.Api.Tests;

public sealed partial class App01e2CrossCommandRaceTests
{
    private async Task Rel756EnableSnapshot(SqlScratchFixture isolated, string tenant)
    {
        string expected = tenant == "tenant-a" ? isolated.TenantADb : isolated.TenantBDb;
        await using var db = Open(tenant);
        await db.OpenAsync();
        if (!db.DataSource.StartsWith(@"(localdb)\", StringComparison.OrdinalIgnoreCase)
            || db.Database != expected
            || await db.ExecuteScalarAsync<string>("SELECT TOP(1) Nonce FROM dbo.App00ScratchMarker") != isolated.Nonce
            || await db.ExecuteScalarAsync<string>("SELECT TenantId FROM dbo.AppTenantBinding WHERE Slot=1") != tenant)
            throw new InvalidOperationException("REL756 snapshot target is not the owned scratch database.");
        // Scratch-only, before any worker or seed. Do not change the runtime
        // isolation level or READ_COMMITTED_SNAPSHOT on any database.
        await db.ExecuteAsync($"ALTER DATABASE [{expected}] SET ALLOW_SNAPSHOT_ISOLATION ON");
        Assert.Equal(1, await db.ExecuteScalarAsync<int>(
            "SELECT snapshot_isolation_state FROM sys.databases WHERE database_id=DB_ID()"));
    }

    private sealed record Rel756SnapshotProofRow(string Tenant, Guid CReceipt, int WriterSpid,
        Rel756RetryState Committed, DateTime TentativeStateChangedAtUtc, Rel756RetryState Observed);

    private void Rel756AssertCommittedWhileWriterActive(Rel756Scene scene, Rel756RetryState committed,
        List<Rel756SnapshotProofRow> proofs)
    {
        using var writer = Open(scene.Tenant);
        writer.Open();
        using var tx = writer.BeginTransaction(IsolationLevel.Serializable);
        try
        {
            Assert.Equal(1, writer.Execute("""
                UPDATE dbo.App02EventProgress
                SET StateChangedAtUtc=DATEADD(second,1,StateChangedAtUtc)
                WHERE TenantId=@Tenant AND ReceiptId=@CReceipt
                """, new { scene.Tenant, scene.CReceipt }, tx));
            // The exclusive lock is deliberately still held. A single
            // versioned read must see the previous committed state, not the
            // writer's tentative change; no retry/NOLOCK or sleep.
            var tentative = writer.QuerySingle<DateTime>("""
                SELECT StateChangedAtUtc FROM dbo.App02EventProgress
                WHERE TenantId=@Tenant AND ReceiptId=@CReceipt
                """, new { scene.Tenant, scene.CReceipt }, tx);
            int writerSpid = writer.ExecuteScalar<int>("SELECT @@SPID", transaction: tx);
            var observed = Rel756Read(scene);
            proofs.Add(new(scene.Tenant, scene.CReceipt, writerSpid, committed, tentative, observed));
            Assert.Equal(committed.StateChangedAtUtc.AddSeconds(1), tentative);
            Assert.NotEqual(tentative, observed.StateChangedAtUtc);
            Assert.Equal(committed.StateChangedAtUtc, observed.StateChangedAtUtc);
            Assert.Equal(committed.Status, observed.Status);
            Assert.Equal(committed.ReasonCode, observed.ReasonCode);
            Assert.Equal(committed.TechnicalRetryCount, observed.TechnicalRetryCount);
            Assert.Equal(committed.LastAttemptAtUtc, observed.LastAttemptAtUtc);
            Assert.Equal(committed.NextAttemptAtUtc, observed.NextAttemptAtUtc);
            Assert.Equal(committed.Applications, observed.Applications);
            Assert.Equal(committed.Acked, observed.Acked);
            Assert.Equal(committed.AckAtUtc, observed.AckAtUtc);
        }
        finally { tx.Rollback(); }
    }

    private sealed record Rel756ObserverReceipt(string Tenant, Rel75XeObservation? Observation, string? Error);

    private static async Task<Rel756ObserverReceipt> Rel756CaptureObserver(
        Rel75DeadlockCapture capture, string tenant, int? workerPid, int peerDatabaseId)
    {
        try
        {
            int? peer = peerDatabaseId > 0 ? peerDatabaseId : null;
            var observation = workerPid is int pid
                ? await capture.CaptureAsync([pid], Environment.ProcessId, peer)
                : await capture.CaptureAsync([Environment.ProcessId], otherOwnedDatabaseId: peer);
            return new(tenant, observation, null);
        }
        catch (Exception ex) { return new(tenant, null, ex.GetType().Name); }
    }
}
