-- Series Creation: numbering series the PORTAL owns, for records that live only in the portal. PORTAL database only; nothing here touches SAP.
-- SAP documents are numbered by SAP (NNM1 / ONNM) and are only READ by the portal; they have no row here.
-- Additive and safe to re-run. Run after 039, after a backup. Rollback: 040_PortalNumberSeries_rollback.sql (deletes the series and their history).

-- a filtered index needs QUOTED_IDENTIFIER ON; sqlcmd and some tools default to OFF
SET QUOTED_IDENTIFIER ON;

IF OBJECT_ID('dbo.PpcNumberSeries', 'U') IS NULL
CREATE TABLE dbo.PpcNumberSeries (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)  NOT NULL,
    DocType        NVARCHAR(30)  NOT NULL,                 -- a portal-numbered document type from the series catalog, e.g. 'BOM'
    SeriesCode     NVARCHAR(20)  NOT NULL,
    SeriesName     NVARCHAR(100) NOT NULL,
    BranchCode     NVARCHAR(20)  NULL,
    Prefix         NVARCHAR(20)  NOT NULL DEFAULT '',
    Separator      NVARCHAR(3)   NOT NULL DEFAULT '-',
    StartNumber    INT           NOT NULL CHECK (StartNumber >= 0),
    NextNumber     INT           NOT NULL,                 -- the number the next allocation hands out; only ever moves forward
    EndNumber      INT           NULL,                     -- optional ceiling: allocation is refused beyond it
    NumberLength   TINYINT       NOT NULL CHECK (NumberLength BETWEEN 1 AND 12),
    FinancialYear  NVARCHAR(12)  NULL,                     -- label only, e.g. '2026-27'
    IsDefault      BIT           NOT NULL DEFAULT 0,
    IsActive       BIT           NOT NULL DEFAULT 1,
    EffectiveFrom  DATE          NULL,
    EffectiveTo    DATE          NULL,
    Remarks        NVARCHAR(300) NULL,
    CreatedBy      NVARCHAR(100) NOT NULL,
    CreatedAt      DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy      NVARCHAR(100) NULL,
    UpdatedAt      DATETIME2     NULL,
    Version        INT           NOT NULL DEFAULT 1,       -- optimistic concurrency for edits
    UNIQUE (CompanyCode, DocType, SeriesCode)
);

-- at most one default series per company and document type
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PpcNumberSeries_Default' AND object_id = OBJECT_ID('dbo.PpcNumberSeries'))
    CREATE UNIQUE INDEX UX_PpcNumberSeries_Default ON dbo.PpcNumberSeries (CompanyCode, DocType) WHERE IsDefault = 1;

-- every change and every allocation, kept for good: rows are only ever added
IF OBJECT_ID('dbo.PpcNumberSeriesAudit', 'U') IS NULL
CREATE TABLE dbo.PpcNumberSeriesAudit (
    Id          INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode NVARCHAR(50)  NOT NULL,
    SeriesId    INT           NULL,
    DocType     NVARCHAR(30)  NOT NULL,
    Action      NVARCHAR(30)  NOT NULL,                    -- Created, Updated, Activated, Deactivated, DefaultSet, Allocated, AllocationFailed
    Detail      NVARCHAR(500) NULL,
    Succeeded   BIT           NOT NULL DEFAULT 1,
    UserName    NVARCHAR(100) NOT NULL,
    At          DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME()
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcNumberSeriesAudit_Series' AND object_id = OBJECT_ID('dbo.PpcNumberSeriesAudit'))
    CREATE INDEX IX_PpcNumberSeriesAudit_Series ON dbo.PpcNumberSeriesAudit (CompanyCode, SeriesId, Id);
