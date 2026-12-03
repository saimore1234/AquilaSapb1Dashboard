-- Work order lifecycle: priority and planner on the work order, queue and wait time on its operations, the Closed status (after Completed),
-- and the record of material changes made to a work order (amendments). PORTAL database only; nothing here touches SAP.
-- Additive and safe to re-run. NOT applied automatically: a database administrator runs it after a backup, after 023.
-- Rollback: 024_PpcWorkOrderLifecycle_rollback.sql

IF COL_LENGTH('dbo.PpcWorkOrders', 'Priority') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD Priority NVARCHAR(10) NULL, Planner NVARCHAR(100) NULL;

IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'QueueMinutes') IS NULL
    ALTER TABLE dbo.PpcWorkOrderOperations ADD QueueMinutes DECIMAL(12,2) NULL, WaitMinutes DECIMAL(12,2) NULL;

-- Closed: a completed work order that is finished with administratively; nothing changes on it afterwards
DECLARE @check sysname = (SELECT TOP 1 c.name FROM sys.check_constraints c
    WHERE c.parent_object_id = OBJECT_ID('dbo.PpcWorkOrders') AND c.definition LIKE '%Cancelled%' AND c.definition NOT LIKE '%Closed%');
IF @check IS NOT NULL
    EXEC('ALTER TABLE dbo.PpcWorkOrders DROP CONSTRAINT [' + @check + ']; ALTER TABLE dbo.PpcWorkOrders ADD CHECK (Status IN (''Draft'',''Released'',''InProgress'',''OnHold'',''Completed'',''Closed'',''Cancelled''));');

-- every change to a work order's material list, before or after release, with the reason and who approved it
IF OBJECT_ID('dbo.PpcWorkOrderAmendments', 'U') IS NULL
CREATE TABLE dbo.PpcWorkOrderAmendments (
    Id           INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode  NVARCHAR(50)  NOT NULL,
    WorkOrderId  INT           NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    ItemCode     NVARCHAR(50)  NOT NULL,
    FromQty      DECIMAL(19,6) NULL,      -- NULL = the material was added
    ToQty        DECIMAL(19,6) NOT NULL,  -- 0 = the material was removed
    WorkOrderStatus NVARCHAR(12) NOT NULL,
    Reason       NVARCHAR(400) NULL,
    ChangedBy    NVARCHAR(100) NOT NULL,
    ChangedAt    DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME()
);
