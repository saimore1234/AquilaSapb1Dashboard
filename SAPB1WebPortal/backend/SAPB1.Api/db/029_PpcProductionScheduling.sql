-- Production scheduling on the Gantt: machine configuration, maintenance windows with times, and a complete schedule history.
-- PORTAL database only; nothing here touches SAP. Additive and safe to re-run. Run after 028, after a backup.
-- Rollback: 029_PpcProductionScheduling_rollback.sql

-- machine configuration on the workstation master
IF COL_LENGTH('dbo.PpcWorkstations', 'WorkCenter') IS NULL
    ALTER TABLE dbo.PpcWorkstations ADD WorkCenter NVARCHAR(50) NULL;
IF COL_LENGTH('dbo.PpcWorkstations', 'MachineCategory') IS NULL
    ALTER TABLE dbo.PpcWorkstations ADD MachineCategory NVARCHAR(50) NULL;
IF COL_LENGTH('dbo.PpcWorkstations', 'Capabilities') IS NULL
    ALTER TABLE dbo.PpcWorkstations ADD Capabilities NVARCHAR(500) NULL;         -- free capability tags, e.g. "5-axis, 800 mm"
IF COL_LENGTH('dbo.PpcWorkstations', 'EfficiencyPercent') IS NULL
    ALTER TABLE dbo.PpcWorkstations ADD EfficiencyPercent DECIMAL(9,2) NULL;      -- NULL = 100 %
IF COL_LENGTH('dbo.PpcWorkstations', 'MinBatchQty') IS NULL
    ALTER TABLE dbo.PpcWorkstations ADD MinBatchQty DECIMAL(19,6) NULL, MaxBatchQty DECIMAL(19,6) NULL;
IF COL_LENGTH('dbo.PpcWorkstations', 'ShiftCount') IS NULL
    ALTER TABLE dbo.PpcWorkstations ADD ShiftCount INT NULL;

-- the length an operation is scheduled for when a planner resized it (NULL = the routing time on its machine)
IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'ScheduledMinutes') IS NULL
    ALTER TABLE dbo.PpcWorkOrderOperations ADD ScheduledMinutes DECIMAL(19,4) NULL;

-- maintenance and downtime with exact times; cancelled windows are kept, never deleted
IF OBJECT_ID('dbo.PpcMaintenanceWindows', 'U') IS NULL
CREATE TABLE dbo.PpcMaintenanceWindows (
    Id            INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode   NVARCHAR(50)   NOT NULL,
    WorkstationId INT            NOT NULL REFERENCES dbo.PpcWorkstations(Id),
    Kind          NVARCHAR(20)   NOT NULL,        -- Planned | Unplanned
    StartAt       DATETIME2      NOT NULL,
    EndAt         DATETIME2      NOT NULL,
    Reason        NVARCHAR(300)  NOT NULL,
    Status        NVARCHAR(20)   NOT NULL DEFAULT 'Active',   -- Active | Cancelled
    Version       INT            NOT NULL DEFAULT 1,
    CreatedBy     NVARCHAR(100)  NOT NULL,
    CreatedAt     DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy     NVARCHAR(100)  NULL,
    UpdatedAt     DATETIME2      NULL,
    CHECK (EndAt > StartAt),
    CHECK (Kind IN ('Planned','Unplanned')),
    CHECK (Status IN ('Active','Cancelled'))
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcMaintenanceWindows_Station')
    CREATE INDEX IX_PpcMaintenanceWindows_Station ON dbo.PpcMaintenanceWindows (CompanyCode, WorkstationId, StartAt);

IF OBJECT_ID('dbo.PpcMaintenanceHistory', 'U') IS NULL
CREATE TABLE dbo.PpcMaintenanceHistory (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    WindowId    INT            NOT NULL REFERENCES dbo.PpcMaintenanceWindows(Id),
    Action      NVARCHAR(20)   NOT NULL,          -- Created | Changed | Cancelled
    Detail      NVARCHAR(1000) NULL,
    ChangedBy   NVARCHAR(100)  NOT NULL,
    ChangedAt   DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME()
);

-- the full picture of every schedule change (rows are only ever added)
IF COL_LENGTH('dbo.PpcScheduleRevisions', 'FromWorkstationId') IS NULL
    ALTER TABLE dbo.PpcScheduleRevisions ADD FromWorkstationId INT NULL, JobCardId INT NULL, FromMinutes DECIMAL(19,4) NULL, ToMinutes DECIMAL(19,4) NULL, RevisionNo INT NULL;
IF COL_LENGTH('dbo.PpcScheduleRevisions', 'Action') IS NULL
    ALTER TABLE dbo.PpcScheduleRevisions ADD Action NVARCHAR(20) NULL;            -- Move | Machine | Resize | Place | Auto | Unschedule
