using FluentMigrator;

namespace FmcgDms.Api.Persistence;

// Independent forward-only sidecar. No mutation of 01A/01B receipt/opening facts.
[Migration(Version, "DEV-SALES-READY-01A source-bound A stock preparation")]
[FluentMigrator.Tags(Profile)]
public sealed class App03SalesStockReadySchema : Migration
{
    public const long Version = 202611300003;
    internal const string Profile = "App03SalesStockReady";

    public override void Up()
    {
        Execute.Sql("""
            ALTER TABLE dbo.App03ReceiptReadiness ADD CONSTRAINT UQ_App03ReceiptReadiness_PairSource
                UNIQUE(TenantId,Id,LocationId,SkuId);
            CREATE TABLE dbo.App03SalesStockReady (
                TenantId nvarchar(64) NOT NULL,
                Id uniqueidentifier NOT NULL,
                ReadinessId uniqueidentifier NOT NULL,
                LocationId uniqueidentifier NOT NULL,
                SkuId uniqueidentifier NOT NULL,
                ActorId nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
                CommandId uniqueidentifier NOT NULL,
                WarehouseVersion varchar(16) NOT NULL,
                BaseUom nvarchar(24) NOT NULL,
                BaseStep decimal(18,3) NOT NULL CHECK(BaseStep>0),
                Quantity decimal(18,3) NOT NULL CHECK(Quantity>0),
                CostAmount decimal(19,4) NOT NULL CHECK(CostAmount>0),
                BusinessDate date NOT NULL,
                PreparedAtUtc datetime2(7) NOT NULL,
                CONSTRAINT PK_App03SalesStockReady PRIMARY KEY(TenantId,Id),
                CONSTRAINT UQ_App03SalesStockReady_Readiness UNIQUE(TenantId,ReadinessId),
                CONSTRAINT UQ_App03SalesStockReady_Sku UNIQUE(TenantId,SkuId),
                CONSTRAINT UQ_App03SalesStockReady_Warehouse UNIQUE(TenantId,LocationId),
                CONSTRAINT UQ_App03SalesStockReady_Command UNIQUE(TenantId,ActorId,CommandId),
                CONSTRAINT FK_App03SalesStockReady_Readiness FOREIGN KEY(TenantId,ReadinessId,LocationId,SkuId)
                    REFERENCES dbo.App03ReceiptReadiness(TenantId,Id,LocationId,SkuId),
                CONSTRAINT FK_App03SalesStockReady_Command FOREIGN KEY(TenantId,ActorId,CommandId)
                    REFERENCES dbo.C1Command(TenantId,ActorId,CommandId)
            );
            """);
        Execute.Sql("""
            CREATE TRIGGER dbo.TR_App03SalesStockReady_Immutable
                ON dbo.App03SalesStockReady INSTEAD OF UPDATE, DELETE AS
                THROW 51029, 'A stock readiness evidence is immutable.', 1;
            """);
    }

    public override void Down() => throw new NotSupportedException("Use the nonce-owned scratch reset.");
}
