using System.Data;
using Dapper;
using FmcgDms.Api.Persistence;
using Microsoft.Data.SqlClient;

namespace FmcgDms.Demo;

// Explicit preparation-only provisioning. No credential issuance, default grants,
// test authority, business command, or product endpoint admission.
internal static class App03TrialCaseRoles
{
    internal const string Provisioner = "b01e4-dev-case-provision";
    internal static string Maker(Guid trip) => "trial-case-maker-" + trip.ToString("N");
    internal static string Checker(Guid trip) => "trial-case-checker-" + trip.ToString("N");

    internal static async Task<bool> Provision(DemoRun run, string tenant, Guid trip,
        DateTime businessDate, string source, string mode, string? workVersion = null)
    {
        // The caller holds the stopped session lock and verified BOTH database bindings.
        if (tenant is not ("tenant-a" or "tenant-b") || trip == Guid.Empty)
            throw new InvalidOperationException("Select a valid preparation tenant and trip.");
        await run.Verify(tenant, app03Session: true);
        await App03OwnerTrialPreparation.Verify(run.Connection(tenant), run.Id, tenant, source, mode, workVersion);
        await using var db = new SqlConnection(run.Connection(tenant));
        await db.OpenAsync();
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable);
        var args = new { Tenant = tenant, Trip = trip, Day = businessDate.Date, RunId = run.Id,
            Name = run.Name(tenant), Source = source, Mode = mode, Maker = Maker(trip),
            Checker = Checker(trip), Provisioner };
        try
        {
            if (workVersion is not null)
                await B01E4TrialCaseAdmission.VerifyBinding(db,tx,new(run.Id,source,mode,true),tenant,CancellationToken.None);
            int result = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                IF DB_NAME()<>@Name
                    OR NOT EXISTS(SELECT 1 FROM dbo.LocalDemoOwner WHERE RunId=@RunId)
                    OR NOT EXISTS(SELECT 1 FROM dbo.App00ScratchMarker WHERE Nonce=@RunId)
                    OR NOT EXISTS(SELECT 1 FROM dbo.LocalApp03Session WHERE RunId=@RunId AND TenantId=@Tenant)
                    OR NOT EXISTS(SELECT 1 FROM dbo.AppTenantBinding WHERE Slot=1 AND TenantId=@Tenant)
                    OR NOT EXISTS(SELECT 1 FROM dbo.LocalApp03OwnerTrialPreparation
                        WHERE Slot=1 AND RunId=@RunId AND TenantId=@Tenant AND CreatedSource=@Source AND Mode=@Mode)
                    THROW 51942,'CASE provisioning ownership mismatch.',1;
                IF NOT EXISTS(SELECT 1 FROM dbo.Trip t WITH (UPDLOCK,HOLDLOCK)
                    JOIN dbo.LocalApp05TripBootstrap p ON p.TripId=t.Id
                    WHERE t.TenantId=@Tenant AND t.Id=@Trip AND t.BusinessDate=@Day
                        AND t.Status NOT IN ('CLOSED','CLOSED_WITH_OPEN_CASES'))
                    THROW 51943,'CASE provisioning requires a current nonclosed preparation trip.',1;

                IF OBJECT_ID(N'dbo.LocalApp03TrialCaseRoleProvision',N'U') IS NULL
                    CREATE TABLE dbo.LocalApp03TrialCaseRoleProvision(
                        TripId uniqueidentifier NOT NULL PRIMARY KEY REFERENCES dbo.Trip(Id),
                        TenantId nvarchar(64) NOT NULL, MakerActor nvarchar(128) NOT NULL,
                        CheckerActor nvarchar(128) NOT NULL, CreatedSource char(40) NOT NULL,
                        CHECK(MakerActor<>CheckerActor));
                IF EXISTS(SELECT 1 FROM dbo.LocalApp03TrialCaseRoleProvision WITH(UPDLOCK,HOLDLOCK) WHERE TripId=@Trip)
                BEGIN
                    IF NOT EXISTS(SELECT 1 FROM dbo.LocalApp03TrialCaseRoleProvision
                        WHERE TripId=@Trip AND TenantId=@Tenant AND MakerActor=@Maker
                            AND CheckerActor=@Checker AND CreatedSource=@Source)
                        OR (SELECT COUNT(*) FROM dbo.App02ActorRoleGrant
                            WHERE TenantId=@Tenant AND ActorId IN (@Maker,@Checker))<>2
                        OR (SELECT COUNT(*) FROM dbo.App02ActorRoleGrant
                            WHERE TenantId=@Tenant AND IsActive=1 AND ChangedBy=@Provisioner
                            AND ((ActorId=@Maker AND RoleCode='cashier_supervisor')
                                OR (ActorId=@Checker AND RoleCode='case_checker')))<>2
                        OR (SELECT COUNT(*) FROM dbo.App05TripOperator
                            WHERE TenantId=@Tenant AND ActorId IN (@Maker,@Checker))<>2
                        OR (SELECT COUNT(*) FROM dbo.App05TripOperator
                            WHERE TenantId=@Tenant AND TripId=@Trip AND ActorId IN (@Maker,@Checker) AND IsActive=1)<>2
                        THROW 51944,'CASE role provisioning differs or is revoked; no automatic repair.',1;
                    SELECT 0;
                    RETURN;
                END;
                IF EXISTS(SELECT 1 FROM dbo.App02ActorRoleGrant
                    WHERE TenantId=@Tenant AND ActorId IN (@Maker,@Checker))
                    OR EXISTS(SELECT 1 FROM dbo.App05TripOperator
                    WHERE TenantId=@Tenant AND ActorId IN (@Maker,@Checker))
                    THROW 51945,'CASE actor already exists; no role adoption.',1;
                INSERT dbo.App02ActorRoleGrant(TenantId,ActorId,RoleCode,IsActive,ChangedBy)
                VALUES(@Tenant,@Maker,'cashier_supervisor',1,@Provisioner),
                      (@Tenant,@Checker,'case_checker',1,@Provisioner);
                INSERT dbo.App05TripOperator(TenantId,TripId,ActorId,IsActive)
                VALUES(@Tenant,@Trip,@Maker,1),(@Tenant,@Trip,@Checker,1);
                INSERT dbo.LocalApp03TrialCaseRoleProvision(TripId,TenantId,MakerActor,CheckerActor,CreatedSource)
                VALUES(@Trip,@Tenant,@Maker,@Checker,@Source);
                SELECT 1;
                """, args, tx));
            await tx.CommitAsync();
            return result == 1;
        }
        catch (SqlException ex) when (ex.Number is 51942 or 51943 or 51944 or 51945)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }
}
