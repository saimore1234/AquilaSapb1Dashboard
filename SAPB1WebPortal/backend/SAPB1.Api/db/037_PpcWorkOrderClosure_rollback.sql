-- Rollback of 037_PpcWorkOrderClosure.sql. Closure records, closure/reopening requests and the closure settings are removed.
-- Work orders keep their status: a work order that was Closed stays Closed (the application before 037 has no reopening).
-- Safe to re-run.
IF OBJECT_ID('dbo.PpcWorkOrderClosures') IS NOT NULL DROP TABLE dbo.PpcWorkOrderClosures;
IF OBJECT_ID('dbo.PpcWorkOrderClosureRequests') IS NOT NULL DROP TABLE dbo.PpcWorkOrderClosureRequests;

DECLARE @c SYSNAME, @k SYSNAME, @sql NVARCHAR(400);
DECLARE cols CURSOR LOCAL FAST_FORWARD FOR SELECT name FROM (VALUES ('RequireZeroWipBeforeClose'), ('AllowProductionVariance'), ('ProductionVarianceTolerancePct'),
    ('AllowMaterialVariance'), ('MaterialVarianceTolerancePct'), ('ApproveProductionVariance'), ('ApproveMaterialVariance'), ('ApproveCostVariance'),
    ('CostVarianceTolerancePct'), ('AllowReopen'), ('ApproveReopen')) v(name);
OPEN cols;
FETCH NEXT FROM cols INTO @c;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF COL_LENGTH('dbo.PpcManufacturingSettings', @c) IS NOT NULL
    BEGIN
        -- the column's default and check constraints first, then the column
        WHILE 1 = 1
        BEGIN
            SET @k = NULL;
            SELECT TOP 1 @k = k.name FROM (
                SELECT d.name, d.parent_object_id, d.parent_column_id FROM sys.default_constraints d
                UNION ALL SELECT ck.name, ck.parent_object_id, ck.parent_column_id FROM sys.check_constraints ck) k
            JOIN sys.columns col ON col.object_id = k.parent_object_id AND col.column_id = k.parent_column_id
            WHERE k.parent_object_id = OBJECT_ID('dbo.PpcManufacturingSettings') AND col.name = @c;
            IF @k IS NULL BREAK;
            SET @sql = N'ALTER TABLE dbo.PpcManufacturingSettings DROP CONSTRAINT ' + QUOTENAME(@k); EXEC (@sql);
        END
        SET @sql = N'ALTER TABLE dbo.PpcManufacturingSettings DROP COLUMN ' + QUOTENAME(@c); EXEC (@sql);
    END
    FETCH NEXT FROM cols INTO @c;
END
CLOSE cols; DEALLOCATE cols;
