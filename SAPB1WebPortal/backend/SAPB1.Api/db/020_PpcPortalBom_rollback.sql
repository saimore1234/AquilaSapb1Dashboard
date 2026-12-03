-- Rollback of 020_PpcPortalBom.sql. Deletes every portal BOM and the BOM snapshot columns of work orders.
-- Take a backup first. Work orders keep their materials and operations; only the BOM reference and snapshot are lost.

IF OBJECT_ID('dbo.PpcBomOperations', 'U') IS NOT NULL DROP TABLE dbo.PpcBomOperations;
IF OBJECT_ID('dbo.PpcBomItems', 'U') IS NOT NULL DROP TABLE dbo.PpcBomItems;
IF OBJECT_ID('dbo.PpcBoms', 'U') IS NOT NULL DROP TABLE dbo.PpcBoms;

IF COL_LENGTH('dbo.PpcWorkOrders', 'BomSource') IS NOT NULL
    ALTER TABLE dbo.PpcWorkOrders DROP COLUMN BomSource, BomRef, BomVersion, BomSnapshot;

IF COL_LENGTH('dbo.PpcWorkOrderMaterials', 'ScrapPercent') IS NOT NULL
BEGIN
    DECLARE @sql NVARCHAR(MAX) = N'';
    SELECT @sql += N'ALTER TABLE dbo.PpcWorkOrderMaterials DROP CONSTRAINT ' + QUOTENAME(dc.name) + N';'
    FROM sys.default_constraints dc JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
    WHERE dc.parent_object_id = OBJECT_ID('dbo.PpcWorkOrderMaterials') AND c.name IN ('ScrapPercent', 'Rate');
    EXEC (@sql);
    ALTER TABLE dbo.PpcWorkOrderMaterials DROP COLUMN ScrapPercent, Rate, OperationSeq;
END

IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'BatchSize') IS NOT NULL
BEGIN
    DECLARE @sql2 NVARCHAR(MAX) = N'';
    SELECT @sql2 += N'ALTER TABLE dbo.PpcWorkOrderOperations DROP CONSTRAINT ' + QUOTENAME(dc.name) + N';'
    FROM sys.default_constraints dc JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
    WHERE dc.parent_object_id = OBJECT_ID('dbo.PpcWorkOrderOperations') AND c.name IN ('BatchSize', 'HourRate');
    EXEC (@sql2);
    ALTER TABLE dbo.PpcWorkOrderOperations DROP COLUMN BatchSize, HourRate, DependsOnSeq;
END
