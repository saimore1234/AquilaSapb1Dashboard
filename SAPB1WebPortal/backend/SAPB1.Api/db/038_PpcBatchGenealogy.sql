-- Phase 3 P2: batch genealogy (input batch -> output batch), batch on inspections, scrap and rework, and batch quality events.
-- PORTAL database only; nothing here touches SAP. Additive and safe to re-run. Run after 037, after a backup.
-- Rollback: 038_PpcBatchGenealogy_rollback.sql

-- ---------------------------------------------------------------- genealogy: one row per recorded contribution of an input batch to an output batch
-- Quantity is the amount of the input batch that went into the output batch (in the item's own unit), as the operator recorded it. It is never derived.
-- A correction reverses the row (Status = 'Reversed', with who/when/why) and writes a 'Reversal' row that points to it; no row is ever updated otherwise or deleted.
IF OBJECT_ID('dbo.PpcBatchGenealogy', 'U') IS NULL
CREATE TABLE dbo.PpcBatchGenealogy (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)  NOT NULL,
    EventKey       NVARCHAR(80)  NOT NULL,                 -- idempotency: the same contribution sent twice is stored once
    EventType      NVARCHAR(12)  NOT NULL CHECK (EventType IN ('Production', 'Rework', 'Reversal')),
    WorkOrderId    INT           NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    JobCardId      INT           NULL,
    OperationRowId INT           NULL,
    ReportId       INT           NULL,                     -- the production entry that made the output
    ReceiptId      INT           NULL,                     -- the finished goods receipt that put the output into the batch
    ReworkId       INT           NULL,
    InputItem      NVARCHAR(50)  NOT NULL,
    InputBatch     NVARCHAR(50)  NOT NULL,
    InputWarehouse NVARCHAR(20)  NULL,
    OutputItem     NVARCHAR(50)  NOT NULL,
    OutputBatch    NVARCHAR(50)  NOT NULL,
    OutputWarehouse NVARCHAR(20) NULL,
    Quantity       DECIMAL(19,6) NOT NULL CHECK (Quantity > 0),
    Uom            NVARCHAR(20)  NULL,
    Status         NVARCHAR(10)  NOT NULL CHECK (Status IN ('Active', 'Reversed')),
    ReversalOfId   INT           NULL REFERENCES dbo.PpcBatchGenealogy(Id),
    Reason         NVARCHAR(400) NULL,
    CreatedBy      NVARCHAR(100) NOT NULL,
    CreatedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    ReversedAt     DATETIME2     NULL,
    ReversedBy     NVARCHAR(100) NULL,
    ReversalReason NVARCHAR(400) NULL,
    UNIQUE (CompanyCode, EventKey)
);
-- the same input batch is recorded once per output receipt (or rework) while it is active
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PpcGenealogy_Line' AND object_id = OBJECT_ID('dbo.PpcBatchGenealogy'))
    CREATE UNIQUE INDEX UX_PpcGenealogy_Line ON dbo.PpcBatchGenealogy (CompanyCode, ReceiptId, ReworkId, InputItem, InputBatch) WHERE Status = 'Active' AND EventType <> 'Reversal';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcGenealogy_Input' AND object_id = OBJECT_ID('dbo.PpcBatchGenealogy'))
    CREATE INDEX IX_PpcGenealogy_Input ON dbo.PpcBatchGenealogy (CompanyCode, InputItem, InputBatch) INCLUDE (OutputItem, OutputBatch, Quantity, Status, EventType, WorkOrderId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcGenealogy_Output' AND object_id = OBJECT_ID('dbo.PpcBatchGenealogy'))
    CREATE INDEX IX_PpcGenealogy_Output ON dbo.PpcBatchGenealogy (CompanyCode, OutputItem, OutputBatch) INCLUDE (InputItem, InputBatch, Quantity, Status, EventType, WorkOrderId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcGenealogy_Order' AND object_id = OBJECT_ID('dbo.PpcBatchGenealogy'))
    CREATE INDEX IX_PpcGenealogy_Order ON dbo.PpcBatchGenealogy (WorkOrderId, ReceiptId);

-- ---------------------------------------------------------------- inspections: the batch(es) an inspection applies to, one line per batch
IF OBJECT_ID('dbo.PpcQualityInspectionBatches', 'U') IS NULL
CREATE TABLE dbo.PpcQualityInspectionBatches (
    Id            INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode   NVARCHAR(50)  NOT NULL,
    InspectionId  INT           NOT NULL REFERENCES dbo.PpcQualityInspections(Id),
    ItemCode      NVARCHAR(50)  NOT NULL,
    BatchNo       NVARCHAR(50)  NOT NULL,
    Warehouse     NVARCHAR(20)  NULL,
    InspectedQty  DECIMAL(19,3) NULL CHECK (InspectedQty IS NULL OR InspectedQty >= 0),
    AcceptedQty   DECIMAL(19,3) NULL CHECK (AcceptedQty IS NULL OR AcceptedQty >= 0),
    RejectedQty   DECIMAL(19,3) NULL CHECK (RejectedQty IS NULL OR RejectedQty >= 0),
    UNIQUE (InspectionId, ItemCode, BatchNo)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcInspectionBatches_Batch' AND object_id = OBJECT_ID('dbo.PpcQualityInspectionBatches'))
    CREATE INDEX IX_PpcInspectionBatches_Batch ON dbo.PpcQualityInspectionBatches (CompanyCode, ItemCode, BatchNo) INCLUDE (InspectionId);

-- ---------------------------------------------------------------- batch quality events: Hold, Release, Reject (the latest event or inspection decides the batch's quality status)
IF OBJECT_ID('dbo.PpcBatchQualityEvents', 'U') IS NULL
CREATE TABLE dbo.PpcBatchQualityEvents (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode NVARCHAR(50)  NOT NULL,
    RequestKey  NVARCHAR(40)  NOT NULL,
    ItemCode    NVARCHAR(50)  NOT NULL,
    BatchNo     NVARCHAR(50)  NOT NULL,
    EventType   NVARCHAR(10)  NOT NULL CHECK (EventType IN ('Hold', 'Release', 'Reject')),
    Reason      NVARCHAR(400) NOT NULL,
    CreatedBy   NVARCHAR(100) NOT NULL,
    CreatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UNIQUE (CompanyCode, RequestKey)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcBatchQualityEvents_Batch' AND object_id = OBJECT_ID('dbo.PpcBatchQualityEvents'))
    CREATE INDEX IX_PpcBatchQualityEvents_Batch ON dbo.PpcBatchQualityEvents (CompanyCode, ItemCode, BatchNo, Id);

-- ---------------------------------------------------------------- scrap: the batch the scrapped material came from, and where it happened
-- BatchAllocation: Allocated (a batch was chosen and checked), Unallocated (batch-managed material scrapped without a batch: an explicit exception, never guessed),
-- NotApplicable (the item is not batch managed, or finished units rejected before any batch existed).
IF COL_LENGTH('dbo.PpcScrapEntries', 'BatchNo') IS NULL
    ALTER TABLE dbo.PpcScrapEntries ADD BatchNo NVARCHAR(50) NULL, JobCardId INT NULL, OperationRowId INT NULL, BatchAllocation NVARCHAR(14) NOT NULL DEFAULT 'NotApplicable' CHECK (BatchAllocation IN ('NotApplicable', 'Allocated', 'Unallocated'));
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcScrap_Batch' AND object_id = OBJECT_ID('dbo.PpcScrapEntries'))
    EXEC('CREATE INDEX IX_PpcScrap_Batch ON dbo.PpcScrapEntries (CompanyCode, ItemCode, BatchNo) WHERE BatchNo IS NOT NULL');

-- ---------------------------------------------------------------- rework: the batch the units came from, and the batch they were received into
IF COL_LENGTH('dbo.PpcReworkOrders', 'BatchNo') IS NULL
    ALTER TABLE dbo.PpcReworkOrders ADD BatchNo NVARCHAR(50) NULL, ResultBatchNo NVARCHAR(50) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcRework_Batch' AND object_id = OBJECT_ID('dbo.PpcReworkOrders'))
    EXEC('CREATE INDEX IX_PpcRework_Batch ON dbo.PpcReworkOrders (CompanyCode, ItemCode, BatchNo) WHERE BatchNo IS NOT NULL');

-- receipts are looked up by batch
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcReceipts_Batch' AND object_id = OBJECT_ID('dbo.PpcFinishedGoodsReceipts'))
    EXEC('CREATE INDEX IX_PpcReceipts_Batch ON dbo.PpcFinishedGoodsReceipts (CompanyCode, ItemCode, BatchNo) WHERE BatchNo IS NOT NULL');
