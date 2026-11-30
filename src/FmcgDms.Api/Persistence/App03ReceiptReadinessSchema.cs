using FluentMigrator;

namespace FmcgDms.Api.Persistence;

// Independent additive sidecar after 01A. Never modify the historical opening.
[Migration(Version, "DEV-GOODS-RECEIPT-01B receive-only readiness")]
[FluentMigrator.Tags(Profile)]
public sealed class App03ReceiptReadinessSchema : Migration
{
    public const long Version = 202611300002;
    internal const string Profile = "App03ReceiptReadiness";

    public override void Up()
    {
        Execute.Sql("""
            CREATE TABLE dbo.App03ReceiptReadiness (
                TenantId nvarchar(64) NOT NULL,
                LocationId uniqueidentifier NOT NULL,
                SkuId uniqueidentifier NOT NULL,
                Id uniqueidentifier NOT NULL,
                ActorId nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
                CommandId uniqueidentifier NOT NULL,
                WarehouseVersion varchar(16) NOT NULL,
                BaseUom nvarchar(24) NOT NULL,
                BaseStep decimal(18,3) NOT NULL CHECK (BaseStep>0),
                PreparedAtUtc datetime2(7) NOT NULL,
                CONSTRAINT PK_App03ReceiptReadiness PRIMARY KEY (TenantId,LocationId,SkuId),
                CONSTRAINT UQ_App03ReceiptReadiness_Id UNIQUE (TenantId,Id),
                CONSTRAINT FK_App03ReceiptReadiness_Opening FOREIGN KEY (TenantId,LocationId,SkuId)
                    REFERENCES dbo.PhysicalStockOpening(TenantId,StockLocationId,SkuId),
                CONSTRAINT FK_App03ReceiptReadiness_Command FOREIGN KEY (TenantId,ActorId,CommandId)
                    REFERENCES dbo.C1Command(TenantId,ActorId,CommandId)
            );
            CREATE INDEX IX_App03ReceiptReadiness_Sku
                ON dbo.App03ReceiptReadiness(TenantId,SkuId) INCLUDE (BaseStep);
            """);
        Execute.Sql("""
            CREATE TRIGGER dbo.TR_App03ReceiptReadiness_Immutable
                ON dbo.App03ReceiptReadiness INSTEAD OF UPDATE, DELETE AS
                THROW 51029, 'Receive-only readiness evidence is immutable.', 1;
            """);
    }

    public override void Down() => throw new NotSupportedException("Use the nonce-owned scratch reset.");
}
