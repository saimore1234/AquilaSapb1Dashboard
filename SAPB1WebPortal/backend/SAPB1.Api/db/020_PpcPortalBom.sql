-- PPC portal BOMs: bills of material created and maintained inside the portal (components, operations, versions, configuration),
-- and the immutable BOM snapshot a work order keeps. PORTAL database only. SAP B1 is never written.
-- SAP production BOMs stay in SAP (read only); a portal BOM is a separate record with its own code, version and history.
-- Additive and safe to re-run. Run by a database administrator after a backup, after 019.
-- Rollback: 020_PpcPortalBom_rollback.sql (deletes every portal BOM and the BOM snapshot columns of work orders).

IF OBJECT_ID('dbo.PpcBoms', 'U') IS NULL
CREATE TABLE dbo.PpcBoms (
    Id            INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode   NVARCHAR(50)   NOT NULL,
    BomCode       NVARCHAR(30)   NOT NULL,            -- BOM-000001: shared by every version of one BOM, numbered per company
    VersionNo     INT            NOT NULL,
    ItemCode      NVARCHAR(50)   NOT NULL,
    ItemName      NVARCHAR(200)  NULL,
    Uom           NVARCHAR(20)   NULL,
    Quantity      DECIMAL(19,6)  NOT NULL CHECK (Quantity > 0),   -- the quantity of the finished item the lines are written for
    Status        NVARCHAR(10)   NOT NULL CHECK (Status IN ('Draft','Active','Inactive','Archived')),
    IsDefault     BIT            NOT NULL DEFAULT 0,
    MultiLevel    BIT            NOT NULL DEFAULT 0,      -- explode sub-assemblies that have their own BOM into their materials
    EffectiveFrom DATE           NULL,
    EffectiveTo   DATE           NULL,
    Instructions  NVARCHAR(2000) NULL,
    Remarks       NVARCHAR(500)  NULL,
    CreatedBy     NVARCHAR(100)  NOT NULL,
    CreatedAt     DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy     NVARCHAR(100)  NOT NULL,
    UpdatedAt     DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    Version       INT            NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, BomCode, VersionNo)
);

IF OBJECT_ID('dbo.PpcBomItems', 'U') IS NULL
CREATE TABLE dbo.PpcBomItems (
    Id            INT IDENTITY(1,1) PRIMARY KEY,
    BomId         INT            NOT NULL REFERENCES dbo.PpcBoms(Id) ON DELETE CASCADE,
    LineNumber    INT            NOT NULL,
    ItemCode      NVARCHAR(50)   NOT NULL,
    ItemName      NVARCHAR(200)  NULL,
    Uom           NVARCHAR(20)   NULL,
    Quantity      DECIMAL(19,6)  NOT NULL CHECK (Quantity > 0),
    ScrapPercent  DECIMAL(9,3)   NOT NULL DEFAULT 0 CHECK (ScrapPercent >= 0 AND ScrapPercent < 100),
    Warehouse     NVARCHAR(20)   NULL,
    Rate          DECIMAL(19,6)  NOT NULL DEFAULT 0 CHECK (Rate >= 0),
    OperationSeq  INT            NULL,                    -- the operation that consumes this component
    Remarks       NVARCHAR(200)  NULL,
    UNIQUE (BomId, LineNumber)
);

IF OBJECT_ID('dbo.PpcBomOperations', 'U') IS NULL
CREATE TABLE dbo.PpcBomOperations (
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    BomId           INT            NOT NULL REFERENCES dbo.PpcBoms(Id) ON DELETE CASCADE,
    Sequence        INT            NOT NULL,
    OperationId     INT            NOT NULL,
    OperationCode   NVARCHAR(20)   NOT NULL,
    OperationName   NVARCHAR(100)  NOT NULL,
    WorkstationId   INT            NOT NULL,
    WorkstationName NVARCHAR(100)  NOT NULL,
    SetupMinutes    DECIMAL(12,2)  NOT NULL CHECK (SetupMinutes >= 0),
    RunMinutes      DECIMAL(12,2)  NOT NULL CHECK (RunMinutes >= 0),   -- per batch; a batch is BatchSize units
    BatchSize       DECIMAL(19,3)  NOT NULL DEFAULT 1 CHECK (BatchSize > 0),
    HourRate        DECIMAL(19,4)  NOT NULL DEFAULT 0 CHECK (HourRate >= 0),
    Mandatory       BIT            NOT NULL,
    QualityCheck    BIT            NOT NULL,
    DependsOnSeq    INT            NULL,
    Instructions    NVARCHAR(2000) NULL,
    UNIQUE (BomId, Sequence)
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcBoms_Item' AND object_id = OBJECT_ID('dbo.PpcBoms'))
    CREATE INDEX IX_PpcBoms_Item ON dbo.PpcBoms (CompanyCode, ItemCode, Status);

-- the work order keeps which BOM it came from and a complete copy of it
IF COL_LENGTH('dbo.PpcWorkOrders', 'BomSource') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD BomSource NVARCHAR(10) NULL, BomRef NVARCHAR(50) NULL, BomVersion INT NULL, BomSnapshot NVARCHAR(MAX) NULL;

IF COL_LENGTH('dbo.PpcWorkOrderMaterials', 'ScrapPercent') IS NULL
    ALTER TABLE dbo.PpcWorkOrderMaterials ADD ScrapPercent DECIMAL(9,3) NOT NULL DEFAULT 0, Rate DECIMAL(19,6) NOT NULL DEFAULT 0, OperationSeq INT NULL;

IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'BatchSize') IS NULL
    ALTER TABLE dbo.PpcWorkOrderOperations ADD BatchSize DECIMAL(19,3) NOT NULL DEFAULT 1, HourRate DECIMAL(19,4) NOT NULL DEFAULT 0, DependsOnSeq INT NULL;
