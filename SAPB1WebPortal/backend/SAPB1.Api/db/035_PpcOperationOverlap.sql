-- Job card sequencing (Manufacturing phase 2): an operation may start only when the mandatory operation before it is completed, unless the
-- BOM or routing allows it to overlap (start on the good units already handed over, as before 035). The flag is copied into each work order.
-- PORTAL database only: nothing here touches SAP. Additive and safe to re-run. Run after 034, after a backup.
-- Rollback: 035_PpcOperationOverlap_rollback.sql

IF COL_LENGTH('dbo.PpcBomOperations', 'AllowOverlap') IS NULL
    ALTER TABLE dbo.PpcBomOperations ADD AllowOverlap BIT NOT NULL DEFAULT 0;
IF COL_LENGTH('dbo.PpcRoutingOperations', 'AllowOverlap') IS NULL
    ALTER TABLE dbo.PpcRoutingOperations ADD AllowOverlap BIT NOT NULL DEFAULT 0;

-- work orders already released before 035 keep the rule they were released under (overlap allowed); new work orders copy the flag
IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'AllowOverlap') IS NULL
BEGIN
    ALTER TABLE dbo.PpcWorkOrderOperations ADD AllowOverlap BIT NOT NULL DEFAULT 0;
    EXEC (N'UPDATE o SET AllowOverlap = 1 FROM dbo.PpcWorkOrderOperations o JOIN dbo.PpcWorkOrders w ON w.Id = o.WorkOrderId WHERE w.Status IN (''Released'',''InProgress'',''OnHold'')');
END
