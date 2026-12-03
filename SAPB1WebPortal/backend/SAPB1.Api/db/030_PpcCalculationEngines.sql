-- Calculation engines: lot sizing and process loss in MRP, the calculation trace of every MRP requirement, fixed-time operations,
-- and labour / overhead rates for production costing.
-- PORTAL database only; nothing here touches SAP. Additive and safe to re-run. Run after 029, after a backup.
-- Rollback: 030_PpcCalculationEngines_rollback.sql

-- item planning: the largest quantity of one order (larger proposals are split into lots) and the share of the input lost in production
IF COL_LENGTH('dbo.PpcItemPlanning', 'MaxOrderQty') IS NULL
    ALTER TABLE dbo.PpcItemPlanning ADD MaxOrderQty DECIMAL(19,6) NULL;
IF COL_LENGTH('dbo.PpcItemPlanning', 'ProcessLossPercent') IS NULL
    ALTER TABLE dbo.PpcItemPlanning ADD ProcessLossPercent DECIMAL(9,4) NULL;

-- the calculation of each MRP requirement as it was made: formulas with their figures (JSON), and open supply due too late to count
IF COL_LENGTH('dbo.PpcMrpRequirements', 'CalculationJson') IS NULL
    ALTER TABLE dbo.PpcMrpRequirements ADD CalculationJson NVARCHAR(MAX) NULL;
IF COL_LENGTH('dbo.PpcMrpRequirements', 'LateSupply') IS NULL
    ALTER TABLE dbo.PpcMrpRequirements ADD LateSupply DECIMAL(19,6) NULL;

-- ERPNext "Fixed Time": the operation takes its time once, whatever the quantity
IF COL_LENGTH('dbo.PpcBomOperations', 'FixedTime') IS NULL
    ALTER TABLE dbo.PpcBomOperations ADD FixedTime BIT NOT NULL DEFAULT 0;
IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'FixedTime') IS NULL
    ALTER TABLE dbo.PpcWorkOrderOperations ADD FixedTime BIT NOT NULL DEFAULT 0;

-- costing rates of a workstation besides its machine rate (CostRatePerHour); NULL = not configured, never treated as zero
IF COL_LENGTH('dbo.PpcWorkstations', 'LabourRatePerHour') IS NULL
    ALTER TABLE dbo.PpcWorkstations ADD LabourRatePerHour DECIMAL(19,4) NULL;
IF COL_LENGTH('dbo.PpcWorkstations', 'OverheadRatePerHour') IS NULL
    ALTER TABLE dbo.PpcWorkstations ADD OverheadRatePerHour DECIMAL(19,4) NULL;
