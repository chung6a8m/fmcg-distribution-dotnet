using Dapper;
using FmcgDms.Api.Persistence;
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

    internal static async Task Install(string connection, string runId, string tenant, string source, string mode,
        string? workVersion = null)
    {
        RequireFreshStart("Start", source, true, false, mode);
        if (workVersion is not null && workVersion != B01E4TrialCaseAdmission.Version)
            throw new InvalidOperationException("Unsupported trial CASE work marker version.");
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
        if (workVersion is not null)
        {
            // Preparation and CASE metadata are atomic within each owned tenant DB.
            // A partially prepared pair never publishes a Ready session.
            await db.ExecuteAsync(new CommandDefinition("""
                IF OBJECT_ID(N'dbo.LocalApp03TrialCaseWorkAdmission',N'U') IS NOT NULL
                    THROW 51944,'Trial CASE work marker already exists.',1;
                CREATE TABLE dbo.LocalApp03TrialCaseWorkAdmission(
                    Slot int NOT NULL PRIMARY KEY CHECK(Slot=1),
                    RunId char(32) NOT NULL,
                    TenantId nvarchar(64) NOT NULL,
                    CreatedSource char(40) NOT NULL,
                    Mode varchar(16) NOT NULL CHECK(Mode IN ('CashOnlyB','MixedAB')),
                    AdmissionVersion varchar(32) NOT NULL);
                INSERT dbo.LocalApp03TrialCaseWorkAdmission(Slot,RunId,TenantId,CreatedSource,Mode,AdmissionVersion)
                VALUES(1,@RunId,@Tenant,@Source,@Mode,@Version);
                """, new { RunId=runId, Tenant=tenant, Source=source, Mode=mode, Version=workVersion }, tx));
        }
        await B01E4TrialCaseAdmission.VerifyBinding(db, tx,
            new(runId, source, mode, workVersion is not null), tenant, CancellationToken.None);
        await tx.CommitAsync();
    }

    internal static async Task Verify(string connection, string runId, string tenant, string source,
        string? mode, string? workVersion = null)
    {
        if ((mode is not null && (!ValidMode(mode) || !ValidSource(source))) ||
            (workVersion is not null && (mode is null || workVersion != B01E4TrialCaseAdmission.Version)))
            throw new InvalidOperationException("Trial preparation manifest/database marker mismatch.");
        await using var db = new SqlConnection(connection);
        await db.OpenAsync();
        try
        {
            // Reuse the server's exact owned binding contract, including the absence
            // of BOTH markers for ordinary sessions and exact work version when set.
            await B01E4TrialCaseAdmission.VerifyBinding(db, null,
                mode is null ? null : new(runId, source, mode, workVersion is not null),
                tenant, CancellationToken.None);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException("Trial preparation manifest/database marker mismatch.", ex);
        }
    }
}
