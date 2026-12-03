-- Rollback of 024_PpcWorkOrderLifecycle.sql. Take a backup first. Closed work orders are set back to Completed. SAP is not affected.

IF OBJECT_ID('dbo.PpcWorkOrderAmendments', 'U') IS NOT NULL DROP TABLE dbo.PpcWorkOrderAmendments;
UPDATE dbo.PpcWorkOrders SET Status = 'Completed' WHERE Status = 'Closed';
DECLARE @check sysname = (SELECT TOP 1 c.name FROM sys.check_constraints c WHERE c.parent_object_id = OBJECT_ID('dbo.PpcWorkOrders') AND c.definition LIKE '%Closed%');
IF @check IS NOT NULL
    EXEC('ALTER TABLE dbo.PpcWorkOrders DROP CONSTRAINT [' + @check + ']; ALTER TABLE dbo.PpcWorkOrders ADD CHECK (Status IN (''Draft'',''Released'',''InProgress'',''OnHold'',''Completed'',''Cancelled''));');
IF COL_LENGTH('dbo.PpcWorkOrders', 'Priority') IS NOT NULL ALTER TABLE dbo.PpcWorkOrders DROP COLUMN Priority, Planner;
IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'QueueMinutes') IS NOT NULL ALTER TABLE dbo.PpcWorkOrderOperations DROP COLUMN QueueMinutes, WaitMinutes;
