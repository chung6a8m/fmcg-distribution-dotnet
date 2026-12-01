using FluentMigrator;

namespace FmcgDms.Api.Persistence;

// DEV-only approval provenance; prices and payment terms remain in C2/F04.
[Migration(Version, "DEV-SALES-READY-01B A commercial proposal and independent approval")]
[FluentMigrator.Tags(Profile)]
public sealed class App03CommercialSchema : Migration
{
    public const long Version = 202611300004;
    internal const string Profile = "App03Commercial";

    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE dbo.App03CommercialCheckerGrant (
                TenantId nvarchar(64) NOT NULL REFERENCES dbo.AppTenantBinding(TenantId),
                ActorId nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
                IsActive bit NOT NULL,
                PRIMARY KEY(TenantId,ActorId)
            );
            -- The dedicated synthetic DEV credential does not confer Sales, CASE,
            -- finance, Owner, or production authority. Never re-grant on Resume.
            INSERT dbo.App03CommercialCheckerGrant(TenantId,ActorId,IsActive)
            SELECT TenantId,N'app03-commercial-checker',1 FROM dbo.AppTenantBinding WHERE Slot=1;
            CREATE TABLE dbo.App03CommercialProposal (
                TenantId nvarchar(64) NOT NULL,
                Id uniqueidentifier NOT NULL,
                CustomerId uniqueidentifier NOT NULL,
                Maker nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
                CommandId uniqueidentifier NOT NULL,
                ExpectedVersion int NOT NULL CHECK(ExpectedVersion>=0),
                Payload nvarchar(max) NOT NULL CHECK(ISJSON(Payload)=1),
                ProposedAtUtc datetime2(7) NOT NULL,
                PRIMARY KEY(TenantId,Id),
                UNIQUE(TenantId,Id,Maker),
                UNIQUE(TenantId,Maker,CommandId),
                FOREIGN KEY(TenantId,CustomerId) REFERENCES dbo.Customer(TenantId,Id),
                FOREIGN KEY(TenantId,Maker,CommandId) REFERENCES dbo.C1Command(TenantId,ActorId,CommandId)
            );
            CREATE TABLE dbo.App03CommercialApproval (
                TenantId nvarchar(64) NOT NULL,
                ProposalId uniqueidentifier NOT NULL,
                Maker nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
                Checker nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
                CommandId uniqueidentifier NOT NULL,
                PlanId uniqueidentifier NOT NULL,
                ApprovedAtUtc datetime2(7) NOT NULL,
                PRIMARY KEY(TenantId,ProposalId),
                UNIQUE(TenantId,PlanId),
                UNIQUE(TenantId,Checker,CommandId),
                CHECK(Maker COLLATE Latin1_General_100_CI_AS<>Checker COLLATE Latin1_General_100_CI_AS),
                FOREIGN KEY(TenantId,ProposalId,Maker) REFERENCES dbo.App03CommercialProposal(TenantId,Id,Maker),
                FOREIGN KEY(TenantId,Checker,CommandId) REFERENCES dbo.C1Command(TenantId,ActorId,CommandId),
                FOREIGN KEY(TenantId,PlanId) REFERENCES dbo.F04PricePlan(TenantId,Id)
            );
            """);
        foreach (string table in new[] { "App03CommercialProposal", "App03CommercialApproval" })
            Execute.Sql($"""
                CREATE TRIGGER dbo.TR_{table}_Immutable ON dbo.{table} INSTEAD OF UPDATE, DELETE AS
                    THROW 51033, 'DEV A commercial approval evidence is immutable.', 1;
                """);
    }

    public override void Down() => throw new NotSupportedException("Use the nonce-owned scratch reset.");
}
