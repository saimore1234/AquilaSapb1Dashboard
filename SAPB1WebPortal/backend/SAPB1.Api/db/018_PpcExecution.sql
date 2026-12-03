-- PPC execution: portal work orders (with BOM and routing snapshots), job cards and production reports.
-- PORTAL database only. No SAP production order, issue or receipt is ever created.
-- Additive and safe to re-run. Run by a database administrator after a backup, after 015, 016 and 017.
-- Rollback: 018_PpcExecution_rollback.sql (deletes all work orders, job cards and production reports).

IF OBJECT_ID('dbo.PpcWorkOrders', 'U') IS NULL
CREATE TABLE dbo.PpcWorkOrders (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)  NOT NULL,
    PlanId         INT           NOT NULL,
    PlanLineId     INT           NOT NULL,
    ItemCode       NVARCHAR(50)  NOT NULL,
    ItemName       NVARCHAR(200) NULL,
    Warehouse      NVARCHAR(20)  NOT NULL,
    Quantity       DECIMAL(19,3) NOT NULL CHECK (Quantity > 0),
    ExecutionMode  NVARCHAR(10)  NOT NULL CHECK (ExecutionMode IN ('JobCard','Direct')),
    RoutingId      INT           NULL,
    RoutingCode    NVARCHAR(20)  NULL,
    RoutingVersion INT           NULL,
    BomCode        NVARCHAR(50)  NOT NULL,
    DueDate        DATE          NULL,
    Status         NVARCHAR(12)  NOT NULL CHECK (Status IN ('Draft','Released','InProgress','OnHold','Completed','Cancelled')),
    Remarks        NVARCHAR(500) NULL,
    StartedAt      DATETIME2     NULL,
    CompletedAt    DATETIME2     NULL,
    CreatedBy      NVARCHAR(100) NOT NULL,
    CreatedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy      NVARCHAR(100) NOT NULL,
    UpdatedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version        INT           NOT NULL DEFAULT 1
);

-- BOM components as they were when the work order was made
IF OBJECT_ID('dbo.PpcWorkOrderMaterials', 'U') IS NULL
CREATE TABLE dbo.PpcWorkOrderMaterials (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    WorkOrderId INT           NOT NULL REFERENCES dbo.PpcWorkOrders(Id) ON DELETE CASCADE,
    ItemCode    NVARCHAR(50)  NOT NULL,
    ItemName    NVARCHAR(200) NULL,
    Uom         NVARCHAR(20)  NULL,
    Warehouse   NVARCHAR(20)  NULL,
    PerUnit     DECIMAL(19,6) NOT NULL,
    RequiredQty DECIMAL(19,6) NOT NULL
);

-- Routing steps as they were when the work order was made; later routing changes do not touch them
IF OBJECT_ID('dbo.PpcWorkOrderOperations', 'U') IS NULL
CREATE TABLE dbo.PpcWorkOrderOperations (
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    WorkOrderId     INT           NOT NULL REFERENCES dbo.PpcWorkOrders(Id) ON DELETE CASCADE,
    Sequence        INT           NOT NULL,
    OperationId     INT           NOT NULL,
    OperationCode   NVARCHAR(20)  NOT NULL,
    OperationName   NVARCHAR(100) NOT NULL,
    WorkstationId   INT           NOT NULL,
    WorkstationName NVARCHAR(100) NOT NULL,
    SetupMinutes    DECIMAL(12,2) NOT NULL,
    RunMinutes      DECIMAL(12,2) NOT NULL,
    Mandatory       BIT           NOT NULL,
    QualityCheck    BIT           NOT NULL,
    Instructions    NVARCHAR(2000) NULL,
    UNIQUE (WorkOrderId, Sequence)
);

IF OBJECT_ID('dbo.PpcJobCards', 'U') IS NULL
CREATE TABLE dbo.PpcJobCards (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)  NOT NULL,
    WorkOrderId    INT           NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    OperationRowId INT           NOT NULL REFERENCES dbo.PpcWorkOrderOperations(Id),
    Quantity       DECIMAL(19,3) NOT NULL CHECK (Quantity > 0),
    WorkstationId  INT           NOT NULL,
    OperatorName   NVARCHAR(100) NULL,
    SupervisorName NVARCHAR(100) NULL,
    Status         NVARCHAR(12)  NOT NULL CHECK (Status IN ('Draft','Released','InProgress','Paused','Completed','Cancelled')),
    StartedAt      DATETIME2     NULL,
    CompletedAt    DATETIME2     NULL,
    CreatedBy      NVARCHAR(100) NOT NULL,
    CreatedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy      NVARCHAR(100) NOT NULL,
    UpdatedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version        INT           NOT NULL DEFAULT 1
);

-- every quantity is a row here and nowhere else; totals are always summed from these
IF OBJECT_ID('dbo.PpcProductionReports', 'U') IS NULL
CREATE TABLE dbo.PpcProductionReports (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)  NOT NULL,
    RequestKey     NVARCHAR(40)  NOT NULL,     -- the same submission sent twice is stored once
    WorkOrderId    INT           NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    OperationRowId INT           NULL,
    JobCardId      INT           NULL,
    GoodQty        DECIMAL(19,3) NOT NULL CHECK (GoodQty >= 0),
    RejectedQty    DECIMAL(19,3) NOT NULL CHECK (RejectedQty >= 0),
    ProductionDate DATE          NOT NULL,
    OperatorName   NVARCHAR(100) NOT NULL,
    Remarks        NVARCHAR(500) NULL,
    ReportedBy     NVARCHAR(100) NOT NULL,
    ReportedAt     DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    CHECK (GoodQty + RejectedQty > 0),
    UNIQUE (CompanyCode, RequestKey)
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcWorkOrders_Company' AND object_id = OBJECT_ID('dbo.PpcWorkOrders'))
    CREATE INDEX IX_PpcWorkOrders_Company ON dbo.PpcWorkOrders (CompanyCode, PlanLineId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcJobCards_Order' AND object_id = OBJECT_ID('dbo.PpcJobCards'))
    CREATE INDEX IX_PpcJobCards_Order ON dbo.PpcJobCards (WorkOrderId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcProductionReports_Order' AND object_id = OBJECT_ID('dbo.PpcProductionReports'))
    CREATE INDEX IX_PpcProductionReports_Order ON dbo.PpcProductionReports (WorkOrderId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcProductionReports_Card' AND object_id = OBJECT_ID('dbo.PpcProductionReports'))
    CREATE INDEX IX_PpcProductionReports_Card ON dbo.PpcProductionReports (JobCardId);
