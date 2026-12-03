-- MRP workflow: sales-order-driven MRP documents with versions, requirements, exceptions, approval, notifications and revision requests,
-- item planning settings, and the links from production plans and work orders back to the approved MRP version.
-- PORTAL database only. SAP is only read; nothing here writes to SAP and no purchase or production document is created in SAP.
-- Additive and safe to re-run. NOT applied automatically: a database administrator runs it after a backup, after 021.
-- Rollback: 022_PpcMrpWorkflow_rollback.sql

-- how an item is planned. Overrides SAP's procurement method when present; an item is never classified from its name.
IF OBJECT_ID('dbo.PpcItemPlanning', 'U') IS NULL
CREATE TABLE dbo.PpcItemPlanning (
    CompanyCode       NVARCHAR(50)  NOT NULL,
    ItemCode          NVARCHAR(50)  NOT NULL,
    Method            NVARCHAR(15)  NOT NULL CHECK (Method IN ('Manufacture','Purchase','Subcontract','NonPlanning')),
    PlanningEnabled   BIT           NOT NULL DEFAULT 1,
    DefaultBomRef     NVARCHAR(50)  NULL,       -- a portal BOM code (its active version is used); NULL = the item's default BOM
    DefaultWarehouse  NVARCHAR(8)   NULL,
    LeadTimeDays      INT           NULL CHECK (LeadTimeDays >= 0),
    SafetyStock       DECIMAL(19,6) NULL CHECK (SafetyStock >= 0),
    MinOrderQty       DECIMAL(19,6) NULL CHECK (MinOrderQty >= 0),
    OrderMultiple     DECIMAL(19,6) NULL CHECK (OrderMultiple > 0),
    PreferredSupplier NVARCHAR(15)  NULL,
    UpdatedBy         NVARCHAR(100) NOT NULL,
    UpdatedAt         DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version           INT           NOT NULL DEFAULT 1,
    PRIMARY KEY (CompanyCode, ItemCode)
);

-- one MRP document per sales order; its versions hold the calculations
IF OBJECT_ID('dbo.PpcMrpDocs', 'U') IS NULL
CREATE TABLE dbo.PpcMrpDocs (
    Id                INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode       NVARCHAR(50)  NOT NULL,
    SalesOrderEntry   INT           NOT NULL,
    SalesOrderNum     INT           NOT NULL,
    CustomerCode      NVARCHAR(15)  NULL,
    CustomerName      NVARCHAR(100) NULL,
    OrderDate         DATE          NULL,
    DeliveryDate      DATE          NULL,
    Status            NVARCHAR(20)  NOT NULL CHECK (Status IN ('Calculating','Draft','PendingReview','NeedsCorrection','Approved','Rejected','Superseded','Cancelled','Failed')),
    CurrentVersionNo  INT           NOT NULL DEFAULT 0,
    ApprovedVersionNo INT           NULL,
    Fingerprint       NVARCHAR(64)  NULL,       -- of the sales order as last planned
    Planner           NVARCHAR(100) NULL,
    CreatedAt         DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy         NVARCHAR(100) NOT NULL,
    UpdatedAt         DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version           INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, SalesOrderEntry)
);

IF OBJECT_ID('dbo.PpcMrpVersions', 'U') IS NULL
CREATE TABLE dbo.PpcMrpVersions (
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    MrpId           INT            NOT NULL REFERENCES dbo.PpcMrpDocs(Id),
    VersionNo       INT            NOT NULL,
    Status          NVARCHAR(20)   NOT NULL CHECK (Status IN ('Calculating','Draft','PendingReview','NeedsCorrection','Approved','Rejected','Superseded','Cancelled','Failed')),
    Reason          NVARCHAR(200)  NOT NULL,     -- why this version exists: submitted, amended, recalculated, revision request
    Fingerprint     NVARCHAR(64)   NULL,
    CalculatedBy    NVARCHAR(100)  NOT NULL,
    CalculatedAt    DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    SapReadAt       DATETIME2      NULL,
    DemandJson      NVARCHAR(MAX)  NULL,         -- the sales order lines as read from SAP
    TreeJson        NVARCHAR(MAX)  NULL,         -- the BOM explosion
    WarningsJson    NVARCHAR(MAX)  NULL,
    DecidedBy       NVARCHAR(100)  NULL,
    DecidedRole     NVARCHAR(100)  NULL,
    DecidedAt       DATETIME2      NULL,
    DecisionComment NVARCHAR(500)  NULL,
    WasApproved     BIT            NOT NULL DEFAULT 0,   -- stays 1 when a later approved version supersedes it
    UNIQUE (MrpId, VersionNo)
);

IF OBJECT_ID('dbo.PpcMrpRequirements', 'U') IS NULL
CREATE TABLE dbo.PpcMrpRequirements (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    VersionId      INT            NOT NULL REFERENCES dbo.PpcMrpVersions(Id),
    LineNumber     INT            NOT NULL,
    Action         NVARCHAR(15)   NOT NULL CHECK (Action IN ('Manufacture','Purchase','Subcontract','Sufficient','NonPlanning','Review')),
    ItemCode       NVARCHAR(50)   NOT NULL,
    ItemName       NVARCHAR(200)  NULL,
    Uom            NVARCHAR(20)   NULL,
    ItemType       NVARCHAR(20)   NOT NULL,
    Level          INT            NOT NULL,
    Warehouse      NVARCHAR(8)    NOT NULL,
    RequiredDate   DATE           NOT NULL,
    OrderDate      DATE           NULL,
    LeadTimeDays   INT            NOT NULL,
    Gross          DECIMAL(19,6)  NOT NULL,
    OnHand         DECIMAL(19,6)  NOT NULL,
    OtherCommitted DECIMAL(19,6)  NOT NULL,
    SafetyStock    DECIMAL(19,6)  NOT NULL,
    OpenPurchase   DECIMAL(19,6)  NOT NULL,
    OpenProduction DECIMAL(19,6)  NOT NULL,
    FromStock      DECIMAL(19,6)  NOT NULL,
    FromSupply     DECIMAL(19,6)  NOT NULL,
    Net            DECIMAL(19,6)  NOT NULL,      -- as calculated; never changed
    Proposed       DECIMAL(19,6)  NOT NULL CHECK (Proposed >= 0),   -- after minimum order and multiple; the planner may change it before approval
    BomSource      NVARCHAR(10)   NULL,
    BomRef         NVARCHAR(50)   NULL,
    BomVersion     INT            NULL,
    VendorCode     NVARCHAR(15)   NULL,
    VendorName     NVARCHAR(100)  NULL,
    Sources        NVARCHAR(500)  NULL,          -- the sales order lines behind it
    UsedIn         NVARCHAR(500)  NULL,          -- the parent items behind it
    IsLate         BIT            NOT NULL DEFAULT 0,
    Excluded       BIT            NOT NULL DEFAULT 0,
    ExcludeReason  NVARCHAR(300)  NULL,
    EditedBy       NVARCHAR(100)  NULL,
    EditedAt       DATETIME2      NULL,
    UNIQUE (VersionId, LineNumber)
);

IF OBJECT_ID('dbo.PpcMrpExceptions', 'U') IS NULL
CREATE TABLE dbo.PpcMrpExceptions (
    Id        INT IDENTITY(1,1) PRIMARY KEY,
    VersionId INT            NOT NULL REFERENCES dbo.PpcMrpVersions(Id),
    Severity  NVARCHAR(10)   NOT NULL CHECK (Severity IN ('Blocking','Warning')),
    Code      NVARCHAR(30)   NOT NULL,
    ItemCode  NVARCHAR(50)   NULL,
    Message   NVARCHAR(500)  NOT NULL
);

-- every sales order state seen by the synchronisation, once: the same state seen again does nothing
IF OBJECT_ID('dbo.PpcMrpSalesEvents', 'U') IS NULL
CREATE TABLE dbo.PpcMrpSalesEvents (
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode     NVARCHAR(50)  NOT NULL,
    SalesOrderEntry INT           NOT NULL,
    Fingerprint     NVARCHAR(64)  NOT NULL,
    Kind            NVARCHAR(12)  NOT NULL,     -- Submitted | Amended | Cancelled | Closed | Ignored
    Outcome         NVARCHAR(10)  NOT NULL,     -- Done | Failed
    Message         NVARCHAR(500) NULL,
    Attempts        INT           NOT NULL DEFAULT 1,
    MrpId           INT           NULL,
    VersionNo       INT           NULL,
    ReceivedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UNIQUE (CompanyCode, SalesOrderEntry, Fingerprint)
);

-- in-app notifications; read status is separate from the MRP's own status
IF OBJECT_ID('dbo.PpcMrpNotifications', 'U') IS NULL
CREATE TABLE dbo.PpcMrpNotifications (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode NVARCHAR(50)  NOT NULL,
    Username    NVARCHAR(100) NOT NULL,
    MrpId       INT           NOT NULL REFERENCES dbo.PpcMrpDocs(Id),
    VersionNo   INT           NOT NULL,
    Title       NVARCHAR(200) NOT NULL,
    Body        NVARCHAR(500) NOT NULL,
    Link        NVARCHAR(200) NOT NULL,
    CreatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    ReadAt      DATETIME2     NULL,
    UNIQUE (CompanyCode, Username, MrpId, VersionNo)
);

-- PPC asks for a change to approved demand; only a new, approved MRP version changes it
IF OBJECT_ID('dbo.PpcMrpRevisionRequests', 'U') IS NULL
CREATE TABLE dbo.PpcMrpRevisionRequests (
    Id            INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode   NVARCHAR(50)  NOT NULL,
    MrpId         INT           NOT NULL REFERENCES dbo.PpcMrpDocs(Id),
    WorkOrderId   INT           NULL,
    ItemCode      NVARCHAR(50)  NOT NULL,
    CurrentQty    DECIMAL(19,6) NOT NULL,
    RequestedQty  DECIMAL(19,6) NOT NULL CHECK (RequestedQty >= 0),
    Reason        NVARCHAR(500) NOT NULL,
    Status        NVARCHAR(10)  NOT NULL CHECK (Status IN ('Open','Applied','Declined')),
    AppliedInVersion INT        NULL,
    RequestedBy   NVARCHAR(100) NOT NULL,
    RequestedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    DecidedBy     NVARCHAR(100) NULL,
    DecidedAt     DATETIME2     NULL
);

-- the hand-off: a production plan made from one approved MRP version, once
IF COL_LENGTH('dbo.PpcPlans', 'MrpId') IS NULL
    ALTER TABLE dbo.PpcPlans ADD MrpId INT NULL, MrpVersionNo INT NULL;
-- dynamic, so the script runs as one batch (the new columns are not known when the batch is compiled)
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_PpcPlans_MrpVersion')
    EXEC('CREATE UNIQUE INDEX UQ_PpcPlans_MrpVersion ON dbo.PpcPlans (CompanyCode, MrpId, MrpVersionNo) WHERE MrpId IS NOT NULL');

IF COL_LENGTH('dbo.PpcWorkOrders', 'MrpId') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD MrpId INT NULL, MrpVersionNo INT NULL, ApprovedQty DECIMAL(19,6) NULL, SalesOrderNum INT NULL, CustomerCode NVARCHAR(15) NULL;

-- purchase requirements handed to the purchase team as approved proposals (existing proposal list); no SAP purchase order is created
IF COL_LENGTH('dbo.PpcMrpRuns', 'MrpId') IS NULL
    ALTER TABLE dbo.PpcMrpRuns ADD MrpId INT NULL, MrpVersionNo INT NULL;
