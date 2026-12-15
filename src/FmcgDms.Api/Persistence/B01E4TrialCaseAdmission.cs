using Dapper;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

// Server-side B01E.4 CASE-work candidate, not the W3C qualification flag.
// Only the dedicated lifecycle evidence runner installs the separate marker.
// The public launcher still issues no CASE-work credentials or admission switch.
// Preparation metadata alone must NEVER admit business writes.
internal static class B01E4TrialCaseAdmission
{
    internal const string WorkNonceKey = "App03:TrialCaseWorkNonce";
    internal const string Version = "B01E4_CASE_WORK_V1";
    internal sealed record Binding(string Nonce, string Source, string Mode, bool Work);

    internal static Binding? ReadConfiguration(IConfiguration config, IHostEnvironment host)
    {
        string? source = config[App03TrialCaseIdentity.SourceKey];
        string? mode = config[App03TrialCaseIdentity.ModeKey];
        string? workNonce = config[WorkNonceKey];
        if (source is null && mode is null && workNonce is null) return null;
        B01VerifierAdmission.RequireOrdinaryHost(config);
        string? nonce = config["App02C1:Nonce"];
        if (source is not { Length: 40 } || !source.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            mode is not ("CashOnlyB" or "MixedAB") ||
            !Guid.TryParseExact(nonce, "N", out var run) || run.ToString("N") != nonce ||
            nonce != config["App02D4:Nonce"] || (workNonce is not null && workNonce != nonce) ||
            config[B01OwnerWarehouseAdmission.Key] is not null ||
            !host.IsEnvironment("IntegrationTest") ||
            config["App03:Profile"] != App03A1Profile.SuccessorName ||
            !App03A1Profile.Enabled(config, host) ||
            !config.GetValue<bool>("App03:Workspace") ||
            App02c6Clock.GetConfiguredPath(config, host) is null)
            throw new InvalidOperationException("Trial admission requires an exact source-bound ordinary successor configuration.");
        return new(nonce!, source, mode, workNonce is not null);
    }

    // Startup verifies BOTH tenant databases before registering CASE routes.
    // The same check is repeated inside each signed CASE work transaction.
    // Missing, stripped, mismatched or one-sided metadata must fail closed.
    internal static async Task VerifyBinding(SqlConnection db, SqlTransaction? tx,
        Binding? binding, string tenant, CancellationToken ct)
    {
        int markers = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT CASE WHEN OBJECT_ID(N'dbo.LocalApp03OwnerTrialPreparation',N'U') IS NOT NULL
                        THEN 1 ELSE 0 END
                 + CASE WHEN OBJECT_ID(N'dbo.LocalApp03TrialCaseWorkAdmission',N'U') IS NOT NULL
                        THEN 2 ELSE 0 END;
            """, transaction:tx, cancellationToken:ct));
        if (binding is null && markers == 0) return;
        if (binding is null || tenant is not ("tenant-a" or "tenant-b") ||
            markers != (binding.Work ? 3 : 1))
            throw new UnauthorizedAccessException("Trial admission configuration and owned database markers differ.");

        bool ownedTables=await db.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT CONVERT(bit,CASE WHEN OBJECT_ID(N'dbo.LocalDemoOwner',N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.App00ScratchMarker',N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.LocalApp03Session',N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.AppTenantBinding',N'U') IS NOT NULL THEN 1 ELSE 0 END);
            """,transaction:tx,cancellationToken:ct));
        if (!ownedTables) throw new UnauthorizedAccessException("Trial ownership markers missing.");
        var args = new { Tenant=tenant, RunId=binding.Nonce, binding.Source, binding.Mode,
            Name="Fmcg_App00_"+binding.Nonce+"_"+(tenant=="tenant-a"?"A":"B"), Version };
        int valid = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT CASE WHEN DB_NAME() COLLATE Latin1_General_100_BIN2=@Name
                AND (SELECT COUNT(*) FROM dbo.LocalDemoOwner)=1
                AND EXISTS(SELECT 1 FROM dbo.LocalDemoOwner WHERE RunId COLLATE Latin1_General_100_BIN2=@RunId)
                AND (SELECT COUNT(*) FROM dbo.App00ScratchMarker)=1
                AND EXISTS(SELECT 1 FROM dbo.App00ScratchMarker WHERE Nonce COLLATE Latin1_General_100_BIN2=@RunId)
                AND (SELECT COUNT(*) FROM dbo.LocalApp03Session)=1
                AND EXISTS(SELECT 1 FROM dbo.LocalApp03Session WHERE RunId COLLATE Latin1_General_100_BIN2=@RunId
                    AND TenantId COLLATE Latin1_General_100_BIN2=@Tenant
                    AND DATALENGTH(TenantId)=DATALENGTH(CONVERT(nvarchar(64),@Tenant)))
                AND EXISTS(SELECT 1 FROM dbo.AppTenantBinding WHERE Slot=1
                    AND TenantId COLLATE Latin1_General_100_BIN2=@Tenant)
                AND (SELECT COUNT(*) FROM dbo.LocalApp03OwnerTrialPreparation)=1
                AND EXISTS(SELECT 1 FROM dbo.LocalApp03OwnerTrialPreparation WHERE Slot=1
                    AND RunId COLLATE Latin1_General_100_BIN2=@RunId
                    AND TenantId COLLATE Latin1_General_100_BIN2=@Tenant
                    AND CreatedSource COLLATE Latin1_General_100_BIN2=@Source
                    AND Mode COLLATE Latin1_General_100_BIN2=@Mode)
                THEN 1 ELSE 0 END;
            """,args,tx,cancellationToken:ct));
        if (valid != 1) throw new UnauthorizedAccessException("Trial preparation binding differs.");
        if (!binding.Work) return;
        int admitted = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT CASE WHEN (SELECT COUNT(*) FROM dbo.LocalApp03TrialCaseWorkAdmission)=1
                AND EXISTS(SELECT 1 FROM dbo.LocalApp03TrialCaseWorkAdmission WHERE Slot=1
                    AND RunId COLLATE Latin1_General_100_BIN2=@RunId
                    AND TenantId COLLATE Latin1_General_100_BIN2=@Tenant
                    AND CreatedSource COLLATE Latin1_General_100_BIN2=@Source
                    AND Mode COLLATE Latin1_General_100_BIN2=@Mode
                    AND AdmissionVersion COLLATE Latin1_General_100_BIN2=@Version)
                THEN 1 ELSE 0 END;
            """,args,tx,cancellationToken:ct));
        if (admitted != 1) throw new UnauthorizedAccessException("Trial CASE work admission binding differs.");
    }
}
