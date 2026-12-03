-- Rollback of 026_PpcJobCardExecution.sql. Drops the job card material requests and the columns 026 added (their data is lost).
-- Default and check constraints on the added columns are dropped first, by lookup, because they were created unnamed.

DECLARE @sql NVARCHAR(MAX) = N'';
SELECT @sql += N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(c.object_id)) + N'.' + QUOTENAME(OBJECT_NAME(c.object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(k.name) + N';'
FROM sys.columns c
JOIN (SELECT name, parent_object_id, parent_column_id FROM sys.default_constraints
      UNION ALL SELECT name, parent_object_id, parent_column_id FROM sys.check_constraints) k
  ON k.parent_object_id = c.object_id AND k.parent_column_id = c.column_id
WHERE (c.object_id = OBJECT_ID('dbo.PpcMaterialTransfers') AND c.name IN ('SapStatus','SapAttempts'))
   OR (c.object_id = OBJECT_ID('dbo.PpcProductionReports') AND c.name = 'ScrapQty');
EXEC (@sql);

IF COL_LENGTH('dbo.PpcJobCards', 'CompletionRemarks') IS NOT NULL ALTER TABLE dbo.PpcJobCards DROP COLUMN CompletionRemarks;
IF COL_LENGTH('dbo.PpcJobCards', 'ActualEnd') IS NOT NULL         ALTER TABLE dbo.PpcJobCards DROP COLUMN ActualEnd;
IF COL_LENGTH('dbo.PpcJobCards', 'ActualStart') IS NOT NULL       ALTER TABLE dbo.PpcJobCards DROP COLUMN ActualStart;
IF COL_LENGTH('dbo.PpcProductionReports', 'RejectionReason') IS NOT NULL ALTER TABLE dbo.PpcProductionReports DROP COLUMN RejectionReason;
IF COL_LENGTH('dbo.PpcProductionReports', 'ScrapQty') IS NOT NULL        ALTER TABLE dbo.PpcProductionReports DROP COLUMN ScrapQty;
IF COL_LENGTH('dbo.PpcMaterialMovements', 'ToBin') IS NOT NULL   ALTER TABLE dbo.PpcMaterialMovements DROP COLUMN ToBin;
IF COL_LENGTH('dbo.PpcMaterialMovements', 'FromBin') IS NOT NULL ALTER TABLE dbo.PpcMaterialMovements DROP COLUMN FromBin;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapReversalDocNum') IS NOT NULL   ALTER TABLE dbo.PpcMaterialTransfers DROP COLUMN SapReversalDocNum;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapReversalDocEntry') IS NOT NULL ALTER TABLE dbo.PpcMaterialTransfers DROP COLUMN SapReversalDocEntry;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapPostedAt') IS NOT NULL         ALTER TABLE dbo.PpcMaterialTransfers DROP COLUMN SapPostedAt;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapAttempts') IS NOT NULL         ALTER TABLE dbo.PpcMaterialTransfers DROP COLUMN SapAttempts;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapError') IS NOT NULL            ALTER TABLE dbo.PpcMaterialTransfers DROP COLUMN SapError;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapDocNum') IS NOT NULL           ALTER TABLE dbo.PpcMaterialTransfers DROP COLUMN SapDocNum;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapDocEntry') IS NOT NULL         ALTER TABLE dbo.PpcMaterialTransfers DROP COLUMN SapDocEntry;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapStatus') IS NOT NULL           ALTER TABLE dbo.PpcMaterialTransfers DROP COLUMN SapStatus;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'MaterialRequestId') IS NOT NULL   ALTER TABLE dbo.PpcMaterialTransfers DROP COLUMN MaterialRequestId;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'JobCardId') IS NOT NULL           ALTER TABLE dbo.PpcMaterialTransfers DROP COLUMN JobCardId;
IF OBJECT_ID('dbo.PpcJobCardMaterialRequestLines', 'U') IS NOT NULL DROP TABLE dbo.PpcJobCardMaterialRequestLines;
IF OBJECT_ID('dbo.PpcJobCardMaterialRequests', 'U') IS NOT NULL DROP TABLE dbo.PpcJobCardMaterialRequests;
