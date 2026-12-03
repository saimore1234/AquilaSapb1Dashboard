-- Rollback of 021_PpcMaterialsQuality.sql. Deletes all material movements, finished goods receipts, time logs, quality records, scrap and rework.
-- Take a backup first. Nothing in SAP is affected.

IF OBJECT_ID('dbo.PpcReworkOrders', 'U') IS NOT NULL DROP TABLE dbo.PpcReworkOrders;
IF OBJECT_ID('dbo.PpcScrapEntries', 'U') IS NOT NULL DROP TABLE dbo.PpcScrapEntries;
IF OBJECT_ID('dbo.PpcQualityResults', 'U') IS NOT NULL DROP TABLE dbo.PpcQualityResults;
IF OBJECT_ID('dbo.PpcQualityInspections', 'U') IS NOT NULL DROP TABLE dbo.PpcQualityInspections;
IF OBJECT_ID('dbo.PpcQualityTemplateParams', 'U') IS NOT NULL DROP TABLE dbo.PpcQualityTemplateParams;
IF OBJECT_ID('dbo.PpcQualityTemplates', 'U') IS NOT NULL DROP TABLE dbo.PpcQualityTemplates;
IF OBJECT_ID('dbo.PpcJobCardTimeLogs', 'U') IS NOT NULL DROP TABLE dbo.PpcJobCardTimeLogs;
IF OBJECT_ID('dbo.PpcFinishedGoodsReceipts', 'U') IS NOT NULL DROP TABLE dbo.PpcFinishedGoodsReceipts;
IF OBJECT_ID('dbo.PpcMaterialMovements', 'U') IS NOT NULL DROP TABLE dbo.PpcMaterialMovements;

IF COL_LENGTH('dbo.PpcJobCards', 'PlannedStart') IS NOT NULL
    ALTER TABLE dbo.PpcJobCards DROP COLUMN PlannedStart, PlannedEnd, Instructions;

IF COL_LENGTH('dbo.PpcProductionReports', 'Shift') IS NOT NULL
    ALTER TABLE dbo.PpcProductionReports DROP COLUMN Shift;
