-- MRP item-level Make / Buy / Both decisions, portal purchase requests and portal purchase orders.
-- The same item can be made, bought or split between the two in each MRP version. The item master (SAP and portal Item Planning) is only
-- a default suggestion and is never changed by a decision.
-- Approved buy quantities become DRAFT purchase requests in the portal; a purchase manager approves a request, and only an approved request
-- is converted into a DRAFT portal purchase order. Nothing here posts to SAP or writes a SAP table.
-- PORTAL database only. Additive and safe to re-run. Run after 027, after a backup.
-- Rollback: 028_PpcMrpItemDecisions_rollback.sql

-- ---------------------------------------------------------------- the planner's decision per requirement line of one MRP version
IF OBJECT_ID('dbo.PpcMrpItemDecisions', 'U') IS NULL
CREATE TABLE dbo.PpcMrpItemDecisions (
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode     NVARCHAR(50)  NOT NULL,
    MrpId           INT           NOT NULL,
    VersionId       INT           NOT NULL,
    VersionNo       INT           NOT NULL,
    RequirementId   INT           NOT NULL,
    ItemCode        NVARCHAR(50)  NOT NULL,
    Warehouse       NVARCHAR(20)  NOT NULL,
    RequiredDate    DATE          NOT NULL,
    SoDocEntry      INT           NULL,
    SoLineNum       INT           NULL,          -- the sales order line of a top-level item; NULL for components
    Decision        NVARCHAR(4)   NULL CHECK (Decision IN ('Make','Buy','Both')),   -- NULL = not decided (an unclassified item)
    Suggested       NVARCHAR(4)   NULL,          -- what Item Planning / SAP suggested; shown, never enforced
    NetQty          DECIMAL(19,6) NOT NULL,      -- the quantity to cover (the requirement's planned quantity); never counted twice
    MakeQty         DECIMAL(19,6) NOT NULL DEFAULT 0 CHECK (MakeQty >= 0),
    BuyQty          DECIMAL(19,6) NOT NULL DEFAULT 0 CHECK (BuyQty >= 0),
    CalcDecision    NVARCHAR(4)   NULL,          -- the decision the components of this version were exploded for
    CalcMakeQty     DECIMAL(19,6) NOT NULL DEFAULT 0,
    SupplierCode    NVARCHAR(15)  NULL,
    SupplierName    NVARCHAR(100) NULL,
    SupplierItemCode NVARCHAR(50) NULL,
    PurchaseUom     NVARCHAR(20)  NULL,
    Price           DECIMAL(19,6) NULL,
    Currency        NVARCHAR(3)   NULL,
    SupplierMoq     DECIMAL(19,6) NULL,
    SupplierMultiple DECIMAL(19,6) NULL,
    SupplierLeadDays INT          NULL,
    EstMakeCost     DECIMAL(19,2) NULL,          -- NULL = cannot be estimated (a missing rate is never taken as zero)
    EstMakeCostNote NVARCHAR(300) NULL,
    Status          NVARCHAR(12)  NOT NULL DEFAULT 'Suggested' CHECK (Status IN ('Suggested','Draft','Submitted','Approved','Superseded')),
    Reason          NVARCHAR(300) NULL,
    UpdatedBy       NVARCHAR(100) NOT NULL,
    UpdatedAt       DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version         INT           NOT NULL DEFAULT 1,
    CHECK (MakeQty + BuyQty = NetQty OR Decision IS NULL),
    UNIQUE (VersionId, RequirementId)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcMrpItemDecisions_Item' AND object_id = OBJECT_ID('dbo.PpcMrpItemDecisions'))
    CREATE INDEX IX_PpcMrpItemDecisions_Item ON dbo.PpcMrpItemDecisions (CompanyCode, ItemCode, Id DESC);

-- every change of a decision: before and after, who, when, why
IF OBJECT_ID('dbo.PpcMrpDecisionAudit', 'U') IS NULL
CREATE TABLE dbo.PpcMrpDecisionAudit (
    Id            INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode   NVARCHAR(50)  NOT NULL,
    DecisionId    INT           NOT NULL,
    MrpId         INT           NOT NULL,
    VersionNo     INT           NOT NULL,
    ItemCode      NVARCHAR(50)  NOT NULL,
    Action        NVARCHAR(30)  NOT NULL,
    OldDecision   NVARCHAR(4)   NULL,
    NewDecision   NVARCHAR(4)   NULL,
    OldMakeQty    DECIMAL(19,6) NULL,
    NewMakeQty    DECIMAL(19,6) NULL,
    OldBuyQty     DECIMAL(19,6) NULL,
    NewBuyQty     DECIMAL(19,6) NULL,
    OldSupplier   NVARCHAR(15)  NULL,
    NewSupplier   NVARCHAR(15)  NULL,
    Reason        NVARCHAR(300) NULL,
    ChangedBy     NVARCHAR(100) NOT NULL,
    ChangedAt     DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME()
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcMrpDecisionAudit_Item' AND object_id = OBJECT_ID('dbo.PpcMrpDecisionAudit'))
    CREATE INDEX IX_PpcMrpDecisionAudit_Item ON dbo.PpcMrpDecisionAudit (CompanyCode, ItemCode, Id DESC);

-- ---------------------------------------------------------------- supplier defaults per item (maintained in the portal; SAP's preferred vendor is read, never written)
IF OBJECT_ID('dbo.PpcItemSuppliers', 'U') IS NULL
CREATE TABLE dbo.PpcItemSuppliers (
    Id               INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode      NVARCHAR(50)  NOT NULL,
    ItemCode         NVARCHAR(50)  NOT NULL,
    SupplierCode     NVARCHAR(15)  NOT NULL,
    SupplierName     NVARCHAR(100) NULL,
    SupplierItemCode NVARCHAR(50)  NULL,
    PurchaseUom      NVARCHAR(20)  NULL,
    Price            DECIMAL(19,6) NULL CHECK (Price IS NULL OR Price >= 0),
    Currency         NVARCHAR(3)   NULL,
    MinOrderQty      DECIMAL(19,6) NULL,
    OrderMultiple    DECIMAL(19,6) NULL,
    LeadTimeDays     INT           NULL,
    IsDefault        BIT           NOT NULL DEFAULT 0,
    UpdatedBy        NVARCHAR(100) NOT NULL,
    UpdatedAt        DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UNIQUE (CompanyCode, ItemCode, SupplierCode)
);

-- ---------------------------------------------------------------- how approved buy quantities are grouped into purchase requests
IF OBJECT_ID('dbo.PpcPurchaseSettings', 'U') IS NULL
CREATE TABLE dbo.PpcPurchaseSettings (
    CompanyCode         NVARCHAR(50)  NOT NULL PRIMARY KEY,
    GroupByRequiredDate BIT           NOT NULL DEFAULT 1,
    GroupByWarehouse    BIT           NOT NULL DEFAULT 1,
    UpdatedBy           NVARCHAR(100) NOT NULL,
    UpdatedAt           DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME()
);

-- ---------------------------------------------------------------- portal purchase requests (PRQ-000001); never sent to SAP
IF OBJECT_ID('dbo.PpcPurchaseRequests', 'U') IS NULL
CREATE TABLE dbo.PpcPurchaseRequests (
    Id              INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode     NVARCHAR(50)  NOT NULL,
    Status          NVARCHAR(12)  NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Approved','Rejected','Converted','Cancelled')),
    Source          NVARCHAR(10)  NOT NULL DEFAULT 'MRP',
    GroupKey        NVARCHAR(200) NOT NULL,      -- one request per MRP version and group: the same hand-off run twice finds it
    SupplierCode    NVARCHAR(15)  NULL,          -- the preferred supplier of every line (lines of different suppliers are never combined)
    SupplierName    NVARCHAR(100) NULL,
    Currency        NVARCHAR(3)   NULL,
    Warehouse       NVARCHAR(20)  NULL,
    RequiredDate    DATE          NOT NULL,
    MrpId           INT           NULL,
    MrpVersionNo    INT           NULL,
    SoDocEntry      INT           NULL,
    SoDocNum        INT           NULL,
    CustomerName    NVARCHAR(100) NULL,
    Remarks         NVARCHAR(500) NULL,
    CreatedBy       NVARCHAR(100) NOT NULL,
    CreatedAt       DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    DecidedBy       NVARCHAR(100) NULL,
    DecidedAt       DATETIME2     NULL,
    DecisionComment NVARCHAR(500) NULL,
    UpdatedBy       NVARCHAR(100) NOT NULL,
    UpdatedAt       DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version         INT           NOT NULL DEFAULT 1,
    UNIQUE (CompanyCode, GroupKey)
);

IF OBJECT_ID('dbo.PpcPurchaseRequestLines', 'U') IS NULL
CREATE TABLE dbo.PpcPurchaseRequestLines (
    Id               INT IDENTITY(1,1) PRIMARY KEY,
    RequestId        INT           NOT NULL REFERENCES dbo.PpcPurchaseRequests(Id),
    CompanyCode      NVARCHAR(50)  NOT NULL,
    LineNumber       INT           NOT NULL,
    SourceRef        NVARCHAR(120) NOT NULL,     -- MRP, version, item, warehouse and date: a line is never created twice
    ItemCode         NVARCHAR(50)  NOT NULL,
    ItemName         NVARCHAR(200) NULL,
    Uom              NVARCHAR(20)  NULL,
    Quantity         DECIMAL(19,6) NOT NULL CHECK (Quantity > 0),
    SupplierCode     NVARCHAR(15)  NULL,
    SupplierName     NVARCHAR(100) NULL,
    SupplierItemCode NVARCHAR(50)  NULL,
    PurchaseUom      NVARCHAR(20)  NULL,
    Price            DECIMAL(19,6) NULL,
    Currency         NVARCHAR(3)   NULL,
    Warehouse        NVARCHAR(20)  NOT NULL,
    RequiredDate     DATE          NOT NULL,
    MrpId            INT           NULL,
    MrpVersionNo     INT           NULL,
    RequirementId    INT           NULL,
    DecisionId       INT           NULL,
    SoDocEntry       INT           NULL,
    SoDocNum         INT           NULL,
    SoLineNum        INT           NULL,
    UNIQUE (CompanyCode, SourceRef)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcPurchaseRequestLines_Mrp' AND object_id = OBJECT_ID('dbo.PpcPurchaseRequestLines'))
    CREATE INDEX IX_PpcPurchaseRequestLines_Mrp ON dbo.PpcPurchaseRequestLines (CompanyCode, MrpId, ItemCode, Warehouse);

-- ---------------------------------------------------------------- portal purchase orders (PPO-000001), made only from approved requests; never sent to SAP
IF OBJECT_ID('dbo.PpcPurchaseOrders', 'U') IS NULL
CREATE TABLE dbo.PpcPurchaseOrders (
    Id            INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode   NVARCHAR(50)  NOT NULL,
    Status        NVARCHAR(12)  NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft','Cancelled')),
    RequestId     INT           NOT NULL REFERENCES dbo.PpcPurchaseRequests(Id),
    SupplierCode  NVARCHAR(15)  NOT NULL,
    SupplierName  NVARCHAR(100) NULL,
    Currency      NVARCHAR(3)   NULL,
    Warehouse     NVARCHAR(20)  NULL,
    RequiredDate  DATE          NOT NULL,
    MrpId         INT           NULL,
    MrpVersionNo  INT           NULL,
    SoDocEntry    INT           NULL,
    SoDocNum      INT           NULL,
    CreatedBy     NVARCHAR(100) NOT NULL,
    CreatedAt     DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version       INT           NOT NULL DEFAULT 1,
    UNIQUE (RequestId, SupplierCode)            -- converting the same request twice makes nothing new
);

IF OBJECT_ID('dbo.PpcPurchaseOrderLines', 'U') IS NULL
CREATE TABLE dbo.PpcPurchaseOrderLines (
    Id               INT IDENTITY(1,1) PRIMARY KEY,
    OrderId          INT           NOT NULL REFERENCES dbo.PpcPurchaseOrders(Id),
    LineNumber       INT           NOT NULL,
    RequestLineId    INT           NOT NULL UNIQUE REFERENCES dbo.PpcPurchaseRequestLines(Id),
    ItemCode         NVARCHAR(50)  NOT NULL,
    ItemName         NVARCHAR(200) NULL,
    Uom              NVARCHAR(20)  NULL,
    Quantity         DECIMAL(19,6) NOT NULL CHECK (Quantity > 0),
    SupplierItemCode NVARCHAR(50)  NULL,
    PurchaseUom      NVARCHAR(20)  NULL,
    Price            DECIMAL(19,6) NULL,
    Currency         NVARCHAR(3)   NULL,
    Warehouse        NVARCHAR(20)  NOT NULL,
    RequiredDate     DATE          NOT NULL,
    MrpId            INT           NULL,
    MrpVersionNo     INT           NULL,
    RequirementId    INT           NULL,
    SoDocEntry       INT           NULL,
    SoDocNum         INT           NULL,
    SoLineNum        INT           NULL
);

-- history of requests and orders
IF OBJECT_ID('dbo.PpcPurchaseHistory', 'U') IS NULL
CREATE TABLE dbo.PpcPurchaseHistory (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode NVARCHAR(50)  NOT NULL,
    Entity      NVARCHAR(10)  NOT NULL,       -- request | order
    RecordId    INT           NOT NULL,
    Action      NVARCHAR(40)  NOT NULL,
    Detail      NVARCHAR(500) NULL,
    ChangedBy   NVARCHAR(100) NOT NULL,
    ChangedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME()
);
