-- Finite capacity scheduling and MRP synchronisation history. PORTAL database only; nothing here touches SAP.
--   * several shifts per workstation, the operations a workstation can do, how many jobs it runs at once
--   * capacity reservations made by an authorised "confirm schedule" (a recommendation or a preview reserves nothing)
--   * original dates of each operation and every schedule change with its reason, user and time
--   * every sales order synchronisation run (scheduled or manual) with its outcome
-- Additive and safe to re-run. NOT applied automatically: a database administrator runs it after a backup, after 022.
-- Rollback: 023_PpcCapacityScheduling_rollback.sql

IF OBJECT_ID('dbo.PpcWorkstationShifts', 'U') IS NULL
CREATE TABLE dbo.PpcWorkstationShifts (
    WorkstationId INT NOT NULL REFERENCES dbo.PpcWorkstations(Id),
    ShiftId       INT NOT NULL REFERENCES dbo.PpcShifts(Id),
    PRIMARY KEY (WorkstationId, ShiftId)
);

-- when a workstation lists operations here, it is compatible with those only
IF OBJECT_ID('dbo.PpcWorkstationCapabilities', 'U') IS NULL
CREATE TABLE dbo.PpcWorkstationCapabilities (
    WorkstationId INT NOT NULL REFERENCES dbo.PpcWorkstations(Id),
    OperationId   INT NOT NULL REFERENCES dbo.PpcOperations(Id),
    PRIMARY KEY (WorkstationId, OperationId)
);

IF COL_LENGTH('dbo.PpcWorkstations', 'ParallelCapacity') IS NULL
    ALTER TABLE dbo.PpcWorkstations ADD ParallelCapacity INT NULL;   -- jobs at the same time; NULL = 1

-- reserved time: one row per continuous stretch of an operation on its workstation
IF OBJECT_ID('dbo.PpcOperationAllocations', 'U') IS NULL
CREATE TABLE dbo.PpcOperationAllocations (
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode     NVARCHAR(50)  NOT NULL,
    WorkOrderId     INT           NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    OperationRowId  INT           NOT NULL,
    WorkstationId   INT           NOT NULL,
    StartAt         DATETIME2     NOT NULL,
    EndAt           DATETIME2     NOT NULL,
    CreatedBy       NVARCHAR(100) NOT NULL,
    CreatedAt       DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    CHECK (EndAt > StartAt)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcOperationAllocations_Station')
    CREATE INDEX IX_PpcOperationAllocations_Station ON dbo.PpcOperationAllocations (CompanyCode, WorkstationId, StartAt);

IF OBJECT_ID('dbo.PpcScheduleRevisions', 'U') IS NULL
CREATE TABLE dbo.PpcScheduleRevisions (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)  NOT NULL,
    WorkOrderId    INT           NOT NULL,
    OperationRowId INT           NOT NULL,
    Kind           NVARCHAR(12)  NOT NULL,     -- Scheduled | Rescheduled | Machine
    WorkstationId  INT           NULL,
    FromStart      DATETIME2     NULL,
    FromEnd        DATETIME2     NULL,
    ToStart        DATETIME2     NULL,
    ToEnd          DATETIME2     NULL,
    Reason         NVARCHAR(300) NULL,
    ChangedBy      NVARCHAR(100) NOT NULL,
    ChangedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME()
);

-- the first planned dates are kept; the planned dates are the revised ones; actual dates come from the job card time logs and are never written here
IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'OriginalStart') IS NULL
    ALTER TABLE dbo.PpcWorkOrderOperations ADD OriginalStart DATE NULL, OriginalEnd DATE NULL, ScheduledStart DATETIME2 NULL, ScheduledEnd DATETIME2 NULL;

IF OBJECT_ID('dbo.PpcMrpSyncRuns', 'U') IS NULL
CREATE TABLE dbo.PpcMrpSyncRuns (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode NVARCHAR(50)  NOT NULL,
    RunTrigger  NVARCHAR(10)  NOT NULL,      -- Schedule | Manual
    StartedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    FinishedAt  DATETIME2     NULL,
    Outcome     NVARCHAR(10)  NOT NULL,      -- Running | Success | Partial | Failed | Skipped
    Seen        INT           NOT NULL DEFAULT 0,
    Created     INT           NOT NULL DEFAULT 0,
    Amended     INT           NOT NULL DEFAULT 0,
    Cancelled   INT           NOT NULL DEFAULT 0,
    FailedCount INT           NOT NULL DEFAULT 0,
    Message     NVARCHAR(1000) NULL,
    StartedBy   NVARCHAR(100) NOT NULL
);
