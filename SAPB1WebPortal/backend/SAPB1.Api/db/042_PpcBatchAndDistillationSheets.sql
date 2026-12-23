-- Work order Distillation Sheet and Batch Sheet (manufacturing documentation), with their six configurable masters.
-- PORTAL database only: nothing here touches SAP and nothing posts stock. Additive and safe to re-run. Run after 041, after a backup.
-- Rollback: 042_PpcBatchAndDistillationSheets_rollback.sql
--
-- Masters follow the production-master convention (Id, CompanyCode, Code, Status Active/Inactive, audit columns, Version; UNIQUE (CompanyCode, Code)).
-- A sheet keeps a SNAPSHOT of the master lines it was made from (code, text, norm, limits), so a later change to a master never rewrites a saved sheet.
-- Quantities that are calculated (difference, balance, total time) are NOT stored; they are worked out from the entered values every time.

-- ================================================================ masters
IF OBJECT_ID('dbo.PpcBatchSafetyInstructions', 'U') IS NULL
CREATE TABLE dbo.PpcBatchSafetyInstructions (
    Id                  INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode         NVARCHAR(50)  NOT NULL,
    Code                NVARCHAR(20)  NOT NULL,
    Description         NVARCHAR(500) NOT NULL,
    SequenceNo          INT           NULL,
    ApplicableItemCode  NVARCHAR(50)  NULL,   -- empty = every product
    ApplicableItemGroup NVARCHAR(50)  NULL,
    RevisionNo          INT           NULL,
    Status              NVARCHAR(20)  NOT NULL,
    CreatedBy           NVARCHAR(100) NOT NULL,
    CreatedAt           DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy           NVARCHAR(100) NOT NULL,
    UpdatedAt           DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version             INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code)
);

IF OBJECT_ID('dbo.PpcBatchParameters', 'U') IS NULL
CREATE TABLE dbo.PpcBatchParameters (
    Id                  INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode         NVARCHAR(50)  NOT NULL,
    Code                NVARCHAR(20)  NOT NULL,
    Name                NVARCHAR(100) NOT NULL,
    Uom                 NVARCHAR(20)  NULL,
    NormValue           DECIMAL(19,6) NULL,
    MinValue            DECIMAL(19,6) NULL,
    MaxValue            DECIMAL(19,6) NULL,
    SequenceNo          INT           NULL,
    ApplicableItemCode  NVARCHAR(50)  NULL,
    ApplicableItemGroup NVARCHAR(50)  NULL,
    Status              NVARCHAR(20)  NOT NULL,
    CreatedBy           NVARCHAR(100) NOT NULL,
    CreatedAt           DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy           NVARCHAR(100) NOT NULL,
    UpdatedAt           DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version             INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code)
);

IF OBJECT_ID('dbo.PpcBatchProcessSteps', 'U') IS NULL
CREATE TABLE dbo.PpcBatchProcessSteps (
    Id                  INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode         NVARCHAR(50)  NOT NULL,
    Code                NVARCHAR(20)  NOT NULL,
    Description         NVARCHAR(500) NOT NULL,
    SequenceNo          INT           NULL,
    StdQty              DECIMAL(19,6) NULL,
    Uom                 NVARCHAR(20)  NULL,
    QtyBasis            NVARCHAR(10)  NULL CHECK (QtyBasis IN ('PerBatch','PerUnit')),   -- PerUnit: the norm is per unit of batch quantity and is scaled
    StdTemperature      DECIMAL(19,6) NULL,
    StdDurationMinutes  DECIMAL(19,6) NULL,
    ApplicableItemCode  NVARCHAR(50)  NULL,
    ApplicableItemGroup NVARCHAR(50)  NULL,
    Status              NVARCHAR(20)  NOT NULL,
    CreatedBy           NVARCHAR(100) NOT NULL,
    CreatedAt           DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy           NVARCHAR(100) NOT NULL,
    UpdatedAt           DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version             INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code)
);

IF OBJECT_ID('dbo.PpcBatchMaterialCategories', 'U') IS NULL
CREATE TABLE dbo.PpcBatchMaterialCategories (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode NVARCHAR(50)  NOT NULL,
    Code        NVARCHAR(20)  NOT NULL,
    Name        NVARCHAR(100) NOT NULL,
    Kind        NVARCHAR(20)  NOT NULL CHECK (Kind IN ('Input','Output','Residue','VapourLoss','OtherLoss')),
    SequenceNo  INT           NULL,
    Status      NVARCHAR(20)  NOT NULL,
    CreatedBy   NVARCHAR(100) NOT NULL,
    CreatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy   NVARCHAR(100) NOT NULL,
    UpdatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version     INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code)
);

IF OBJECT_ID('dbo.PpcDistillationCategories', 'U') IS NULL
CREATE TABLE dbo.PpcDistillationCategories (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode NVARCHAR(50)  NOT NULL,
    Code        NVARCHAR(20)  NOT NULL,
    Name        NVARCHAR(100) NOT NULL,
    Kind        NVARCHAR(20)  NOT NULL CHECK (Kind IN ('Input','Output','Residue','VapourLoss','OtherLoss')),
    SequenceNo  INT           NULL,
    Status      NVARCHAR(20)  NOT NULL,
    CreatedBy   NVARCHAR(100) NOT NULL,
    CreatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy   NVARCHAR(100) NOT NULL,
    UpdatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version     INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code)
);

IF OBJECT_ID('dbo.PpcDistillationVessels', 'U') IS NULL
CREATE TABLE dbo.PpcDistillationVessels (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode NVARCHAR(50)  NOT NULL,
    Code        NVARCHAR(20)  NOT NULL,
    Name        NVARCHAR(100) NOT NULL,
    Capacity    DECIMAL(19,6) NULL,
    CapacityUom NVARCHAR(20)  NULL,
    Location    NVARCHAR(100) NULL,
    Status      NVARCHAR(20)  NOT NULL,
    CreatedBy   NVARCHAR(100) NOT NULL,
    CreatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy   NVARCHAR(100) NOT NULL,
    UpdatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version     INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, Code)
);

-- ================================================================ Distillation Sheet
IF OBJECT_ID('dbo.PpcDistillationSheets', 'U') IS NULL
CREATE TABLE dbo.PpcDistillationSheets (
    Id                    INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode           NVARCHAR(50)  NOT NULL,
    WorkOrderId           INT           NOT NULL REFERENCES dbo.PpcWorkOrders (Id),
    SheetNo               INT           NOT NULL,                 -- 1, 2, 3 ... per work order (one per distillation batch)
    RevisionNo            INT           NOT NULL DEFAULT 0,       -- a revision is a new row; the earlier one is kept as Superseded
    SupersedesId          INT           NULL REFERENCES dbo.PpcDistillationSheets (Id),
    ClientKey             NVARCHAR(40)  NULL,                     -- stops a double click creating two sheets
    BatchNo               NVARCHAR(50)  NULL,
    BatchQty              DECIMAL(19,6) NOT NULL,                 -- from the work order at creation (editable while Draft)
    Uom                   NVARCHAR(20)  NULL,
    DistillationDate      DATE          NULL,
    VesselCode            NVARCHAR(20)  NULL,
    VesselName            NVARCHAR(100) NULL,
    DistilledBy           NVARCHAR(100) NULL,
    HeatingGivenAt        DATETIME2     NULL,
    HeatingStoppedAt      DATETIME2     NULL,
    DistillationStartedAt DATETIME2     NULL,
    DistillationCompletedAt DATETIME2   NULL,
    VacuumApplied         BIT           NOT NULL DEFAULT 0,
    VacuumUnit            NVARCHAR(20)  NULL,
    VacuumStartedAt       DATETIME2     NULL,
    VacuumStoppedAt       DATETIME2     NULL,
    ChargeMaterial        NVARCHAR(200) NULL,                     -- as on the paper sheet header
    ChargeBy              NVARCHAR(100) NULL,
    VacuumPumpNo          NVARCHAR(50)  NULL,
    BoilerSetting         NVARCHAR(50)  NULL,
    VacuumGivenAt         DATETIME2     NULL,
    VacuumLockedAt        DATETIME2     NULL,
    ChargeStartedAt       DATETIME2     NULL,
    ChargeEndedAt         DATETIME2     NULL,
    DropChecked           NVARCHAR(10)  NULL CHECK (DropChecked IN ('OK','NotOK')),
    ResidueUnloadedAt     DATETIME2     NULL,
    Remarks               NVARCHAR(2000) NULL,
    PreparedBy            NVARCHAR(100) NULL,
    CheckedBy             NVARCHAR(100) NULL,
    ApprovedBy            NVARCHAR(100) NULL,
    Status                NVARCHAR(20)  NOT NULL CHECK (Status IN ('Draft','Submitted','Approved','Superseded','Cancelled')),
    SubmittedBy           NVARCHAR(100) NULL,
    SubmittedAt           DATETIME2     NULL,
    ApprovedAt            DATETIME2     NULL,
    CreatedBy             NVARCHAR(100) NOT NULL,
    CreatedAt             DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy             NVARCHAR(100) NULL,
    UpdatedAt             DATETIME2     NULL,
    Version               INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, WorkOrderId, SheetNo, RevisionNo)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PpcDistillationSheets_ClientKey')
    CREATE UNIQUE INDEX UX_PpcDistillationSheets_ClientKey ON dbo.PpcDistillationSheets (CompanyCode, ClientKey) WHERE ClientKey IS NOT NULL;

IF OBJECT_ID('dbo.PpcDistillationReadings', 'U') IS NULL
CREATE TABLE dbo.PpcDistillationReadings (
    Id           INT IDENTITY(1,1) PRIMARY KEY,
    SheetId      INT           NOT NULL REFERENCES dbo.PpcDistillationSheets (Id) ON DELETE CASCADE,
    RowNo       INT           NOT NULL,
    FractionNo   NVARCHAR(20)  NULL,
    ReadingDate  DATE          NULL,
    ReadingTime  NCHAR(5)      NULL,                -- HH:mm
    TopTemp      DECIMAL(19,4) NULL,
    BottomTemp   DECIMAL(19,4) NULL,
    VacuumReading DECIMAL(19,4) NULL,
    NetWeight    DECIMAL(19,6) NULL,
    Remarks      NVARCHAR(500) NULL,
    RecordedBy   NVARCHAR(100) NULL
);

IF OBJECT_ID('dbo.PpcDistillationFractions', 'U') IS NULL
CREATE TABLE dbo.PpcDistillationFractions (
    Id           INT IDENTITY(1,1) PRIMARY KEY,
    SheetId      INT           NOT NULL REFERENCES dbo.PpcDistillationSheets (Id) ON DELETE CASCADE,
    RowNo       INT           NOT NULL,
    FractionNo   NVARCHAR(20)  NULL,
    FractionName NVARCHAR(100) NULL,
    Quantity     DECIMAL(19,6) NULL,
    Uom          NVARCHAR(20)  NULL,
    GcResult     NVARCHAR(100) NULL,                -- GC percentage or any quality result as written
    Remarks      NVARCHAR(500) NULL
);

IF OBJECT_ID('dbo.PpcDistillationBalance', 'U') IS NULL
CREATE TABLE dbo.PpcDistillationBalance (
    Id           INT IDENTITY(1,1) PRIMARY KEY,
    SheetId      INT           NOT NULL REFERENCES dbo.PpcDistillationSheets (Id) ON DELETE CASCADE,
    RowNo       INT           NOT NULL,
    CategoryCode NVARCHAR(20)  NULL,
    CategoryName NVARCHAR(100) NOT NULL,
    Kind         NVARCHAR(20)  NOT NULL CHECK (Kind IN ('Input','Output','Residue','VapourLoss','OtherLoss')),
    Quantity     DECIMAL(19,6) NULL,
    Uom          NVARCHAR(20)  NULL,
    Remarks      NVARCHAR(500) NULL
);

-- ================================================================ Batch Sheet
IF OBJECT_ID('dbo.PpcBatchSheets', 'U') IS NULL
CREATE TABLE dbo.PpcBatchSheets (
    Id               INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode      NVARCHAR(50)  NOT NULL,
    WorkOrderId      INT           NOT NULL REFERENCES dbo.PpcWorkOrders (Id),
    SheetNo          INT           NOT NULL,
    RevisionNo       INT           NOT NULL DEFAULT 0,
    SupersedesId     INT           NULL REFERENCES dbo.PpcBatchSheets (Id),
    ClientKey        NVARCHAR(40)  NULL,
    BatchSheetNumber NVARCHAR(40)  NOT NULL,           -- BS-<work order>-<sheet no>
    BatchNo          NVARCHAR(50)  NULL,
    BatchDate        DATE          NULL,
    ReactorNo        NVARCHAR(50)  NULL,
    SapReference     NVARCHAR(50)  NULL,           -- the SAP production document the paper sheet quotes
    FormRevisionNo   NVARCHAR(20)  NULL,           -- the printed form's own revision number and date
    FormRevisionDate DATE          NULL,
    BatchQty         DECIMAL(19,6) NOT NULL,           -- from the work order at creation (editable while Draft); proportional quantities follow it
    Uom              NVARCHAR(20)  NULL,
    PreparedBy       NVARCHAR(100) NULL,
    CheckedBy        NVARCHAR(100) NULL,
    ApprovedBy       NVARCHAR(100) NULL,
    Remarks          NVARCHAR(2000) NULL,
    Status           NVARCHAR(20)  NOT NULL CHECK (Status IN ('Draft','Submitted','Approved','Superseded','Cancelled')),
    SubmittedBy      NVARCHAR(100) NULL,
    SubmittedAt      DATETIME2     NULL,
    ApprovedAt       DATETIME2     NULL,
    CreatedBy        NVARCHAR(100) NOT NULL,
    CreatedAt        DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy        NVARCHAR(100) NULL,
    UpdatedAt        DATETIME2     NULL,
    Version          INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, WorkOrderId, SheetNo, RevisionNo)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PpcBatchSheets_ClientKey')
    CREATE UNIQUE INDEX UX_PpcBatchSheets_ClientKey ON dbo.PpcBatchSheets (CompanyCode, ClientKey) WHERE ClientKey IS NOT NULL;

IF OBJECT_ID('dbo.PpcBatchSheetSafety', 'U') IS NULL
CREATE TABLE dbo.PpcBatchSheetSafety (
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    SheetId         INT           NOT NULL REFERENCES dbo.PpcBatchSheets (Id) ON DELETE CASCADE,
    RowNo          INT           NOT NULL,
    InstructionCode NVARCHAR(20)  NULL,
    Description     NVARCHAR(500) NOT NULL,        -- snapshot of the master text
    SequenceNo      INT           NULL,
    RevisionNo      INT           NULL,
    State           NVARCHAR(20)  NOT NULL CHECK (State IN ('Pending','Checked','NotApplicable')),
    Remarks         NVARCHAR(500) NULL,
    CheckedBy       NVARCHAR(100) NULL,
    CheckedAt       DATETIME2     NULL
);

IF OBJECT_ID('dbo.PpcBatchSheetMaterials', 'U') IS NULL
CREATE TABLE dbo.PpcBatchSheetMaterials (
    Id         INT IDENTITY(1,1) PRIMARY KEY,
    SheetId    INT           NOT NULL REFERENCES dbo.PpcBatchSheets (Id) ON DELETE CASCADE,
    RowNo     INT           NOT NULL,
    ItemCode   NVARCHAR(50)  NULL,
    ItemName   NVARCHAR(200) NOT NULL,
    Uom        NVARCHAR(20)  NULL,
    PerUnit    DECIMAL(19,8) NULL,                 -- BOM quantity per unit of product (from the work order); proportional = PerUnit x BatchQty
    BomQty     DECIMAL(19,6) NULL,                 -- the proportional quantity at the time of saving (a manual row types it)
    ToleranceQty DECIMAL(19,6) NULL,               -- the plus/minus allowed on the actual quantity (for example 1860 +/- 10 Kg)
    ActualQty  DECIMAL(19,6) NULL,
    Remarks    NVARCHAR(500) NULL
);

IF OBJECT_ID('dbo.PpcBatchSheetParameters', 'U') IS NULL
CREATE TABLE dbo.PpcBatchSheetParameters (
    Id            INT IDENTITY(1,1) PRIMARY KEY,
    SheetId       INT           NOT NULL REFERENCES dbo.PpcBatchSheets (Id) ON DELETE CASCADE,
    RowNo        INT           NOT NULL,
    ParameterCode NVARCHAR(20)  NULL,
    ParameterName NVARCHAR(100) NOT NULL,
    Uom           NVARCHAR(20)  NULL,
    NormValue     DECIMAL(19,6) NULL,
    MinValue      DECIMAL(19,6) NULL,
    MaxValue      DECIMAL(19,6) NULL,
    ActualValue   NVARCHAR(100) NULL,              -- text, so a time or a note can be written as on the paper form
    Remarks       NVARCHAR(500) NULL,
    RecordedBy    NVARCHAR(100) NULL
);

IF OBJECT_ID('dbo.PpcBatchSheetProcess', 'U') IS NULL
CREATE TABLE dbo.PpcBatchSheetProcess (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    SheetId        INT           NOT NULL REFERENCES dbo.PpcBatchSheets (Id) ON DELETE CASCADE,
    RowNo         INT           NOT NULL,
    StepCode       NVARCHAR(20)  NULL,
    Description    NVARCHAR(500) NOT NULL,
    StdQty         DECIMAL(19,6) NULL,
    QtyBasis       NVARCHAR(10)  NULL,
    ProportionalQty DECIMAL(19,6) NULL,
    ActualQty      DECIMAL(19,6) NULL,
    Uom            NVARCHAR(20)  NULL,
    StartAt        DATETIME2     NULL,
    EndAt          DATETIME2     NULL,
    InitialTemp    DECIMAL(19,4) NULL,
    FinalTemp      DECIMAL(19,4) NULL,
    OperatorName   NVARCHAR(100) NULL,
    CheckedBy      NVARCHAR(100) NULL,
    Remarks        NVARCHAR(500) NULL
);

IF OBJECT_ID('dbo.PpcBatchSheetBalance', 'U') IS NULL
CREATE TABLE dbo.PpcBatchSheetBalance (
    Id           INT IDENTITY(1,1) PRIMARY KEY,
    SheetId      INT           NOT NULL REFERENCES dbo.PpcBatchSheets (Id) ON DELETE CASCADE,
    RowNo       INT           NOT NULL,
    CategoryCode NVARCHAR(20)  NULL,
    CategoryName NVARCHAR(100) NOT NULL,
    Kind         NVARCHAR(20)  NOT NULL CHECK (Kind IN ('Input','Output','Residue','VapourLoss','OtherLoss')),
    Quantity     DECIMAL(19,6) NULL,
    Uom          NVARCHAR(20)  NULL,
    Remarks      NVARCHAR(500) NULL
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcDistillationSheets_WorkOrder')
    CREATE INDEX IX_PpcDistillationSheets_WorkOrder ON dbo.PpcDistillationSheets (CompanyCode, WorkOrderId);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcBatchSheets_WorkOrder')
    CREATE INDEX IX_PpcBatchSheets_WorkOrder ON dbo.PpcBatchSheets (CompanyCode, WorkOrderId);
