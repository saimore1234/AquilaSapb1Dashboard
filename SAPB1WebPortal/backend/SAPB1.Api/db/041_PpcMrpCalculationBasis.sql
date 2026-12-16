-- MRP calculation basis: whether a run or MRP version was calculated 'as per safety / minimum stock' (SafetyStock) or for 'sales order demand only' (SalesOrderOnly).
-- NULL = calculated before this existed (or with no choice made): the original behaviour, which is the same as SafetyStock.
-- PORTAL database only; nothing here touches SAP. Additive (two nullable columns), safe to re-run, existing rows are not changed. Run after 040, after a backup.
-- Rollback: 041_PpcMrpCalculationBasis_rollback.sql

IF COL_LENGTH('dbo.PpcMrpVersions', 'CalculationBasis') IS NULL
    ALTER TABLE dbo.PpcMrpVersions ADD CalculationBasis NVARCHAR(20) NULL;   -- the basis this version was calculated with; a recalculation keeps it unless the planner changes it

IF COL_LENGTH('dbo.PpcMrpRuns', 'CalculationBasis') IS NULL
    ALTER TABLE dbo.PpcMrpRuns ADD CalculationBasis NVARCHAR(20) NULL;       -- the basis of a Material Initiate / planning run
