-- Work orders made straight from a BOM (Manufacturing phase 1): the sales order line a work order is planned against, the request key that
-- makes a repeated "Create" store one work order, and whether the order exploded the BOM over several levels.
-- PORTAL database only: nothing here touches SAP. Additive and safe to re-run. Run after 033, after a backup.
-- Rollback: 034_PpcWorkOrderDemand_rollback.sql

-- the SAP sales order line (DocEntry + LineNum) a work order made outside a production plan is planned against; NULL = planned without a sales order
IF COL_LENGTH('dbo.PpcWorkOrders', 'SoDocEntry') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD SoDocEntry INT NULL;
IF COL_LENGTH('dbo.PpcWorkOrders', 'SoLineNum') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD SoLineNum INT NULL;

-- one key per Create click: the same submission sent twice (double click, network retry) is stored once
IF COL_LENGTH('dbo.PpcWorkOrders', 'RequestKey') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD RequestKey NVARCHAR(40) NULL;

-- the "Use multi-level BOM" choice made on the work order; NULL = the BOM's own setting (orders made before 034)
IF COL_LENGTH('dbo.PpcWorkOrders', 'UseMultiLevel') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD UseMultiLevel BIT NULL;

-- run through EXEC so the indexes compile after the columns exist (the script is one batch)

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.PpcWorkOrders') AND name = 'UX_PpcWorkOrders_RequestKey')
    EXEC (N'CREATE UNIQUE INDEX UX_PpcWorkOrders_RequestKey ON dbo.PpcWorkOrders (CompanyCode, RequestKey) WHERE RequestKey IS NOT NULL');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.PpcWorkOrders') AND name = 'IX_PpcWorkOrders_SalesLine')
    EXEC (N'CREATE INDEX IX_PpcWorkOrders_SalesLine ON dbo.PpcWorkOrders (CompanyCode, SoDocEntry, SoLineNum) WHERE SoDocEntry IS NOT NULL');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.PpcWorkOrders') AND name = 'IX_PpcWorkOrders_Bom')
    EXEC (N'CREATE INDEX IX_PpcWorkOrders_Bom ON dbo.PpcWorkOrders (CompanyCode, BomSource, BomRef)');
