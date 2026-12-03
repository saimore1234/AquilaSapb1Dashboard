-- Rollback of 025_PpcMaterialTransferDocuments.sql. The transfer lines stay as ordinary material movements; only the documents are removed.
-- Take a backup first. SAP is not affected.

IF COL_LENGTH('dbo.PpcMaterialMovements', 'TransferId') IS NOT NULL ALTER TABLE dbo.PpcMaterialMovements DROP COLUMN TransferId;
IF OBJECT_ID('dbo.PpcMaterialTransfers', 'U') IS NOT NULL DROP TABLE dbo.PpcMaterialTransfers;
