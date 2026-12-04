-- Rollback of 035_PpcOperationOverlap.sql. Operations lose the overlap flag; the application before 035 lets every step start on handed-over units.
DECLARE @t SYSNAME, @df SYSNAME, @sql NVARCHAR(400);
DECLARE tables CURSOR LOCAL FAST_FORWARD FOR SELECT name FROM (VALUES ('PpcWorkOrderOperations'), ('PpcRoutingOperations'), ('PpcBomOperations')) v(name);
OPEN tables;
FETCH NEXT FROM tables INTO @t;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF COL_LENGTH('dbo.' + @t, 'AllowOverlap') IS NOT NULL
    BEGIN
        SELECT @df = d.name FROM sys.default_constraints d JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
        WHERE d.parent_object_id = OBJECT_ID('dbo.' + @t) AND c.name = 'AllowOverlap';
        IF @df IS NOT NULL BEGIN SET @sql = N'ALTER TABLE dbo.' + QUOTENAME(@t) + N' DROP CONSTRAINT ' + QUOTENAME(@df); EXEC (@sql); END
        SET @sql = N'ALTER TABLE dbo.' + QUOTENAME(@t) + N' DROP COLUMN AllowOverlap'; EXEC (@sql);
        SET @df = NULL;
    END
    FETCH NEXT FROM tables INTO @t;
END
CLOSE tables; DEALLOCATE tables;
