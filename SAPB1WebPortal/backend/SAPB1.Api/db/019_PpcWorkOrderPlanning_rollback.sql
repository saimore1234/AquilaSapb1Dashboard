-- Removes the 019 columns. Reversal marks are lost, so reversed reports would count again: back up first, and do not run
-- this while reversed reports exist. PlanId / PlanLineId stay nullable (work orders without a plan may exist).
IF EXISTS (SELECT 1 FROM dbo.PpcProductionReports WHERE ReversedAt IS NOT NULL)
    THROW 50019, 'Reversed production reports exist; rolling back would count them again.', 1;
ALTER TABLE dbo.PpcProductionReports DROP COLUMN ReversedAt, ReversedBy, ReversalReason;
ALTER TABLE dbo.PpcWorkOrderOperations DROP COLUMN PlannedStart, PlannedEnd;
ALTER TABLE dbo.PpcWorkOrders DROP COLUMN SourceWarehouse, WipWarehouse, ScrapWarehouse, PlannedStart, PlannedEnd;
