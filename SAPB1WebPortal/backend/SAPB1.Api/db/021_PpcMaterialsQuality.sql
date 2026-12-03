-- PPC material movements, finished goods receipts, job card time logs, quality, scrap and rework. PORTAL database only.
-- These are portal ledger records tied to a work order. Whether anything is also posted to SAP is decided by the stock posting adapter;
-- the default adapter posts nothing, and every row says so in SapStatus. No SAP transaction table is ever written directly.
-- Additive and safe to re-run. Run by a database administrator after a backup, after 020.
-- Rollback: 021_PpcMaterialsQuality_rollback.sql (deletes all of these records).

IF OBJECT_ID('dbo.PpcMaterialMovements', 'U') IS NULL
CREATE TABLE dbo.PpcMaterialMovements (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)   NOT NULL,
    RequestKey     NVARCHAR(40)   NOT NULL,            -- the same submission sent twice is stored once
    WorkOrderId    INT            NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    JobCardId      INT            NULL,
    OperationSeq   INT            NULL,
    MovementType   NVARCHAR(12)   NOT NULL CHECK (MovementType IN ('Transfer','Issue','Consumption','Return')),
    ItemCode       NVARCHAR(50)   NOT NULL,
    ItemName       NVARCHAR(200)  NULL,
    Uom            NVARCHAR(20)   NULL,
    Quantity       DECIMAL(19,6)  NOT NULL CHECK (Quantity > 0),
    FromWarehouse  NVARCHAR(20)   NULL,
    ToWarehouse    NVARCHAR(20)   NULL,
    BatchNo        NVARCHAR(50)   NULL,
    SerialNos      NVARCHAR(1000) NULL,
    Reason         NVARCHAR(400)  NULL,
    ReferenceNo    NVARCHAR(100)  NULL,
    MovementDate   DATE           NOT NULL,
    Status         NVARCHAR(10)   NOT NULL CHECK (Status IN ('Posted','Reversed')),
    SapStatus      NVARCHAR(10)   NOT NULL CHECK (SapStatus IN ('NotPosted','Posted')),
    SapDocRef      NVARCHAR(100)  NULL,
    CreatedBy      NVARCHAR(100)  NOT NULL,
    CreatedAt      DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    ReversedAt     DATETIME2      NULL,
    ReversedBy     NVARCHAR(100)  NULL,
    ReversalReason NVARCHAR(400)  NULL,
    UNIQUE (CompanyCode, RequestKey)
);

IF OBJECT_ID('dbo.PpcFinishedGoodsReceipts', 'U') IS NULL
CREATE TABLE dbo.PpcFinishedGoodsReceipts (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)   NOT NULL,
    RequestKey     NVARCHAR(40)   NOT NULL,
    WorkOrderId    INT            NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    ReportId       INT            NULL,                -- the production report this receipt is for ...
    ReworkId       INT            NULL,                -- ... or the rework order whose recovered units it receives
    ItemCode       NVARCHAR(50)   NOT NULL,
    Quantity       DECIMAL(19,3)  NOT NULL CHECK (Quantity > 0),
    Warehouse      NVARCHAR(20)   NOT NULL,
    BatchNo        NVARCHAR(50)   NULL,
    SerialNos      NVARCHAR(1000) NULL,
    QualityStatus  NVARCHAR(12)   NOT NULL,            -- NotRequired | Passed
    UnitCost       DECIMAL(19,4)  NOT NULL DEFAULT 0,
    TotalCost      DECIMAL(19,2)  NOT NULL DEFAULT 0,
    ReceiptDate    DATE           NOT NULL,
    Status         NVARCHAR(10)   NOT NULL CHECK (Status IN ('Posted','Reversed')),
    SapStatus      NVARCHAR(10)   NOT NULL CHECK (SapStatus IN ('NotPosted','Posted')),
    SapDocRef      NVARCHAR(100)  NULL,
    CreatedBy      NVARCHAR(100)  NOT NULL,
    CreatedAt      DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    ReversedAt     DATETIME2      NULL,
    ReversedBy     NVARCHAR(100)  NULL,
    ReversalReason NVARCHAR(400)  NULL,
    UNIQUE (CompanyCode, RequestKey)
);
-- one live receipt per production report: a duplicate receipt cannot be stored, a reversed one frees the report again
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PpcReceipts_Report' AND object_id = OBJECT_ID('dbo.PpcFinishedGoodsReceipts'))
    CREATE UNIQUE INDEX UX_PpcReceipts_Report ON dbo.PpcFinishedGoodsReceipts (CompanyCode, ReportId) WHERE Status = 'Posted' AND ReportId IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PpcReceipts_Rework' AND object_id = OBJECT_ID('dbo.PpcFinishedGoodsReceipts'))
    CREATE UNIQUE INDEX UX_PpcReceipts_Rework ON dbo.PpcFinishedGoodsReceipts (CompanyCode, ReworkId) WHERE Status = 'Posted' AND ReworkId IS NOT NULL;

IF OBJECT_ID('dbo.PpcJobCardTimeLogs', 'U') IS NULL
CREATE TABLE dbo.PpcJobCardTimeLogs (
    Id           INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode  NVARCHAR(50)  NOT NULL,
    JobCardId    INT           NOT NULL REFERENCES dbo.PpcJobCards(Id),
    Kind         NVARCHAR(10)  NOT NULL CHECK (Kind IN ('Work','Downtime')),
    OperatorName NVARCHAR(100) NULL,
    StartedAt    DATETIME2     NOT NULL,
    EndedAt      DATETIME2     NULL,                   -- open while the card is running or paused
    Reason       NVARCHAR(200) NULL
);

IF OBJECT_ID('dbo.PpcQualityTemplates', 'U') IS NULL
CREATE TABLE dbo.PpcQualityTemplates (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)  NOT NULL,
    Code           NVARCHAR(20)  NOT NULL,
    Name           NVARCHAR(100) NOT NULL,
    InspectionType NVARCHAR(10)  NOT NULL CHECK (InspectionType IN ('Incoming','InProcess','Final')),
    Status         NVARCHAR(10)  NOT NULL CHECK (Status IN ('Active','Inactive')),
    CreatedBy      NVARCHAR(100) NOT NULL,
    CreatedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy      NVARCHAR(100) NOT NULL,
    UpdatedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version        INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code)
);

IF OBJECT_ID('dbo.PpcQualityTemplateParams', 'U') IS NULL
CREATE TABLE dbo.PpcQualityTemplateParams (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    TemplateId  INT           NOT NULL REFERENCES dbo.PpcQualityTemplates(Id) ON DELETE CASCADE,
    Position    INT           NOT NULL,
    Name        NVARCHAR(100) NOT NULL,
    ParamType   NVARCHAR(10)  NOT NULL CHECK (ParamType IN ('Numeric','PassFail')),
    TargetValue DECIMAL(19,6) NULL,
    MinValue    DECIMAL(19,6) NULL,
    MaxValue    DECIMAL(19,6) NULL,
    Unit        NVARCHAR(20)  NULL,
    UNIQUE (TemplateId, Position)
);

IF OBJECT_ID('dbo.PpcQualityInspections', 'U') IS NULL
CREATE TABLE dbo.PpcQualityInspections (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)   NOT NULL,
    RequestKey     NVARCHAR(40)   NOT NULL,
    TemplateId     INT            NOT NULL,
    TemplateName   NVARCHAR(100)  NOT NULL,
    InspectionType NVARCHAR(10)   NOT NULL,
    WorkOrderId    INT            NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    JobCardId      INT            NULL,
    OperationRowId INT            NULL,
    ItemCode       NVARCHAR(50)   NOT NULL,
    SampleQty      DECIMAL(19,3)  NOT NULL CHECK (SampleQty > 0),
    Status         NVARCHAR(10)   NOT NULL CHECK (Status IN ('Passed','Failed')),
    InspectorName  NVARCHAR(100)  NOT NULL,
    InspectedAt    DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    Remarks        NVARCHAR(500)  NULL,
    UNIQUE (CompanyCode, RequestKey)
);

IF OBJECT_ID('dbo.PpcQualityResults', 'U') IS NULL
CREATE TABLE dbo.PpcQualityResults (
    Id           INT IDENTITY(1,1) PRIMARY KEY,
    InspectionId INT           NOT NULL REFERENCES dbo.PpcQualityInspections(Id) ON DELETE CASCADE,
    ParamName    NVARCHAR(100) NOT NULL,
    ParamType    NVARCHAR(10)  NOT NULL,
    TargetValue  DECIMAL(19,6) NULL,
    MinValue     DECIMAL(19,6) NULL,
    MaxValue     DECIMAL(19,6) NULL,
    Unit         NVARCHAR(20)  NULL,
    ActualValue  DECIMAL(19,6) NULL,
    Passed       BIT           NOT NULL,
    Remarks      NVARCHAR(200) NULL
);

IF OBJECT_ID('dbo.PpcScrapEntries', 'U') IS NULL
CREATE TABLE dbo.PpcScrapEntries (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)   NOT NULL,
    RequestKey     NVARCHAR(40)   NOT NULL,
    WorkOrderId    INT            NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    Kind           NVARCHAR(10)   NOT NULL CHECK (Kind IN ('Product','Material')),  -- rejected finished units, or material lost in WIP
    ItemCode       NVARCHAR(50)   NOT NULL,
    Quantity       DECIMAL(19,6)  NOT NULL CHECK (Quantity > 0),
    Reason         NVARCHAR(400)  NOT NULL,
    Warehouse      NVARCHAR(20)   NULL,
    Amount         DECIMAL(19,2)  NOT NULL DEFAULT 0,
    ScrapDate      DATE           NOT NULL,
    Status         NVARCHAR(10)   NOT NULL CHECK (Status IN ('Posted','Reversed')),
    SapStatus      NVARCHAR(10)   NOT NULL CHECK (SapStatus IN ('NotPosted','Posted')),
    SapDocRef      NVARCHAR(100)  NULL,
    CreatedBy      NVARCHAR(100)  NOT NULL,
    CreatedAt      DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    ReversedAt     DATETIME2      NULL,
    ReversedBy     NVARCHAR(100)  NULL,
    ReversalReason NVARCHAR(400)  NULL,
    UNIQUE (CompanyCode, RequestKey)
);

IF OBJECT_ID('dbo.PpcReworkOrders', 'U') IS NULL
CREATE TABLE dbo.PpcReworkOrders (
    Id           INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode  NVARCHAR(50)   NOT NULL,
    WorkOrderId  INT            NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    ItemCode     NVARCHAR(50)   NOT NULL,
    Quantity     DECIMAL(19,3)  NOT NULL CHECK (Quantity > 0),
    Reason       NVARCHAR(400)  NOT NULL,
    Instructions NVARCHAR(2000) NULL,
    Status       NVARCHAR(10)   NOT NULL CHECK (Status IN ('Draft','InProgress','Completed','Cancelled')),
    GoodQty      DECIMAL(19,3)  NOT NULL DEFAULT 0,  -- recovered: counts as good output of the work order
    ScrapQty     DECIMAL(19,3)  NOT NULL DEFAULT 0,  -- could not be recovered
    CreatedBy    NVARCHAR(100)  NOT NULL,
    CreatedAt    DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy    NVARCHAR(100)  NOT NULL,
    UpdatedAt    DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    CompletedAt  DATETIME2      NULL,
    Version      INT            NOT NULL DEFAULT 1
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcMovements_Order' AND object_id = OBJECT_ID('dbo.PpcMaterialMovements'))
    CREATE INDEX IX_PpcMovements_Order ON dbo.PpcMaterialMovements (WorkOrderId, ItemCode);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcTimeLogs_Card' AND object_id = OBJECT_ID('dbo.PpcJobCardTimeLogs'))
    CREATE INDEX IX_PpcTimeLogs_Card ON dbo.PpcJobCardTimeLogs (JobCardId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcInspections_Order' AND object_id = OBJECT_ID('dbo.PpcQualityInspections'))
    CREATE INDEX IX_PpcInspections_Order ON dbo.PpcQualityInspections (WorkOrderId);

-- a job card made by hand carries its own schedule and instructions
IF COL_LENGTH('dbo.PpcJobCards', 'PlannedStart') IS NULL
    ALTER TABLE dbo.PpcJobCards ADD PlannedStart DATE NULL, PlannedEnd DATE NULL, Instructions NVARCHAR(2000) NULL;

IF COL_LENGTH('dbo.PpcProductionReports', 'Shift') IS NULL
    ALTER TABLE dbo.PpcProductionReports ADD Shift NVARCHAR(50) NULL;
