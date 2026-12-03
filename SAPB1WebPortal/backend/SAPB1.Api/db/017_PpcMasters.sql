-- PPC production masters: departments, shifts, operations, workstations, operator assignments, calendar and routings.
-- PORTAL database only; nothing here touches SAP. Additive and safe to re-run.
-- NOT applied automatically: a database administrator runs it after a backup (after 015_Ppc.sql).
-- Rollback: 017_PpcMasters_rollback.sql (deletes all master data entered since).

IF OBJECT_ID('dbo.PpcDepartments', 'U') IS NULL
CREATE TABLE dbo.PpcDepartments (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode NVARCHAR(50)  NOT NULL,
    Code        NVARCHAR(20)  NOT NULL,
    Name        NVARCHAR(100) NOT NULL,
    Description NVARCHAR(500) NULL,
    Supervisor  NVARCHAR(100) NULL,           -- portal user name
    Status      NVARCHAR(20)  NOT NULL,
    CreatedBy   NVARCHAR(100) NOT NULL,
    CreatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy   NVARCHAR(100) NOT NULL,
    UpdatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version     INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code)
);

IF OBJECT_ID('dbo.PpcShifts', 'U') IS NULL
CREATE TABLE dbo.PpcShifts (
    Id           INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode  NVARCHAR(50)  NOT NULL,
    Code         NVARCHAR(20)  NOT NULL,
    Name         NVARCHAR(100) NOT NULL,
    StartTime    NCHAR(5)      NOT NULL,      -- HH:mm; EndTime earlier than StartTime = crosses midnight
    EndTime      NCHAR(5)      NOT NULL,
    BreakMinutes INT           NOT NULL DEFAULT 0,
    WorkingHours DECIMAL(9,2)  NOT NULL,
    DepartmentId INT           NULL REFERENCES dbo.PpcDepartments(Id),
    Status       NVARCHAR(20)  NOT NULL,
    CreatedBy    NVARCHAR(100) NOT NULL,
    CreatedAt    DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy    NVARCHAR(100) NOT NULL,
    UpdatedAt    DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version      INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code)
);

IF OBJECT_ID('dbo.PpcWorkstations', 'U') IS NULL
CREATE TABLE dbo.PpcWorkstations (
    Id                INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode       NVARCHAR(50)  NOT NULL,
    Code              NVARCHAR(20)  NOT NULL,
    Name              NVARCHAR(100) NOT NULL,
    WorkstationType   NVARCHAR(50)  NULL,
    DepartmentId      INT           NULL REFERENCES dbo.PpcDepartments(Id),
    Location          NVARCHAR(100) NULL,
    MachineCode       NVARCHAR(50)  NULL,
    MachineName       NVARCHAR(100) NULL,
    Capacity          DECIMAL(19,3) NULL CHECK (Capacity >= 0),
    CapacityUom       NVARCHAR(20)  NULL,
    CapacityPerHour   DECIMAL(19,3) NULL CHECK (CapacityPerHour >= 0),
    OperatorCount     INT           NULL CHECK (OperatorCount >= 0),
    ShiftId           INT           NULL REFERENCES dbo.PpcShifts(Id),
    WorkingHours      DECIMAL(9,2)  NULL CHECK (WorkingHours >= 0 AND WorkingHours <= 24),
    SetupMinutes      DECIMAL(12,2) NULL CHECK (SetupMinutes >= 0),
    CostRatePerHour   DECIMAL(19,4) NULL CHECK (CostRatePerHour >= 0),
    MaintenanceStatus NVARCHAR(20)  NOT NULL,
    Remarks           NVARCHAR(500) NULL,
    Status            NVARCHAR(20)  NOT NULL,  -- Active | Inactive | Maintenance | Blocked
    CreatedBy         NVARCHAR(100) NOT NULL,
    CreatedAt         DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy         NVARCHAR(100) NOT NULL,
    UpdatedAt         DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version           INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code)
);

IF OBJECT_ID('dbo.PpcOperations', 'U') IS NULL
CREATE TABLE dbo.PpcOperations (
    Id                   INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode          NVARCHAR(50)  NOT NULL,
    Code                 NVARCHAR(20)  NOT NULL,
    Name                 NVARCHAR(100) NOT NULL,
    Description          NVARCHAR(500) NULL,
    OperationType        NVARCHAR(50)  NULL,
    DefaultWorkstationId INT           NULL REFERENCES dbo.PpcWorkstations(Id),
    SetupTime            DECIMAL(12,2) NOT NULL CHECK (SetupTime >= 0),
    RunTime              DECIMAL(12,2) NOT NULL CHECK (RunTime >= 0),
    TotalTime            DECIMAL(12,2) NOT NULL,
    TimeUnit             NVARCHAR(10)  NOT NULL,   -- Minutes | Hours
    SequenceNo           INT           NULL,
    DepartmentId         INT           NULL REFERENCES dbo.PpcDepartments(Id),
    Status               NVARCHAR(20)  NOT NULL,
    CreatedBy            NVARCHAR(100) NOT NULL,
    CreatedAt            DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy            NVARCHAR(100) NOT NULL,
    UpdatedAt            DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version              INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code)
);

IF OBJECT_ID('dbo.PpcOperators', 'U') IS NULL
CREATE TABLE dbo.PpcOperators (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)  NOT NULL,
    UserName       NVARCHAR(100) NOT NULL,     -- existing portal user; no separate sign-in
    AssignmentRole NVARCHAR(20)  NOT NULL,     -- Operator | Supervisor
    DepartmentId   INT           NULL REFERENCES dbo.PpcDepartments(Id),
    WorkstationId  INT           NULL REFERENCES dbo.PpcWorkstations(Id),
    FromDate       DATE          NOT NULL,
    ToDate         DATE          NULL,
    Remarks        NVARCHAR(500) NULL,
    Status         NVARCHAR(20)  NOT NULL,
    CreatedBy      NVARCHAR(100) NOT NULL,
    CreatedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy      NVARCHAR(100) NOT NULL,
    UpdatedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version        INT           NOT NULL DEFAULT 1
);

IF OBJECT_ID('dbo.PpcCalendarExceptions', 'U') IS NULL
CREATE TABLE dbo.PpcCalendarExceptions (
    Id            INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode   NVARCHAR(50)  NOT NULL,
    Name          NVARCHAR(100) NOT NULL,
    ExceptionType NVARCHAR(20)  NOT NULL,      -- Holiday | Shutdown | Maintenance | ExtraWorkingDay
    DateFrom      DATE          NOT NULL,
    DateTo        DATE          NOT NULL,
    WorkstationId INT           NULL REFERENCES dbo.PpcWorkstations(Id),  -- NULL = whole plant
    Remarks       NVARCHAR(500) NULL,
    Status        NVARCHAR(20)  NOT NULL,
    CreatedBy     NVARCHAR(100) NOT NULL,
    CreatedAt     DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy     NVARCHAR(100) NOT NULL,
    UpdatedAt     DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version       INT           NOT NULL DEFAULT 1
);

IF OBJECT_ID('dbo.PpcWorkingWeek', 'U') IS NULL
CREATE TABLE dbo.PpcWorkingWeek (
    CompanyCode NVARCHAR(50)  NOT NULL PRIMARY KEY,
    WorkingDays NVARCHAR(20)  NOT NULL,        -- 0 = Sunday ... 6 = Saturday, e.g. 1,2,3,4,5,6
    UpdatedBy   NVARCHAR(100) NOT NULL,
    UpdatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME()
);

IF OBJECT_ID('dbo.PpcRoutings', 'U') IS NULL
CREATE TABLE dbo.PpcRoutings (
    Id            INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode   NVARCHAR(50)  NOT NULL,
    Code          NVARCHAR(20)  NOT NULL,
    VersionNo     INT           NOT NULL,
    Name          NVARCHAR(100) NOT NULL,
    ItemCode      NVARCHAR(50)  NULL,
    ItemName      NVARCHAR(200) NULL,
    BomCode       NVARCHAR(50)  NULL,          -- SAP production BOM (OITT.Code), read only
    EffectiveDate DATE          NULL,
    ExpiryDate    DATE          NULL,
    Status        NVARCHAR(20)  NOT NULL,      -- Draft | Active | Inactive
    ActivatedAt   DATETIME2     NULL,          -- once set, the version is never edited or deleted
    Remarks       NVARCHAR(500) NULL,
    CreatedBy     NVARCHAR(100) NOT NULL,
    CreatedAt     DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy     NVARCHAR(100) NOT NULL,
    UpdatedAt     DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version       INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code, VersionNo)
);

IF OBJECT_ID('dbo.PpcRoutingOperations', 'U') IS NULL
CREATE TABLE dbo.PpcRoutingOperations (
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    RoutingId       INT           NOT NULL REFERENCES dbo.PpcRoutings(Id) ON DELETE CASCADE,
    CompanyCode     NVARCHAR(50)  NOT NULL,
    Sequence        INT           NOT NULL CHECK (Sequence > 0),
    OperationId     INT           NOT NULL REFERENCES dbo.PpcOperations(Id),
    OperationCode   NVARCHAR(20)  NOT NULL,    -- copied, so a later rename does not rewrite history
    OperationName   NVARCHAR(100) NOT NULL,
    WorkstationId   INT           NULL REFERENCES dbo.PpcWorkstations(Id),
    WorkstationName NVARCHAR(100) NULL,
    SetupMinutes    DECIMAL(12,2) NOT NULL CHECK (SetupMinutes >= 0),
    RunMinutes      DECIMAL(12,2) NOT NULL CHECK (RunMinutes >= 0),
    OperatorCount   INT           NOT NULL CHECK (OperatorCount >= 0),
    Mandatory       BIT           NOT NULL,
    QualityCheck    BIT           NOT NULL,
    Instructions    NVARCHAR(2000) NULL,
    Remarks         NVARCHAR(500) NULL,
    UNIQUE (RoutingId, Sequence)
);

IF OBJECT_ID('dbo.PpcMasterAudit', 'U') IS NULL
CREATE TABLE dbo.PpcMasterAudit (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode NVARCHAR(50)  NOT NULL,
    Entity      NVARCHAR(30)  NOT NULL,
    RecordId    INT           NOT NULL,
    Action      NVARCHAR(30)  NOT NULL,
    Detail      NVARCHAR(MAX) NULL,
    ChangedBy   NVARCHAR(100) NOT NULL,
    ChangedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    INDEX IX_PpcMasterAudit_Record (CompanyCode, Entity, RecordId)
);
