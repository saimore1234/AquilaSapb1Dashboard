-- Work order creation and corrections: optional production plan, warehouses, planned dates, reversal of production reports.
-- PORTAL database only. Additive and safe to re-run; run after 018, after a backup.
-- Rollback: 019_PpcWorkOrderPlanning_rollback.sql

ALTER TABLE dbo.PpcWorkOrders ALTER COLUMN PlanId INT NULL;
ALTER TABLE dbo.PpcWorkOrders ALTER COLUMN PlanLineId INT NULL;

IF COL_LENGTH('dbo.PpcWorkOrders', 'SourceWarehouse') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD SourceWarehouse NVARCHAR(20) NULL, WipWarehouse NVARCHAR(20) NULL, ScrapWarehouse NVARCHAR(20) NULL, PlannedStart DATE NULL, PlannedEnd DATE NULL;

IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'PlannedStart') IS NULL
    ALTER TABLE dbo.PpcWorkOrderOperations ADD PlannedStart DATE NULL, PlannedEnd DATE NULL;

-- a wrong report is never edited or deleted: it is marked reversed, with who, when and why
IF COL_LENGTH('dbo.PpcProductionReports', 'ReversedAt') IS NULL
    ALTER TABLE dbo.PpcProductionReports ADD ReversedAt DATETIME2 NULL, ReversedBy NVARCHAR(100) NULL, ReversalReason NVARCHAR(400) NULL;
