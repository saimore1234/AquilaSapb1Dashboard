-- Rollback of 030_PpcCalculationEngines.sql. Removes only the columns 030 added. Back up first: the values in them are lost.
IF COL_LENGTH('dbo.PpcWorkstations', 'OverheadRatePerHour') IS NOT NULL ALTER TABLE dbo.PpcWorkstations DROP COLUMN OverheadRatePerHour;
IF COL_LENGTH('dbo.PpcWorkstations', 'LabourRatePerHour') IS NOT NULL ALTER TABLE dbo.PpcWorkstations DROP COLUMN LabourRatePerHour;
IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'FixedTime') IS NOT NULL
BEGIN
    DECLARE @df_PpcWorkOrderOperations NVARCHAR(200) = (SELECT dc.name FROM sys.default_constraints dc JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
        WHERE dc.parent_object_id = OBJECT_ID('dbo.PpcWorkOrderOperations') AND c.name = 'FixedTime');
    IF @df_PpcWorkOrderOperations IS NOT NULL EXEC('ALTER TABLE dbo.PpcWorkOrderOperations DROP CONSTRAINT [' + @df_PpcWorkOrderOperations + ']');
    ALTER TABLE dbo.PpcWorkOrderOperations DROP COLUMN FixedTime;
END
IF COL_LENGTH('dbo.PpcBomOperations', 'FixedTime') IS NOT NULL
BEGIN
    DECLARE @df_PpcBomOperations NVARCHAR(200) = (SELECT dc.name FROM sys.default_constraints dc JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
        WHERE dc.parent_object_id = OBJECT_ID('dbo.PpcBomOperations') AND c.name = 'FixedTime');
    IF @df_PpcBomOperations IS NOT NULL EXEC('ALTER TABLE dbo.PpcBomOperations DROP CONSTRAINT [' + @df_PpcBomOperations + ']');
    ALTER TABLE dbo.PpcBomOperations DROP COLUMN FixedTime;
END
IF COL_LENGTH('dbo.PpcMrpRequirements', 'LateSupply') IS NOT NULL ALTER TABLE dbo.PpcMrpRequirements DROP COLUMN LateSupply;
IF COL_LENGTH('dbo.PpcMrpRequirements', 'CalculationJson') IS NOT NULL ALTER TABLE dbo.PpcMrpRequirements DROP COLUMN CalculationJson;
IF COL_LENGTH('dbo.PpcItemPlanning', 'ProcessLossPercent') IS NOT NULL ALTER TABLE dbo.PpcItemPlanning DROP COLUMN ProcessLossPercent;
IF COL_LENGTH('dbo.PpcItemPlanning', 'MaxOrderQty') IS NOT NULL ALTER TABLE dbo.PpcItemPlanning DROP COLUMN MaxOrderQty;
