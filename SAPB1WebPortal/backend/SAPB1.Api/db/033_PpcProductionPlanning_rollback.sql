-- Rollback of 033_PpcProductionPlanning.sql. Removes the plan's raw-material rows and the added columns.
-- Sub-assembly plan lines stay as ordinary plan lines (they keep item, quantity, warehouse and dates); their work orders are not touched.
IF OBJECT_ID('dbo.PpcPlanMaterials') IS NOT NULL DROP TABLE dbo.PpcPlanMaterials;
IF COL_LENGTH('dbo.PpcPurchaseRequestLines', 'PlanId') IS NOT NULL ALTER TABLE dbo.PpcPurchaseRequestLines DROP COLUMN PlanId;
IF COL_LENGTH('dbo.PpcPurchaseRequests', 'PlanId') IS NOT NULL ALTER TABLE dbo.PpcPurchaseRequests DROP COLUMN PlanId;
IF COL_LENGTH('dbo.PpcPlanLines', 'Uom') IS NOT NULL ALTER TABLE dbo.PpcPlanLines DROP COLUMN Uom;
IF COL_LENGTH('dbo.PpcPlanLines', 'BomVersion') IS NOT NULL ALTER TABLE dbo.PpcPlanLines DROP COLUMN BomVersion;
IF COL_LENGTH('dbo.PpcPlanLines', 'BomRef') IS NOT NULL ALTER TABLE dbo.PpcPlanLines DROP COLUMN BomRef;
IF COL_LENGTH('dbo.PpcPlanLines', 'BomSource') IS NOT NULL ALTER TABLE dbo.PpcPlanLines DROP COLUMN BomSource;
IF COL_LENGTH('dbo.PpcPlanLines', 'ManufacturingType') IS NOT NULL ALTER TABLE dbo.PpcPlanLines DROP COLUMN ManufacturingType;
IF COL_LENGTH('dbo.PpcPlanLines', 'ParentItemCode') IS NOT NULL ALTER TABLE dbo.PpcPlanLines DROP COLUMN ParentItemCode;
DECLARE @df_BomLevel NVARCHAR(256) = (SELECT d.name FROM sys.default_constraints d JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
    WHERE d.parent_object_id = OBJECT_ID('dbo.PpcPlanLines') AND c.name = 'BomLevel');
IF @df_BomLevel IS NOT NULL EXEC (N'ALTER TABLE dbo.PpcPlanLines DROP CONSTRAINT ' + QUOTENAME(@df_BomLevel));
IF COL_LENGTH('dbo.PpcPlanLines', 'BomLevel') IS NOT NULL ALTER TABLE dbo.PpcPlanLines DROP COLUMN BomLevel;
DECLARE @df_LineType NVARCHAR(256) = (SELECT d.name FROM sys.default_constraints d JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
    WHERE d.parent_object_id = OBJECT_ID('dbo.PpcPlanLines') AND c.name = 'LineType');
IF @df_LineType IS NOT NULL EXEC (N'ALTER TABLE dbo.PpcPlanLines DROP CONSTRAINT ' + QUOTENAME(@df_LineType));
IF COL_LENGTH('dbo.PpcPlanLines', 'LineType') IS NOT NULL ALTER TABLE dbo.PpcPlanLines DROP COLUMN LineType;
IF COL_LENGTH('dbo.PpcPlans', 'GetItemsFrom') IS NOT NULL ALTER TABLE dbo.PpcPlans DROP COLUMN GetItemsFrom;
IF COL_LENGTH('dbo.PpcPlans', 'OptionsJson') IS NOT NULL ALTER TABLE dbo.PpcPlans DROP COLUMN OptionsJson;
