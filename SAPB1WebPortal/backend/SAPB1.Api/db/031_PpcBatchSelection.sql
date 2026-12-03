-- Batch selection and traceability.
-- PORTAL database only; nothing here touches SAP (SAP batches are only read). Additive and safe to re-run. Run after 030, after a backup.
-- Rollback: 031_PpcBatchSelection_rollback.sql

-- a finished goods receipt into a batch: the batch's dates as entered, and whether the receipt opened a new batch (SAP creates it only through the authorised posting workflow)
IF COL_LENGTH('dbo.PpcFinishedGoodsReceipts', 'BatchManufacturingDate') IS NULL
    ALTER TABLE dbo.PpcFinishedGoodsReceipts ADD BatchManufacturingDate DATE NULL;
IF COL_LENGTH('dbo.PpcFinishedGoodsReceipts', 'BatchExpiryDate') IS NULL
    ALTER TABLE dbo.PpcFinishedGoodsReceipts ADD BatchExpiryDate DATE NULL;
IF COL_LENGTH('dbo.PpcFinishedGoodsReceipts', 'BatchIsNew') IS NULL
    ALTER TABLE dbo.PpcFinishedGoodsReceipts ADD BatchIsNew BIT NULL;

-- batch availability and batch tracing read movements by item and batch
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcMaterialMovements_Batch' AND object_id = OBJECT_ID('dbo.PpcMaterialMovements'))
    CREATE INDEX IX_PpcMaterialMovements_Batch ON dbo.PpcMaterialMovements (CompanyCode, ItemCode, BatchNo)
        INCLUDE (MovementType, Quantity, FromWarehouse, ToWarehouse, Status, SapStatus, WorkOrderId, JobCardId) WHERE BatchNo IS NOT NULL;
