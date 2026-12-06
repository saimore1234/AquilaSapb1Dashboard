-- Rolls back 038_PpcBatchGenealogy.sql. Safe to re-run. The genealogy, inspection batch lines and batch quality events are removed with their tables;
-- the batch columns of scrap and rework are dropped (the scrap and rework records themselves are kept).
IF OBJECT_ID('dbo.PpcBatchGenealogy', 'U') IS NOT NULL DROP TABLE dbo.PpcBatchGenealogy;
IF OBJECT_ID('dbo.PpcQualityInspectionBatches', 'U') IS NOT NULL DROP TABLE dbo.PpcQualityInspectionBatches;
IF OBJECT_ID('dbo.PpcBatchQualityEvents', 'U') IS NOT NULL DROP TABLE dbo.PpcBatchQualityEvents;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcScrap_Batch' AND object_id = OBJECT_ID('dbo.PpcScrapEntries')) DROP INDEX IX_PpcScrap_Batch ON dbo.PpcScrapEntries;
IF COL_LENGTH('dbo.PpcScrapEntries', 'BatchAllocation') IS NOT NULL
BEGIN
    DECLARE @k SYSNAME, @sql NVARCHAR(400);
    SELECT @k = d.name FROM sys.default_constraints d JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
        WHERE d.parent_object_id = OBJECT_ID('dbo.PpcScrapEntries') AND c.name = 'BatchAllocation';
    IF @k IS NOT NULL BEGIN SET @sql = N'ALTER TABLE dbo.PpcScrapEntries DROP CONSTRAINT ' + QUOTENAME(@k); EXEC (@sql); END
    SET @k = NULL;
    SELECT @k = cc.name FROM sys.check_constraints cc JOIN sys.columns c ON c.object_id = cc.parent_object_id AND c.column_id = cc.parent_column_id
        WHERE cc.parent_object_id = OBJECT_ID('dbo.PpcScrapEntries') AND c.name = 'BatchAllocation';
    IF @k IS NOT NULL BEGIN SET @sql = N'ALTER TABLE dbo.PpcScrapEntries DROP CONSTRAINT ' + QUOTENAME(@k); EXEC (@sql); END
    ALTER TABLE dbo.PpcScrapEntries DROP COLUMN BatchAllocation;
END
IF COL_LENGTH('dbo.PpcScrapEntries', 'BatchNo') IS NOT NULL ALTER TABLE dbo.PpcScrapEntries DROP COLUMN BatchNo;
IF COL_LENGTH('dbo.PpcScrapEntries', 'JobCardId') IS NOT NULL ALTER TABLE dbo.PpcScrapEntries DROP COLUMN JobCardId;
IF COL_LENGTH('dbo.PpcScrapEntries', 'OperationRowId') IS NOT NULL ALTER TABLE dbo.PpcScrapEntries DROP COLUMN OperationRowId;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcRework_Batch' AND object_id = OBJECT_ID('dbo.PpcReworkOrders')) DROP INDEX IX_PpcRework_Batch ON dbo.PpcReworkOrders;
IF COL_LENGTH('dbo.PpcReworkOrders', 'BatchNo') IS NOT NULL ALTER TABLE dbo.PpcReworkOrders DROP COLUMN BatchNo;
IF COL_LENGTH('dbo.PpcReworkOrders', 'ResultBatchNo') IS NOT NULL ALTER TABLE dbo.PpcReworkOrders DROP COLUMN ResultBatchNo;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcReceipts_Batch' AND object_id = OBJECT_ID('dbo.PpcFinishedGoodsReceipts')) DROP INDEX IX_PpcReceipts_Batch ON dbo.PpcFinishedGoodsReceipts;
