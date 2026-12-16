-- MRP: inventory levels (minimum / maximum), minimum order quantity, and forecast state, kept with each result so it can be reproduced and audited.
-- PORTAL database only; nothing here touches SAP. Additive (nullable columns, one defaulted flag) and safe to re-run. Existing rows are not changed. Run after 038, after a backup.
-- Rollback: 039_PpcMrpLevelsForecast_rollback.sql

-- ---------------------------------------------------------------- MRP documents: what each requirement line knew about levels and order rules when it was calculated
IF COL_LENGTH('dbo.PpcMrpRequirements', 'ManageByWarehouse') IS NULL
    ALTER TABLE dbo.PpcMrpRequirements ADD
        ManageByWarehouse BIT           NULL,   -- OITM.ByWh at calculation time; NULL = levels were not applied
        MinInventory      DECIMAL(19,6) NULL,   -- OITW.MinStock (by warehouse) or OITM.MinLevel (item level)
        MaxInventory      DECIMAL(19,6) NULL,   -- OITW.MaxStock or OITM.MaxLevel
        RequiredLevel     DECIMAL(19,6) NULL,   -- OITW.MinOrder or OITM.ReorderQty
        DemandNet         DECIMAL(19,6) NULL,   -- the net requirement of the demand alone; Net also holds the replenishment
        ReplenishQty      DECIMAL(19,6) NULL,
        PlanningTarget    NVARCHAR(40)  NULL,   -- e.g. 'Minimum 100'
        SapMoq            DECIMAL(19,6) NULL,   -- OITM.MinOrdrQty
        SapMultiple       DECIMAL(19,6) NULL,   -- OITM.OrdrMulti
        AdjustmentReason  NVARCHAR(500) NULL,   -- why Proposed differs from Net
        LevelsNote        NVARCHAR(300) NULL;

-- ---------------------------------------------------------------- saved MRP (Material Planning) runs: the forecast checkbox and what it added
IF COL_LENGTH('dbo.PpcMrpRuns', 'IncludeForecast') IS NULL
    ALTER TABLE dbo.PpcMrpRuns ADD
        IncludeForecast   BIT           NOT NULL DEFAULT 0,
        ForecastFrom      DATE          NULL,
        ForecastTo        DATE          NULL,
        ForecastSource    NVARCHAR(100) NULL,
        SalesOrderDemand  DECIMAL(19,6) NULL,
        ForecastDemand    DECIMAL(19,6) NULL,
        ForecastConsumed  DECIMAL(19,6) NULL,
        ForecastRemaining DECIMAL(19,6) NULL,
        ReplenishTarget   NVARCHAR(10)  NULL;

IF COL_LENGTH('dbo.PpcMrpProposals', 'AdjustmentReason') IS NULL
    ALTER TABLE dbo.PpcMrpProposals ADD
        DemandNet        DECIMAL(19,6) NULL,
        ReplenishQty     DECIMAL(19,6) NULL,
        PlanningTarget   NVARCHAR(40)  NULL,
        AdjustmentReason NVARCHAR(500) NULL;
