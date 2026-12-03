-- Job card production execution: material requests raised from a job card, job-card-scoped transfers, the SAP Inventory Transfer reference of a
-- transfer document, batch/serial/bin detail on movements, and the completion form (scrap and rejection reason).
-- PORTAL database only; nothing here writes to SAP. Additive and safe to re-run. Run after 025, after a backup.
-- Rollback: 026_PpcJobCardExecution_rollback.sql

IF OBJECT_ID('dbo.PpcJobCardMaterialRequests', 'U') IS NULL
CREATE TABLE dbo.PpcJobCardMaterialRequests (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)   NOT NULL,
    RequestKey     NVARCHAR(40)   NOT NULL,             -- a repeated submission is stored once
    JobCardId      INT            NOT NULL REFERENCES dbo.PpcJobCards(Id),
    WorkOrderId    INT            NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    Status         NVARCHAR(20)   NOT NULL CHECK (Status IN ('Draft','PendingApproval','Approved','PartiallyFulfilled','Fulfilled','Rejected','Cancelled')),
    RequiredBy     DATE           NULL,
    Remarks        NVARCHAR(500)  NULL,
    DecisionReason NVARCHAR(400)  NULL,                 -- why it was rejected or cancelled, or a note on approval
    RequestedBy    NVARCHAR(100)  NOT NULL,
    CreatedAt      DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    SubmittedAt    DATETIME2      NULL,
    DecidedBy      NVARCHAR(100)  NULL,
    DecidedAt      DATETIME2      NULL,
    UpdatedBy      NVARCHAR(100)  NOT NULL,
    UpdatedAt      DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    Version        INT            NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, RequestKey)
);

IF OBJECT_ID('dbo.PpcJobCardMaterialRequestLines', 'U') IS NULL
CREATE TABLE dbo.PpcJobCardMaterialRequestLines (
    Id            INT IDENTITY(1,1) PRIMARY KEY,
    RequestId     INT            NOT NULL REFERENCES dbo.PpcJobCardMaterialRequests(Id),
    ItemCode      NVARCHAR(50)   NOT NULL,
    ItemName      NVARCHAR(200)  NULL,
    Uom           NVARCHAR(20)   NULL,
    RequestedQty  DECIMAL(19,6)  NOT NULL CHECK (RequestedQty > 0),
    ApprovedQty   DECIMAL(19,6)  NULL CHECK (ApprovedQty >= 0),
    FromWarehouse NVARCHAR(20)   NULL,
    Remarks       NVARCHAR(200)  NULL,
    UNIQUE (RequestId, ItemCode)
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcJobCardMaterialRequests_Card' AND object_id = OBJECT_ID('dbo.PpcJobCardMaterialRequests'))
    CREATE INDEX IX_PpcJobCardMaterialRequests_Card ON dbo.PpcJobCardMaterialRequests (CompanyCode, JobCardId);

-- a transfer document made from a job card (and from one of its approved requests), and what SAP made of it
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'JobCardId') IS NULL           ALTER TABLE dbo.PpcMaterialTransfers ADD JobCardId INT NULL;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'MaterialRequestId') IS NULL   ALTER TABLE dbo.PpcMaterialTransfers ADD MaterialRequestId INT NULL;
-- NotPosted: portal only (no SAP posting enabled); Pending: being sent to SAP; Posted: SAP Inventory Transfer exists; Failed: SAP refused it
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapStatus') IS NULL           ALTER TABLE dbo.PpcMaterialTransfers ADD SapStatus NVARCHAR(12) NOT NULL DEFAULT 'NotPosted';
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapDocEntry') IS NULL         ALTER TABLE dbo.PpcMaterialTransfers ADD SapDocEntry INT NULL;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapDocNum') IS NULL           ALTER TABLE dbo.PpcMaterialTransfers ADD SapDocNum INT NULL;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapError') IS NULL            ALTER TABLE dbo.PpcMaterialTransfers ADD SapError NVARCHAR(1000) NULL;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapAttempts') IS NULL         ALTER TABLE dbo.PpcMaterialTransfers ADD SapAttempts INT NOT NULL DEFAULT 0;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapPostedAt') IS NULL         ALTER TABLE dbo.PpcMaterialTransfers ADD SapPostedAt DATETIME2 NULL;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapReversalDocEntry') IS NULL ALTER TABLE dbo.PpcMaterialTransfers ADD SapReversalDocEntry INT NULL;
IF COL_LENGTH('dbo.PpcMaterialTransfers', 'SapReversalDocNum') IS NULL   ALTER TABLE dbo.PpcMaterialTransfers ADD SapReversalDocNum INT NULL;

IF COL_LENGTH('dbo.PpcMaterialMovements', 'FromBin') IS NULL ALTER TABLE dbo.PpcMaterialMovements ADD FromBin NVARCHAR(228) NULL;
IF COL_LENGTH('dbo.PpcMaterialMovements', 'ToBin') IS NULL   ALTER TABLE dbo.PpcMaterialMovements ADD ToBin NVARCHAR(228) NULL;

-- completion form: scrap is the part of the rejected units that cannot be reworked
IF COL_LENGTH('dbo.PpcProductionReports', 'ScrapQty') IS NULL        ALTER TABLE dbo.PpcProductionReports ADD ScrapQty DECIMAL(19,3) NOT NULL DEFAULT 0 CHECK (ScrapQty >= 0);
IF COL_LENGTH('dbo.PpcProductionReports', 'RejectionReason') IS NULL ALTER TABLE dbo.PpcProductionReports ADD RejectionReason NVARCHAR(400) NULL;
IF COL_LENGTH('dbo.PpcJobCards', 'ActualStart') IS NULL       ALTER TABLE dbo.PpcJobCards ADD ActualStart DATETIME2 NULL;
IF COL_LENGTH('dbo.PpcJobCards', 'ActualEnd') IS NULL         ALTER TABLE dbo.PpcJobCards ADD ActualEnd DATETIME2 NULL;
IF COL_LENGTH('dbo.PpcJobCards', 'CompletionRemarks') IS NULL ALTER TABLE dbo.PpcJobCards ADD CompletionRemarks NVARCHAR(500) NULL;
