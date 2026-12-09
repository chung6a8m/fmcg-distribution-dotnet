using FluentMigrator;

namespace FmcgDms.Api.Persistence;

// Forward-only sidecar for owned successor DEV; never stores a verified
// cashier count or creates a monetary posting for a discrepancy.
[Migration(Version, "B01E.3 W3C immutable cash handover discrepancy")]
[FluentMigrator.Tags(App03A1Profile.SuccessorName)]
public sealed class B01E3W3CCashDiscrepancySchema : Migration
{
    internal const long Version = 202612090001;

    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE dbo.B01E3CashDiscrepancy (
                TenantId nvarchar(64) NOT NULL,
                CaseId uniqueidentifier NOT NULL,
                TripId uniqueidentifier NOT NULL,
                OfferId uniqueidentifier NOT NULL,
                SourceKind nvarchar(48) NOT NULL DEFAULT(N'CASH_HANDOVER_DISCREPANCY'),
                OfferedAmount decimal(19,4) NOT NULL,
                CountedAmount decimal(19,4) NOT NULL,
                CountedBy nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
                EvidenceRef nvarchar(256) NOT NULL,
                Assignee nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
                DueAt datetimeoffset(7) NOT NULL,
                RecordedAt datetimeoffset(7) NOT NULL,
                PRIMARY KEY(TenantId,CaseId),
                UNIQUE(TenantId,OfferId),
                FOREIGN KEY(TenantId,CaseId,TripId,SourceKind)
                    REFERENCES dbo.BusinessSource(TenantId,Id,TripId,SourceKind),
                FOREIGN KEY(TenantId,OfferId,TripId,OfferedAmount)
                    REFERENCES dbo.CashHandoverOffer(TenantId,Id,TripId,OfferedAmount),
                FOREIGN KEY(TenantId,TripId,Assignee)
                    REFERENCES dbo.App05TripOperator(TenantId,TripId,ActorId),
                CHECK(SourceKind=N'CASH_HANDOVER_DISCREPANCY'),
                CHECK(OfferedAmount>0 AND OfferedAmount=FLOOR(OfferedAmount)
                    AND CountedAmount>=0 AND CountedAmount=FLOOR(CountedAmount)
                    AND CountedAmount<>OfferedAmount),
                CHECK(DueAt>RecordedAt AND LEN(LTRIM(RTRIM(EvidenceRef)))>0
                    AND LEN(LTRIM(RTRIM(CountedBy)))>0)
            );
            """);
        Execute.Sql("""
            CREATE TRIGGER dbo.TR_B01E3CashDiscrepancy_Immutable
            ON dbo.B01E3CashDiscrepancy INSTEAD OF UPDATE,DELETE AS
            BEGIN
                THROW 52091,'W3C discrepancy evidence is immutable.',1;
            END;
            """);
        Execute.Sql("""
            CREATE TRIGGER dbo.TR_B01E3CashDiscrepancy_NoPosting
            ON dbo.BusinessSourceLine AFTER INSERT AS
            BEGIN
                IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.BusinessSource s
                    ON s.TenantId=i.TenantId AND s.Id=i.BusinessSourceId
                    WHERE s.SourceKind=N'CASH_HANDOVER_DISCREPANCY')
                    THROW 52092,'W3C CASE cannot create posting lines.',1;
            END;
            """);
        Execute.Sql("""
            CREATE TRIGGER dbo.TR_B01E3CashDiscrepancy_AcceptanceFence
            ON dbo.CashHandoverAcceptance AFTER INSERT AS
            BEGIN
                IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.B01E3CashDiscrepancy c
                    ON c.TenantId=i.TenantId AND c.OfferId=i.OfferId)
                    THROW 52093,'W3C unresolved discrepancy requires forward disposition.',1;
            END;
            """);
    }

    public override void Down() => throw new NotSupportedException("Forward-only synthetic DEV migration.");
}
