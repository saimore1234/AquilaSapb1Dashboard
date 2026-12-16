-- Rolls back 039: removes the level, MOQ and forecast columns (their values are lost; nothing else changes).
IF COL_LENGTH('dbo.PpcMrpRequirements', 'ManageByWarehouse') IS NOT NULL
    ALTER TABLE dbo.PpcMrpRequirements DROP COLUMN ManageByWarehouse, MinInventory, MaxInventory, RequiredLevel, DemandNet, ReplenishQty, PlanningTarget, SapMoq, SapMultiple, AdjustmentReason, LevelsNote;
IF COL_LENGTH('dbo.PpcMrpRuns', 'IncludeForecast') IS NOT NULL
BEGIN
    DECLARE @df NVARCHAR(200) = (SELECT d.name FROM sys.default_constraints d JOIN sys.columns c ON c.default_object_id = d.object_id
        WHERE d.parent_object_id = OBJECT_ID('dbo.PpcMrpRuns') AND c.name = 'IncludeForecast');
    IF @df IS NOT NULL EXEC('ALTER TABLE dbo.PpcMrpRuns DROP CONSTRAINT [' + @df + ']');
    ALTER TABLE dbo.PpcMrpRuns DROP COLUMN IncludeForecast, ForecastFrom, ForecastTo, ForecastSource, SalesOrderDemand, ForecastDemand, ForecastConsumed, ForecastRemaining, ReplenishTarget;
END
IF COL_LENGTH('dbo.PpcMrpProposals', 'AdjustmentReason') IS NOT NULL
    ALTER TABLE dbo.PpcMrpProposals DROP COLUMN DemandNet, ReplenishQty, PlanningTarget, AdjustmentReason;
