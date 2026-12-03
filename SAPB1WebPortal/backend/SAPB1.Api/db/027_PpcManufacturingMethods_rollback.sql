-- Rollback of 027_PpcManufacturingMethods.sql. Drops the semi-finished table and the columns 027 added (their data is lost; work orders
-- go back to transfer against the work order, transfer to WIP, manual consumption, no process loss).
-- Default and check constraints on the added columns are dropped first, by lookup, because they were created unnamed.

DECLARE @sql NVARCHAR(MAX) = N'';
SELECT @sql += N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(c.object_id)) + N'.' + QUOTENAME(OBJECT_NAME(c.object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(k.name) + N';'
FROM sys.columns c
JOIN (SELECT name, parent_object_id, parent_column_id FROM sys.default_constraints
      UNION ALL SELECT name, parent_object_id, parent_column_id FROM sys.check_constraints) k
  ON k.parent_object_id = c.object_id AND k.parent_column_id = c.column_id
WHERE (c.object_id = OBJECT_ID('dbo.PpcWorkOrders') AND c.name IN ('TransferAgainst','SkipTransfer','Backflush','FgPerOperation'))
   OR (c.object_id = OBJECT_ID('dbo.PpcFinishedGoodsReceipts') AND c.name = 'ProcessLossQty');
EXEC (@sql);

IF OBJECT_ID('dbo.PpcSemiFinishedMoves', 'U') IS NOT NULL DROP TABLE dbo.PpcSemiFinishedMoves;
IF COL_LENGTH('dbo.PpcFinishedGoodsReceipts', 'ProcessLossQty') IS NOT NULL ALTER TABLE dbo.PpcFinishedGoodsReceipts DROP COLUMN ProcessLossQty;
IF COL_LENGTH('dbo.PpcMaterialMovements', 'ReportId') IS NOT NULL ALTER TABLE dbo.PpcMaterialMovements DROP COLUMN ReportId;
IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'OutputItemCode') IS NOT NULL ALTER TABLE dbo.PpcWorkOrderOperations DROP COLUMN OutputItemCode;
IF COL_LENGTH('dbo.PpcWorkOrders', 'FgPerOperation') IS NOT NULL ALTER TABLE dbo.PpcWorkOrders DROP COLUMN FgPerOperation;
IF COL_LENGTH('dbo.PpcWorkOrders', 'Backflush') IS NOT NULL ALTER TABLE dbo.PpcWorkOrders DROP COLUMN Backflush;
IF COL_LENGTH('dbo.PpcWorkOrders', 'SkipTransfer') IS NOT NULL ALTER TABLE dbo.PpcWorkOrders DROP COLUMN SkipTransfer;
IF COL_LENGTH('dbo.PpcWorkOrders', 'TransferAgainst') IS NOT NULL ALTER TABLE dbo.PpcWorkOrders DROP COLUMN TransferAgainst;
