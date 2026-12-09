using FluentMigrator;

namespace FmcgDms.Api.Persistence;

[Migration(Version, "B01E.3 W3C immutable approved physical recount and acceptance proof")]
[FluentMigrator.Tags(App03A1Profile.SuccessorName)]
public sealed class B01E3W3CRecountSchema : Migration
{
    internal const long Version = 202612090003;

    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE dbo.B01E3CashDiscrepancyRecount (
                TenantId nvarchar(64) NOT NULL,
                CaseId uniqueidentifier NOT NULL,
                ApprovalId uniqueidentifier NOT NULL,
                SourceId uniqueidentifier NOT NULL,
                TripId uniqueidentifier NOT NULL,
                OfferId uniqueidentifier NOT NULL,
                SourceKind nvarchar(48) NOT NULL,
                OfferedAmount decimal(19,4) NOT NULL,
                CountedAmount decimal(19,4) NOT NULL,
                CountedBy nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
                EvidenceRef nvarchar(256) NOT NULL,
                VerifiedCountRef nvarchar(128) NULL,
                RecordedAt datetimeoffset(7) NOT NULL,
                PRIMARY KEY(TenantId,CaseId,ApprovalId),
                UNIQUE(TenantId,SourceId),
                UNIQUE(TenantId,EvidenceRef),
                FOREIGN KEY(TenantId,CaseId,ApprovalId)
                    REFERENCES dbo.B01E3CashDiscrepancyAction(TenantId,CaseId,ActionId),
                FOREIGN KEY(TenantId,SourceId,TripId,SourceKind)
                    REFERENCES dbo.BusinessSource(TenantId,Id,TripId,SourceKind),
                FOREIGN KEY(TenantId,OfferId,TripId,OfferedAmount)
                    REFERENCES dbo.CashHandoverOffer(TenantId,Id,TripId,OfferedAmount),
                CHECK(OfferedAmount>0 AND OfferedAmount=FLOOR(OfferedAmount)
                    AND CountedAmount>=0 AND CountedAmount=FLOOR(CountedAmount)),
                CHECK((SourceKind=N'CASH_HANDOVER_ACCEPT' AND CountedAmount=OfferedAmount AND VerifiedCountRef IS NOT NULL)
                    OR (SourceKind=N'CASH_HANDOVER_RECOUNT_MISMATCH' AND CountedAmount<>OfferedAmount AND VerifiedCountRef IS NULL)),
                CHECK(LEN(LTRIM(RTRIM(EvidenceRef)))>0 AND LEN(LTRIM(RTRIM(CountedBy)))>0)
            );
            """);
        Execute.Sql("""
            CREATE TRIGGER dbo.TR_B01E3CashDiscrepancyRecount_Immutable
            ON dbo.B01E3CashDiscrepancyRecount INSTEAD OF UPDATE,DELETE AS
            BEGIN
                THROW 52096,'W3C physical recount evidence is immutable.',1;
            END;
            """);
        Execute.Sql("""
            CREATE TRIGGER dbo.TR_B01E3CashDiscrepancyRecount_Proof
            ON dbo.B01E3CashDiscrepancyRecount AFTER INSERT AS
            BEGIN
                IF EXISTS(SELECT 1 FROM inserted i
                    WHERE NOT EXISTS(
                        SELECT 1 FROM dbo.B01E3CashDiscrepancy c
                        JOIN dbo.B01E3CashDiscrepancyAction a ON a.TenantId=c.TenantId AND a.CaseId=c.CaseId
                            AND a.ActionId=i.ApprovalId AND a.Kind='APPROVE_RECOUNT'
                        JOIN dbo.B01E3CashDiscrepancyAction p ON p.TenantId=a.TenantId AND p.CaseId=a.CaseId
                            AND p.ActionId=a.ParentId AND p.Kind='PROPOSE_RECOUNT'
                        JOIN dbo.B01E3CashDiscrepancyAction r ON r.TenantId=p.TenantId AND r.CaseId=p.CaseId
                            AND r.ActionId=p.ParentId AND r.Kind='REPORT' AND r.ActorId=c.Assignee
                        JOIN dbo.CashHandoverOffer o ON o.TenantId=c.TenantId AND o.Id=c.OfferId
                        JOIN dbo.BusinessSource s ON s.TenantId=i.TenantId AND s.Id=i.SourceId AND s.ActorId COLLATE Latin1_General_100_BIN2=i.CountedBy
                        WHERE c.TenantId=i.TenantId AND c.CaseId=i.CaseId AND c.TripId=i.TripId
                            AND c.OfferId=i.OfferId AND c.OfferedAmount=i.OfferedAmount
                            AND i.EvidenceRef<>c.EvidenceRef
                            AND p.ActorId COLLATE Latin1_General_100_CI_AS<>a.ActorId COLLATE Latin1_General_100_CI_AS
                            AND p.ActorId COLLATE Latin1_General_100_CI_AS NOT IN
                                (c.CountedBy COLLATE Latin1_General_100_CI_AS,c.Assignee COLLATE Latin1_General_100_CI_AS,
                                 o.OfferedBy COLLATE Latin1_General_100_CI_AS)
                            AND a.ActorId COLLATE Latin1_General_100_CI_AS NOT IN
                                (c.CountedBy COLLATE Latin1_General_100_CI_AS,c.Assignee COLLATE Latin1_General_100_CI_AS,
                                 o.OfferedBy COLLATE Latin1_General_100_CI_AS)
                            AND i.CountedBy COLLATE Latin1_General_100_CI_AS NOT IN
                                (p.ActorId COLLATE Latin1_General_100_CI_AS,a.ActorId COLLATE Latin1_General_100_CI_AS,
                                 o.OfferedBy COLLATE Latin1_General_100_CI_AS)
                            AND NOT EXISTS(SELECT 1 FROM dbo.B01E3CashDiscrepancyAction newer
                                WHERE newer.TenantId=a.TenantId AND newer.CaseId=a.CaseId AND newer.EventNo>a.EventNo)
                            AND NOT EXISTS(SELECT 1 FROM dbo.CashHandoverAcceptance accepted
                                WHERE accepted.TenantId=c.TenantId AND accepted.OfferId=c.OfferId)))
                    THROW 52097,'W3C recount requires the latest independent disposition and original offer.',1;
            END;
            """);
        Execute.Sql("""
            ALTER TRIGGER dbo.TR_B01E3CashDiscrepancy_NoPosting
            ON dbo.BusinessSourceLine AFTER INSERT AS
            BEGIN
                IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.BusinessSource s
                    ON s.TenantId=i.TenantId AND s.Id=i.BusinessSourceId
                    WHERE s.SourceKind IN (N'CASH_HANDOVER_DISCREPANCY',N'CASH_HANDOVER_RECOUNT_MISMATCH'))
                    THROW 52092,'W3C nonfinancial evidence cannot create posting lines.',1;
            END;
            """);
        Execute.Sql("""
            ALTER TRIGGER dbo.TR_B01E3CashDiscrepancy_AcceptanceFence
            ON dbo.CashHandoverAcceptance AFTER INSERT AS
            BEGIN
                IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.B01E3CashDiscrepancy c
                    ON c.TenantId=i.TenantId AND c.OfferId=i.OfferId
                    WHERE NOT EXISTS(
                        SELECT 1 FROM dbo.B01E3CashDiscrepancyRecount r
                        JOIN dbo.CashierCountEvidence e ON e.TenantId=r.TenantId AND e.EvidenceRef=r.VerifiedCountRef
                        JOIN dbo.B01E3CashDiscrepancyAction a ON a.TenantId=r.TenantId AND a.CaseId=r.CaseId
                            AND a.ActionId=r.ApprovalId AND a.Kind='APPROVE_RECOUNT'
                        WHERE r.TenantId=i.TenantId AND r.CaseId=c.CaseId AND r.SourceId=i.Id
                            AND r.TripId=i.TripId AND r.OfferId=i.OfferId
                            AND r.SourceKind=N'CASH_HANDOVER_ACCEPT' AND r.CountedAmount=i.AcceptedAmount
                            AND r.OfferedAmount=i.AcceptedAmount AND r.CountedBy=i.AcceptedBy COLLATE Latin1_General_100_BIN2
                            AND r.VerifiedCountRef=i.EvidenceRef AND e.VerificationStatus='VERIFIED'
                            AND e.TripId=i.TripId AND e.CountedAmount=i.AcceptedAmount AND e.CountedBy COLLATE Latin1_General_100_BIN2=i.AcceptedBy COLLATE Latin1_General_100_BIN2
                            AND NOT EXISTS(SELECT 1 FROM dbo.B01E3CashDiscrepancyAction newer
                                WHERE newer.TenantId=a.TenantId AND newer.CaseId=a.CaseId AND newer.EventNo>a.EventNo)))
                    THROW 52093,'W3C unresolved discrepancy requires approved exact physical recount.',1;
            END;
            """);
    }

    public override void Down() => throw new NotSupportedException("Forward-only synthetic DEV migration.");
}
