using FluentMigrator;

namespace FmcgDms.Api.Persistence;

// Additive to the guarded APP-03 profile only. The original F03/physical openings stay immutable.
[Migration(Version, "DEV-GOODS-RECEIPT-01A source-bound warehouse inbound")]
[FluentMigrator.Tags(Profile)]
public sealed class App03GoodsReceiptSchema : Migration
{
    public const long Version = 202611300001;
    internal const string Profile = "App03GoodsReceipt";

    public override void Up()
    {
        Execute.Sql("""
            ALTER TABLE dbo.BusinessSourceLine ADD CONSTRAINT UQ_BusinessSourceLine_ReceiptIdentity
                UNIQUE (TenantId,Id,BusinessSourceId,LineNumber,SkuId,BaseQuantity,Amount);
            ALTER TABLE dbo.F03Lot ADD CONSTRAINT UQ_F03Lot_TenantSkuId UNIQUE (TenantId,SkuId,Id);
            CREATE TABLE dbo.App03GoodsReceipt (
                TenantId nvarchar(64) NOT NULL,
                SourceId uniqueidentifier NOT NULL,
                LocationId uniqueidentifier NOT NULL,
                BusinessDate date NOT NULL,
                Note nvarchar(500) NULL,
                CONSTRAINT PK_App03GoodsReceipt PRIMARY KEY (TenantId,SourceId),
                CONSTRAINT UQ_App03GoodsReceipt_Location UNIQUE (TenantId,SourceId,LocationId),
                CONSTRAINT FK_App03GoodsReceipt_Source FOREIGN KEY (TenantId,SourceId)
                    REFERENCES dbo.BusinessSource(TenantId,Id),
                CONSTRAINT FK_App03GoodsReceipt_Location FOREIGN KEY (TenantId,LocationId)
                    REFERENCES dbo.StockLocation(TenantId,Id)
            );
            CREATE TABLE dbo.App03GoodsReceiptLine (
                TenantId nvarchar(64) NOT NULL,
                SourceId uniqueidentifier NOT NULL,
                SourceLineId uniqueidentifier NOT NULL,
                LineNumber int NOT NULL,
                SkuId uniqueidentifier NOT NULL,
                LocationId uniqueidentifier NOT NULL,
                LotId uniqueidentifier NOT NULL,
                BaseUom nvarchar(24) NOT NULL,
                BaseStep decimal(18,3) NOT NULL CHECK (BaseStep>0),
                Quantity decimal(18,3) NOT NULL CHECK (Quantity>0),
                UnitCost decimal(19,4) NOT NULL CHECK (UnitCost>0 AND UnitCost=FLOOR(UnitCost)),
                Amount decimal(19,4) NOT NULL CHECK (Amount>0 AND Amount=FLOOR(Amount)),
                CONSTRAINT PK_App03GoodsReceiptLine PRIMARY KEY (TenantId,SourceLineId),
                CONSTRAINT UQ_App03GoodsReceiptLine_Lot UNIQUE (TenantId,SourceId,LotId),
                CONSTRAINT FK_App03GoodsReceiptLine_Header FOREIGN KEY (TenantId,SourceId,LocationId)
                    REFERENCES dbo.App03GoodsReceipt(TenantId,SourceId,LocationId),
                CONSTRAINT FK_App03GoodsReceiptLine_Source FOREIGN KEY
                    (TenantId,SourceLineId,SourceId,LineNumber,SkuId,Quantity,Amount)
                    REFERENCES dbo.BusinessSourceLine(TenantId,Id,BusinessSourceId,LineNumber,SkuId,BaseQuantity,Amount),
                CONSTRAINT FK_App03GoodsReceiptLine_Lot FOREIGN KEY (TenantId,SkuId,LotId)
                    REFERENCES dbo.F03Lot(TenantId,SkuId,Id)
            );
            CREATE INDEX IX_App03GoodsReceiptLine_LocationLot
                ON dbo.App03GoodsReceiptLine(TenantId,LocationId,LotId) INCLUDE (Quantity);
            """);
        foreach (string table in new[] { "App03GoodsReceipt", "App03GoodsReceiptLine" })
            Execute.Sql($"""
                CREATE TRIGGER dbo.TR_{table}_Immutable ON dbo.{table} INSTEAD OF UPDATE, DELETE AS
                    THROW 51029, 'Goods receipt source evidence is immutable.', 1;
                """);
        Execute.Sql("""
            CREATE VIEW dbo.App03LotReceiptBasis AS
            SELECT TenantId,LotId,LocationId,CONVERT(decimal(28,3),SUM(Quantity)) AS Quantity
            FROM (
                SELECT TenantId,LotId,LocationId,Quantity FROM dbo.F03LotOpening
                UNION ALL
                SELECT TenantId,LotId,LocationId,Quantity FROM dbo.App03GoodsReceiptLine
            ) facts GROUP BY TenantId,LotId,LocationId;
            """);
    }

    public override void Down() => throw new NotSupportedException("Use the nonce-owned scratch reset.");
}
