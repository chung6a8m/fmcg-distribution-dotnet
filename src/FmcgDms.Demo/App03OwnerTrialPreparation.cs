using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Local, nonce-owned preparation metadata only. Neither this marker nor
// the selected scenario grants permission to access B lot-write routes.
internal static class App03OwnerTrialPreparation
{
    internal static bool ValidMode(string? mode) => mode is "CashOnlyB" or "MixedAB";

    internal static bool ValidSource(string? source) =>
        source is { Length: 40 } && source.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static void RequireSource(string created, string current)
    {
        if (!ValidSource(created) || !ValidSource(current) || created != current)
            throw new InvalidOperationException("Trial preparation requires the exact clean creating source.");
    }

    internal static void RequireFreshStart(string operation, string source, bool successor,
        bool qualification, string mode)
    {
        if (operation != "Start" || !successor || qualification || !ValidMode(mode) || !ValidSource(source))
            throw new InvalidOperationException("Trial preparation requires an explicit fresh successor Start on clean source, without verifier authority.");
    }

    internal static DateTime Cutoff(DateTime current, DateTime morning)
    {
        if (morning.Kind != DateTimeKind.Utc || current.Kind != DateTimeKind.Utc ||
            (current != morning && current != morning.AddHours(1)))
            throw new InvalidOperationException("Only the bounded same-day DEV cutoff transition is supported.");
        return morning.AddHours(1);
    }

    internal static void RequireRegularPaths(params string[] paths)
    {
        foreach (string path in paths)
        {
            if (Path.Exists(path) && (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new InvalidOperationException("Trial preparation metadata must be regular files.");
        }
    }

    // Caller has already validated LocalDB instance/name, ownership, bound
    // tenant and nonce. The same ownership assertions are repeated in SQL.
    private const string Owned = """
        IF NOT EXISTS(SELECT 1 FROM dbo.LocalDemoOwner WHERE RunId=@RunId)
            OR NOT EXISTS(SELECT 1 FROM dbo.LocalApp03Session WHERE RunId=@RunId AND TenantId=@Tenant)
            OR NOT EXISTS(SELECT 1 FROM dbo.App00ScratchMarker WHERE Nonce=@RunId)
            THROW 51940,'Trial preparation ownership mismatch.',1;
        """;

    internal static async Task Install(string connection, string runId, string tenant, string source, string mode)
    {
        RequireFreshStart("Start", source, true, false, mode);
        await using var db = new SqlConnection(connection);
        await db.OpenAsync();
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await db.ExecuteAsync(new CommandDefinition(Owned + """
            IF OBJECT_ID(N'dbo.LocalApp03OwnerTrialPreparation',N'U') IS NOT NULL
                THROW 51941,'Trial preparation marker already exists.',1;
            CREATE TABLE dbo.LocalApp03OwnerTrialPreparation(
                Slot int NOT NULL PRIMARY KEY CHECK(Slot=1),
                RunId char(32) NOT NULL,
                TenantId nvarchar(64) NOT NULL,
                CreatedSource char(40) NOT NULL,
                Mode varchar(16) NOT NULL CHECK(Mode IN ('CashOnlyB','MixedAB')));
            INSERT dbo.LocalApp03OwnerTrialPreparation(Slot,RunId,TenantId,CreatedSource,Mode)
            VALUES(1,@RunId,@Tenant,@Source,@Mode);
            """,new {RunId=runId,Tenant=tenant,Source=source,Mode=mode},tx));
        await tx.CommitAsync();
    }

    internal static async Task Verify(string connection, string runId, string tenant, string source, string? mode)
    {
        await using var db = new SqlConnection(connection);
        // Even an ordinary resume must reject a stripped preparation marker.
        // Do not add or repair markers on existing databases.
        var present = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT CASE WHEN OBJECT_ID(N'dbo.LocalApp03OwnerTrialPreparation',N'U') IS NULL THEN 0 ELSE 1 END;
            """));
        if (mode is null && present == 0) return;
        if (!ValidMode(mode) || !ValidSource(source) || present != 1)
            throw new InvalidOperationException("Trial preparation manifest/database marker mismatch.");
        var count = await db.ExecuteScalarAsync<int>(new CommandDefinition(Owned + """
            SELECT COUNT(*) FROM dbo.LocalApp03OwnerTrialPreparation
            WHERE Slot=1 AND RunId=@RunId AND TenantId COLLATE Latin1_General_100_BIN2=@Tenant
                AND CreatedSource COLLATE Latin1_General_100_BIN2=@Source
                AND Mode COLLATE Latin1_General_100_BIN2=@Mode;
            """,new {RunId=runId,Tenant=tenant,Source=source,Mode=mode}));
        if (count != 1)
            throw new InvalidOperationException("Trial preparation manifest/database marker mismatch.");
    }
}
