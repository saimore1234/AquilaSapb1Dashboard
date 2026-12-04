-- Rollback of 034_PpcWorkOrderDemand.sql. Work orders keep their item, quantity, BOM copy and status; they lose the sales order line they
-- were planned against (SalesOrderNum and CustomerCode stay), their request key and the multi-level choice.
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.PpcWorkOrders') AND name = 'IX_PpcWorkOrders_Bom') DROP INDEX IX_PpcWorkOrders_Bom ON dbo.PpcWorkOrders;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.PpcWorkOrders') AND name = 'IX_PpcWorkOrders_SalesLine') DROP INDEX IX_PpcWorkOrders_SalesLine ON dbo.PpcWorkOrders;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.PpcWorkOrders') AND name = 'UX_PpcWorkOrders_RequestKey') DROP INDEX UX_PpcWorkOrders_RequestKey ON dbo.PpcWorkOrders;
IF COL_LENGTH('dbo.PpcWorkOrders', 'UseMultiLevel') IS NOT NULL ALTER TABLE dbo.PpcWorkOrders DROP COLUMN UseMultiLevel;
IF COL_LENGTH('dbo.PpcWorkOrders', 'RequestKey') IS NOT NULL ALTER TABLE dbo.PpcWorkOrders DROP COLUMN RequestKey;
IF COL_LENGTH('dbo.PpcWorkOrders', 'SoLineNum') IS NOT NULL ALTER TABLE dbo.PpcWorkOrders DROP COLUMN SoLineNum;
IF COL_LENGTH('dbo.PpcWorkOrders', 'SoDocEntry') IS NOT NULL ALTER TABLE dbo.PpcWorkOrders DROP COLUMN SoDocEntry;
