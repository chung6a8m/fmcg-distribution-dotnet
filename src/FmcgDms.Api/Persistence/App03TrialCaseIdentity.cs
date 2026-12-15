using System.Data;
using System.Security.Claims;
using Dapper;
using FmcgDms.Api.Tenancy;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Api.Persistence;

// Purpose-specific signed identities. Preparation remains read-only. The
// separate CASE work candidate can resolve an authority only inside its own
// transaction, never by attaching a general business role to the bearer.
internal static class App03TrialCaseIdentity
{
    internal const string MakerPurpose = "trial_case_maker";
    internal const string CheckerPurpose = "trial_case_checker";
    internal const string SourceKey = "App03:TrialPreparationSource";
    internal const string ModeKey = "App03:TrialPreparationMode";
    internal const string WorkMakerPurpose = "trial_case_work_maker";
    internal const string WorkCheckerPurpose = "trial_case_work_checker";
    internal static bool IsWorkPurpose(string role) => role is WorkMakerPurpose or WorkCheckerPurpose;
    internal static bool IsPurpose(string role) => role is MakerPurpose or CheckerPurpose || IsWorkPurpose(role);

    internal static bool AllowsRequest(string[] roles, string method, string? path, bool workConfigured)
    {
        if (roles.Length != 1 || !IsPurpose(roles[0])) return false;
        bool work = IsWorkPurpose(roles[0]);
        if (work && !workConfigured) return false;
        if (method == "GET" && path == "/api/synthetic/app03/session") return true;
        if (!work || path is null) return false;
        const string prefix = "/api/synthetic/app02d3/case-work";
        if (method == "GET" && path == prefix) return true;
        if (method == "POST" && path == prefix + "/actions") return true;
        if (method != "GET" || !path.StartsWith(prefix + "/", StringComparison.Ordinal)) return false;
        string[] parts = path[(prefix.Length+1)..].Split('/');
        return parts.Length == 4 && parts[2] == "commands" &&
            Guid.TryParseExact(parts[0], "D", out var trip) && trip != Guid.Empty &&
            Guid.TryParseExact(parts[1], "D", out var id) && id != Guid.Empty &&
            Guid.TryParseExact(parts[3], "D", out var command) && command != Guid.Empty;
    }

    internal static string? WorkRole(string purpose) => purpose switch
    {
        WorkMakerPurpose => "cashier_supervisor",
        WorkCheckerPurpose => "case_checker",
        _ => null
    };
    internal static bool WorkActorMatchesTrip(ClaimsPrincipal user, Guid trip)
    {
        string[] roles=user.FindAll("synthetic_role").Select(c=>c.Value).ToArray();
        if (trip==Guid.Empty || roles.Length!=1 || !IsWorkPurpose(roles[0])) return false;
        string expected="trial-case-"+(roles[0]==WorkMakerPurpose?"maker-":"checker-")+trip.ToString("N");
        return string.Equals(App02a3Sql.Actor(user),expected,StringComparison.Ordinal);
    }

    internal sealed record Option(Guid TripId, string ActorId, string Purpose, string RoleCode);

    internal static async Task<Option[]> ReadEligible(SqlConnection db, string tenant, string runId,
        string source, string mode, DateTime day, CancellationToken ct, SqlTransaction? tx = null)
    {
        if (tenant is not ("tenant-a" or "tenant-b") ||
            mode is not ("CashOnlyB" or "MixedAB") || source.Length != 40 ||
            !source.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            !Guid.TryParseExact(runId, "N", out var nonce) || nonce.ToString("N") != runId)
            return [];
        var args = new { Tenant=tenant, RunId=runId, Source=source, Mode=mode, Day=day.Date,
            Name="Fmcg_App00_"+runId+"_"+(tenant=="tenant-a"?"A":"B") };
        int present = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT CASE WHEN OBJECT_ID(N'dbo.LocalApp03OwnerTrialPreparation',N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.LocalApp03TrialCaseRoleProvision',N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.LocalApp03Session',N'U') IS NOT NULL
                AND OBJECT_ID(N'dbo.LocalDemoOwner',N'U') IS NOT NULL THEN 1 ELSE 0 END
            """, transaction:tx, cancellationToken:ct));
        if (present != 1) return [];
        // Local preparation metadata uses the database default collation; business
        // identity columns may use BIN2. Explicit ordinal comparisons at every
        // cross-table string equality avoid SQL 468 without changing DB collation.
        var rows = (await db.QueryAsync<Option>(new CommandDefinition("""
            SELECT p.TripId,v.ActorId,v.Purpose,v.RoleCode
            FROM dbo.LocalApp03TrialCaseRoleProvision p
            JOIN dbo.LocalApp03OwnerTrialPreparation m ON m.Slot=1
            JOIN dbo.Trip t ON t.TenantId COLLATE Latin1_General_100_BIN2=p.TenantId AND t.Id=p.TripId
            CROSS APPLY (VALUES(p.MakerActor,'trial_case_maker','cashier_supervisor'),
                                (p.CheckerActor,'trial_case_checker','case_checker')) v(ActorId,Purpose,RoleCode)
            WHERE DB_NAME()=@Name AND m.RunId=@RunId AND m.TenantId=@Tenant
                AND m.CreatedSource COLLATE Latin1_General_100_BIN2=@Source
                AND m.Mode COLLATE Latin1_General_100_BIN2=@Mode
                AND p.CreatedSource COLLATE Latin1_General_100_BIN2=@Source
                AND p.TenantId=@Tenant AND p.MakerActor<>p.CheckerActor
                AND t.BusinessDate=@Day AND t.Status NOT IN ('CLOSED','CLOSED_WITH_OPEN_CASES')
                AND EXISTS(SELECT 1 FROM dbo.LocalDemoOwner WHERE RunId=@RunId)
                AND EXISTS(SELECT 1 FROM dbo.App00ScratchMarker WHERE Nonce=@RunId)
                AND EXISTS(SELECT 1 FROM dbo.LocalApp03Session WHERE RunId=@RunId AND TenantId=@Tenant)
                AND EXISTS(SELECT 1 FROM dbo.AppTenantBinding WHERE Slot=1 AND TenantId=@Tenant)
                AND EXISTS(SELECT 1 FROM dbo.LocalApp05TripBootstrap WHERE TripId=p.TripId)
                AND EXISTS(SELECT 1 FROM dbo.App02ActorRoleGrant g
                    WHERE g.TenantId=@Tenant AND g.ActorId COLLATE Latin1_General_100_BIN2=v.ActorId
                        AND g.RoleCode COLLATE Latin1_General_100_BIN2=v.RoleCode AND g.IsActive=1 AND g.ChangedBy='b01e4-dev-case-provision')
                AND (SELECT COUNT(*) FROM dbo.App02ActorRoleGrant g
                    WHERE g.TenantId=@Tenant AND g.ActorId COLLATE Latin1_General_100_BIN2=v.ActorId)=1
                AND EXISTS(SELECT 1 FROM dbo.App05TripOperator o
                    WHERE o.TenantId=@Tenant AND o.TripId=p.TripId AND o.ActorId COLLATE Latin1_General_100_BIN2=v.ActorId AND o.IsActive=1)
                AND (SELECT COUNT(*) FROM dbo.App05TripOperator o
                    WHERE o.TenantId=@Tenant AND o.ActorId COLLATE Latin1_General_100_BIN2=v.ActorId)=1
            ORDER BY p.TripId,v.Purpose
            """,args,tx,cancellationToken:ct))).ToArray();
        return rows.Where(r=>r.ActorId==("trial-case-"+(r.Purpose==MakerPurpose?"maker-":"checker-")+r.TripId.ToString("N"))).ToArray();
    }

    // Shared by the dedicated launcher observer and signed-route evidence.
    // Both owned bindings must match; target selection is transactional.
    internal static async Task<Option?> SelectWorkCredential(B01E4TrialCaseAdmission.Binding binding,
        string tenant, Guid trip, bool maker, DateTime day, Func<string,SqlConnection> connect,CancellationToken ct)
    {
        if (!binding.Work || tenant is not ("tenant-a" or "tenant-b") || trip==Guid.Empty) return null;
        foreach(string boundTenant in new[]{"tenant-a","tenant-b"})
        {
            await using var owned=connect(boundTenant);
            await owned.OpenAsync(ct);
            await B01E4TrialCaseAdmission.VerifyBinding(owned,null,binding,boundTenant,ct);
        }
        await using var db=connect(tenant);
        await db.OpenAsync(ct);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        await B01E4TrialCaseAdmission.VerifyBinding(db,tx,binding,tenant,ct);
        var eligible=await ReadEligible(db,tenant,binding.Nonce,binding.Source,binding.Mode,day,ct,tx);
        var scoped=eligible.Where(r=>r.TripId==trip && r.Purpose==(maker?MakerPurpose:CheckerPurpose)).ToArray();
        await tx.CommitAsync(ct);
        return scoped.Length==1?scoped[0]:null;
    }

    internal static async Task<Option> RequireWorkScope(SqlConnection db, SqlTransaction tx,
        B01E4TrialCaseAdmission.Binding? binding, ClaimsPrincipal user, DateTime day, CancellationToken ct)
    {
        string[] roles = user.FindAll("synthetic_role").Select(c=>c.Value).ToArray();
        if (binding is not { Work:true } || roles.Length != 1 || WorkRole(roles[0]) is not string role)
            throw new UnauthorizedAccessException("Explicit signed CASE work authority required.");
        string tenant=App02a3Sql.Tenant(user),actor=App02a3Sql.Actor(user);
        await B01E4TrialCaseAdmission.VerifyBinding(db,tx,binding,tenant,ct);
        var matches=(await ReadEligible(db,tenant,binding.Nonce,binding.Source,binding.Mode,day,ct,tx))
            .Where(r=>r.ActorId==actor && r.RoleCode==role &&
                r.Purpose==(role=="cashier_supervisor"?MakerPurpose:CheckerPurpose)).ToArray();
        if (matches.Length!=1)
            throw new UnauthorizedAccessException("Current provisioned CASE trip and live role required.");
        return matches[0];
    }

    internal static async Task<IResult> Session(TenantConnections connections, IConfiguration config,
        ClaimsPrincipal user, string clock, long expiresAt, CancellationToken ct)
    {
        var roles=user.FindAll("synthetic_role").Select(c=>c.Value).ToArray();
        if (roles.Length!=1 || !IsPurpose(roles[0]) || !connections.UsesApp05Successor ||
            connections.UsesOwnerB01Warehouse || config[SourceKey] is not string source ||
            config[ModeKey] is not string mode || config["App02C1:Nonce"] is not string run ||
            run!=config["App02D4:Nonce"])
            return Results.Forbid();
        string tenant=App02a3Sql.Tenant(user),actor=App02a3Sql.Actor(user);
        DateTime day=App02c6Clock.Read(clock).AddHours(7).Date;
        await using var db=await connections.OpenApp02c4Async(user,ct);
        if (IsWorkPurpose(roles[0]))
        {
            await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            var work=await connections.AuthorizeTrialCaseWork(db,tx,user,ct);
            await tx.CommitAsync(ct);
            return Results.Ok(new
            {
                TenantId=tenant,ActorId=actor,SessionId=run,
                Sales=false,Warehouse=false,ReturnRole=(string?)null,
                CashDiscrepancyWork=true,OwnerBLotWarehouse=false,OwnerBAddressBinding=false,
                OwnerBCashProposal=false,OwnerBCashChecker=false,
                BusinessDate=DateOnly.FromDateTime(day),ExpiresAt=expiresAt,
                TrialCaseWork=new {work.TripId,work.RoleCode,Mode=mode}
            });
        }
        var matches=(await ReadEligible(db,tenant,run,source,mode,day,ct))
            .Where(r=>r.ActorId==actor && r.Purpose==roles[0]).ToArray();
        if (matches.Length!=1) return Results.Forbid();
        var option=matches[0];
        return Results.Ok(new
        {
            TenantId=tenant,ActorId=actor,SessionId=run,
            Sales=false,Warehouse=false,ReturnRole=(string?)null,
            CashDiscrepancyWork=false,OwnerBLotWarehouse=false,OwnerBAddressBinding=false,
            OwnerBCashProposal=false,OwnerBCashChecker=false,
            BusinessDate=DateOnly.FromDateTime(day),ExpiresAt=expiresAt,
            TrialCasePreparation=new {option.TripId,option.RoleCode,Mode=mode,Admission="DISABLED"}
        });
    }
}
