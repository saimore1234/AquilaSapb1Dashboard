-- Rollback of 031_PpcBatchSelection.sql. Removes only what 031 added. Back up first: the batch dates of finished goods receipts are lost.
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcMaterialMovements_Batch' AND object_id = OBJECT_ID('dbo.PpcMaterialMovements'))
    DROP INDEX IX_PpcMaterialMovements_Batch ON dbo.PpcMaterialMovements;
IF COL_LENGTH('dbo.PpcFinishedGoodsReceipts', 'BatchIsNew') IS NOT NULL ALTER TABLE dbo.PpcFinishedGoodsReceipts DROP COLUMN BatchIsNew;
IF COL_LENGTH('dbo.PpcFinishedGoodsReceipts', 'BatchExpiryDate') IS NOT NULL ALTER TABLE dbo.PpcFinishedGoodsReceipts DROP COLUMN BatchExpiryDate;
IF COL_LENGTH('dbo.PpcFinishedGoodsReceipts', 'BatchManufacturingDate') IS NOT NULL ALTER TABLE dbo.PpcFinishedGoodsReceipts DROP COLUMN BatchManufacturingDate;
