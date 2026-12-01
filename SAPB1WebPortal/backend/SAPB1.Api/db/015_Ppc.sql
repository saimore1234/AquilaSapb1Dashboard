-- Production planning (PPC): production plans, their lines and their history. PORTAL database only; nothing here touches SAP.
-- Additive and safe to re-run. NOT applied automatically: a database administrator runs it after a backup.
-- Rollback: 015_Ppc_rollback.sql

IF OBJECT_ID('dbo.PpcPlans', 'U') IS NULL
CREATE TABLE dbo.PpcPlans (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode NVARCHAR(50)  NOT NULL,
    Name        NVARCHAR(100) NOT NULL,
    PlanDate    DATE          NOT NULL,
    PeriodFrom  DATE          NOT NULL,
    PeriodTo    DATE          NOT NULL,
    Warehouse   NVARCHAR(8)   NULL,
    Priority    NVARCHAR(10)  NOT NULL,
    Status      NVARCHAR(20)  NOT NULL,
    Remarks     NVARCHAR(1000) NULL,
    CreatedBy   NVARCHAR(100) NOT NULL,
    CreatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy   NVARCHAR(100) NOT NULL,
    UpdatedAt   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version     INT           NOT NULL DEFAULT 1
);

IF OBJECT_ID('dbo.PpcPlanLines', 'U') IS NULL
CREATE TABLE dbo.PpcPlanLines (
    Id           INT IDENTITY(1,1) PRIMARY KEY,
    PlanId       INT           NOT NULL REFERENCES dbo.PpcPlans(Id) ON DELETE CASCADE,
    SoDocEntry   INT           NULL,      -- both NULL = manual demand
    SoDocNum     INT           NULL,
    SoLineNum    INT           NULL,
    CustomerCode NVARCHAR(15)  NULL,
    CustomerName NVARCHAR(100) NULL,
    ItemCode     NVARCHAR(50)  NOT NULL,
    ItemName     NVARCHAR(200) NULL,
    Warehouse    NVARCHAR(8)   NOT NULL,
    Quantity     DECIMAL(19,6) NOT NULL CHECK (Quantity > 0),
    RequiredDate DATE          NOT NULL,
    PlannedStart DATE          NOT NULL,
    PlannedEnd   DATE          NOT NULL,
    LeadTimeDays INT           NOT NULL DEFAULT 0
);

IF OBJECT_ID('dbo.PpcPlanHistory', 'U') IS NULL
CREATE TABLE dbo.PpcPlanHistory (
    Id         INT IDENTITY(1,1) PRIMARY KEY,
    PlanId     INT           NOT NULL REFERENCES dbo.PpcPlans(Id) ON DELETE CASCADE,
    Action     NVARCHAR(40)  NOT NULL,
    Detail     NVARCHAR(500) NULL,
    ChangedBy  NVARCHAR(100) NOT NULL,
    ChangedAt  DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME()
);
