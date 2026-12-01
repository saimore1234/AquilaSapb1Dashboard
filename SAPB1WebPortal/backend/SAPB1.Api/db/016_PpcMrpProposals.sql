-- PPC: saved MRP runs and the purchase / production proposals made from them. PORTAL database only; nothing here touches SAP.
-- Additive and safe to re-run. NOT applied automatically: a database administrator runs it after a backup, after 015_Ppc.sql.
-- Rollback: 016_PpcMrpProposals_rollback.sql

IF OBJECT_ID('dbo.PpcMrpRuns', 'U') IS NULL
CREATE TABLE dbo.PpcMrpRuns (
    Id           INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode  NVARCHAR(50)  NOT NULL,
    RequestKey   NVARCHAR(40)  NOT NULL,      -- the same save sent twice is stored once
    PlanId       INT           NULL,          -- NULL = run from selected sales order lines
    Label        NVARCHAR(200) NOT NULL,
    RulesText    NVARCHAR(500) NOT NULL,
    MaterialLines INT          NOT NULL,
    ShortLines   INT           NOT NULL,
    RunBy        NVARCHAR(100) NOT NULL,
    RunAt        DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UNIQUE (CompanyCode, RequestKey)
);

IF OBJECT_ID('dbo.PpcMrpProposals', 'U') IS NULL
CREATE TABLE dbo.PpcMrpProposals (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    RunId          INT           NOT NULL REFERENCES dbo.PpcMrpRuns(Id),
    CompanyCode    NVARCHAR(50)  NOT NULL,
    Action         NVARCHAR(10)  NOT NULL,    -- Buy | Make | Review
    ItemCode       NVARCHAR(50)  NOT NULL,
    ItemName       NVARCHAR(200) NULL,
    Uom            NVARCHAR(20)  NULL,
    Warehouse      NVARCHAR(20)  NOT NULL,
    RequiredDate   DATE          NOT NULL,
    OrderDate      DATE          NULL,
    NetRequirement DECIMAL(19,6) NOT NULL,    -- as calculated; never changed
    Quantity       DECIMAL(19,6) NOT NULL CHECK (Quantity > 0),
    VendorCode     NVARCHAR(15)  NULL,
    VendorName     NVARCHAR(100) NULL,
    Sources        NVARCHAR(500) NULL,
    UsedIn         NVARCHAR(500) NULL,
    Status         NVARCHAR(12)  NOT NULL,    -- Proposed | Approved | Rejected | Superseded | Handled
    DecisionNote   NVARCHAR(500) NULL,
    ChangedBy      NVARCHAR(100) NOT NULL,
    ChangedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version        INT           NOT NULL DEFAULT 1
);
