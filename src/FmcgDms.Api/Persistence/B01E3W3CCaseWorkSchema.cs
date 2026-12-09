using FluentMigrator;

namespace FmcgDms.Api.Persistence;

// Append-only investigation and independent recount disposition. This migration
// deliberately leaves the original cash acceptance fence unchanged.
[Migration(Version, "B01E.3 W3C assigned investigation and independent recount disposition")]
[FluentMigrator.Tags(App03A1Profile.SuccessorName)]
public sealed class B01E3W3CCaseWorkSchema : Migration
{
    internal const long Version = 202612090002;

    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE dbo.B01E3CashDiscrepancyAction (
                TenantId nvarchar(64) NOT NULL,
                CaseId uniqueidentifier NOT NULL,
                ActionId uniqueidentifier NOT NULL,
                EventNo bigint IDENTITY(1,1) NOT NULL,
                ActorId nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
                CommandId uniqueidentifier NOT NULL,
                PayloadHash binary(32) NOT NULL,
                Kind varchar(24) NOT NULL,
                ParentId uniqueidentifier NULL,
                Reason nvarchar(512) NOT NULL,
                EvidenceRef nvarchar(256) NOT NULL,
                RecordedAt datetimeoffset(7) NOT NULL,
                PRIMARY KEY(TenantId,CaseId,ActionId),
                UNIQUE(TenantId,ActorId,CommandId),
                UNIQUE(EventNo),
                FOREIGN KEY(TenantId,CaseId) REFERENCES dbo.B01E3CashDiscrepancy(TenantId,CaseId),
                FOREIGN KEY(TenantId,CaseId,ParentId)
                    REFERENCES dbo.B01E3CashDiscrepancyAction(TenantId,CaseId,ActionId),
                CHECK((Kind='REPORT' AND ParentId IS NULL) OR
                    (Kind IN ('PROPOSE_RECOUNT','APPROVE_RECOUNT') AND ParentId IS NOT NULL)),
                CHECK(LEN(LTRIM(RTRIM(ActorId)))>0 AND LEN(LTRIM(RTRIM(Reason)))>0
                    AND LEN(LTRIM(RTRIM(EvidenceRef)))>0)
            );
            CREATE INDEX IX_B01E3CashDiscrepancyAction_Case
                ON dbo.B01E3CashDiscrepancyAction(TenantId,CaseId,EventNo DESC);
            """);
        Execute.Sql("""
            CREATE TRIGGER dbo.TR_B01E3CashDiscrepancyAction_Immutable
            ON dbo.B01E3CashDiscrepancyAction INSTEAD OF UPDATE,DELETE AS
            BEGIN
                THROW 52095,'W3C investigation and disposition evidence is immutable.',1;
            END;
            """);
    }

    public override void Down() => throw new NotSupportedException("Forward-only synthetic DEV migration.");
}
