-- Work order closure and reconciliation (Manufacturing phase 3, P1).
--   * Closure controls on the company's manufacturing settings (variance tolerances, approvals, reopening).
--   * Closure and reopening requests with their approval decisions (PpcWorkOrderClosureRequests).
--   * One closure record per closing of a work order, with its frozen reconciliation snapshot (PpcWorkOrderClosures).
-- PORTAL database only: nothing here touches SAP. Additive and safe to re-run. Run after 036, after a backup.
-- Rollback: 037_PpcWorkOrderClosure_rollback.sql

-- ---------------------------------------------------------------- closure controls (defaults: strict)
IF COL_LENGTH('dbo.PpcManufacturingSettings', 'RequireZeroWipBeforeClose') IS NULL
    ALTER TABLE dbo.PpcManufacturingSettings ADD RequireZeroWipBeforeClose BIT NOT NULL DEFAULT 1;
IF COL_LENGTH('dbo.PpcManufacturingSettings', 'AllowProductionVariance') IS NULL
    ALTER TABLE dbo.PpcManufacturingSettings ADD AllowProductionVariance BIT NOT NULL DEFAULT 0;
IF COL_LENGTH('dbo.PpcManufacturingSettings', 'ProductionVarianceTolerancePct') IS NULL
    ALTER TABLE dbo.PpcManufacturingSettings ADD ProductionVarianceTolerancePct DECIMAL(9,4) NOT NULL DEFAULT 0 CHECK (ProductionVarianceTolerancePct >= 0 AND ProductionVarianceTolerancePct <= 100);
IF COL_LENGTH('dbo.PpcManufacturingSettings', 'AllowMaterialVariance') IS NULL
    ALTER TABLE dbo.PpcManufacturingSettings ADD AllowMaterialVariance BIT NOT NULL DEFAULT 0;
IF COL_LENGTH('dbo.PpcManufacturingSettings', 'MaterialVarianceTolerancePct') IS NULL
    ALTER TABLE dbo.PpcManufacturingSettings ADD MaterialVarianceTolerancePct DECIMAL(9,4) NOT NULL DEFAULT 0 CHECK (MaterialVarianceTolerancePct >= 0 AND MaterialVarianceTolerancePct <= 100);
IF COL_LENGTH('dbo.PpcManufacturingSettings', 'ApproveProductionVariance') IS NULL
    ALTER TABLE dbo.PpcManufacturingSettings ADD ApproveProductionVariance BIT NOT NULL DEFAULT 1;
IF COL_LENGTH('dbo.PpcManufacturingSettings', 'ApproveMaterialVariance') IS NULL
    ALTER TABLE dbo.PpcManufacturingSettings ADD ApproveMaterialVariance BIT NOT NULL DEFAULT 1;
IF COL_LENGTH('dbo.PpcManufacturingSettings', 'ApproveCostVariance') IS NULL
    ALTER TABLE dbo.PpcManufacturingSettings ADD ApproveCostVariance BIT NOT NULL DEFAULT 1;
IF COL_LENGTH('dbo.PpcManufacturingSettings', 'CostVarianceTolerancePct') IS NULL
    ALTER TABLE dbo.PpcManufacturingSettings ADD CostVarianceTolerancePct DECIMAL(9,4) NOT NULL DEFAULT 0 CHECK (CostVarianceTolerancePct >= 0 AND CostVarianceTolerancePct <= 100);
IF COL_LENGTH('dbo.PpcManufacturingSettings', 'AllowReopen') IS NULL
    ALTER TABLE dbo.PpcManufacturingSettings ADD AllowReopen BIT NOT NULL DEFAULT 1;
IF COL_LENGTH('dbo.PpcManufacturingSettings', 'ApproveReopen') IS NULL
    ALTER TABLE dbo.PpcManufacturingSettings ADD ApproveReopen BIT NOT NULL DEFAULT 1;

-- ---------------------------------------------------------------- closure and reopening requests (the approval documents)
IF OBJECT_ID('dbo.PpcWorkOrderClosureRequests') IS NULL
BEGIN
    CREATE TABLE dbo.PpcWorkOrderClosureRequests (
        Id                     INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        CompanyCode            NVARCHAR(20)   NOT NULL,
        WorkOrderId            INT            NOT NULL REFERENCES dbo.PpcWorkOrders (Id),
        Kind                   NVARCHAR(10)   NOT NULL CHECK (Kind IN ('Close','Reopen')),
        RequestKey             NVARCHAR(40)   NOT NULL,
        Status                 NVARCHAR(20)   NOT NULL CHECK (Status IN ('PendingApproval','Approved','Rejected','Cancelled','Stale','Closed','Reopened')),
        -- the exact reconciliation the request was made for (SHA-256 of the calculation); a later change makes the request stale
        Fingerprint            NVARCHAR(64)   NULL,
        ClosureId              INT            NULL,      -- Reopen: the closure that is to be reopened
        ProductionVariancePct  DECIMAL(19,4)  NULL,
        MaterialVariancePct    DECIMAL(19,4)  NULL,
        CostVariancePct        DECIMAL(19,4)  NULL,      -- NULL = the cost could not be calculated completely
        WipQty                 DECIMAL(19,6)  NOT NULL DEFAULT 0,
        ApprovalReasons        NVARCHAR(MAX)  NULL,
        Explanation            NVARCHAR(2000) NOT NULL,
        SummaryJson            NVARCHAR(MAX)  NULL,
        RequestedBy            NVARCHAR(100)  NOT NULL,
        RequestedAt            DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
        DecidedBy              NVARCHAR(100)  NULL,
        DecidedAt              DATETIME2      NULL,
        DecisionComment        NVARCHAR(1000) NULL,
        Version                INT            NOT NULL DEFAULT 1,
        UpdatedBy              NVARCHAR(100)  NULL,
        UpdatedAt              DATETIME2      NULL
    );
    EXEC (N'CREATE UNIQUE INDEX UX_PpcWorkOrderClosureRequests_Key ON dbo.PpcWorkOrderClosureRequests (CompanyCode, RequestKey)');
    -- at most one open (pending or approved, not yet used) request of each kind per work order
    EXEC (N'CREATE UNIQUE INDEX UX_PpcWorkOrderClosureRequests_Open ON dbo.PpcWorkOrderClosureRequests (CompanyCode, WorkOrderId, Kind) WHERE Status IN (''PendingApproval'',''Approved'')');
    EXEC (N'CREATE INDEX IX_PpcWorkOrderClosureRequests_Status ON dbo.PpcWorkOrderClosureRequests (CompanyCode, Status, WorkOrderId)');
END

-- ---------------------------------------------------------------- closures (one per closing; earlier versions are kept after a reopening)
IF OBJECT_ID('dbo.PpcWorkOrderClosures') IS NULL
BEGIN
    CREATE TABLE dbo.PpcWorkOrderClosures (
        Id                     INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        CompanyCode            NVARCHAR(20)   NOT NULL,
        WorkOrderId            INT            NOT NULL REFERENCES dbo.PpcWorkOrders (Id),
        ClosureNo              INT            NOT NULL CHECK (ClosureNo >= 1),
        Status                 NVARCHAR(10)   NOT NULL CHECK (Status IN ('Active','Reopened')),
        RequestKey             NVARCHAR(40)   NOT NULL,
        CloseRequestId         INT            NULL REFERENCES dbo.PpcWorkOrderClosureRequests (Id),
        ReopenedFromRequestId  INT            NULL REFERENCES dbo.PpcWorkOrderClosureRequests (Id),  -- the reopening that preceded this closure
        Readiness              NVARCHAR(30)   NOT NULL CHECK (Readiness IN ('Ready','ApprovedWithVariance')),
        CalculationVersion     NVARCHAR(20)   NOT NULL,
        Fingerprint            NVARCHAR(64)   NOT NULL,
        ProductionVariancePct  DECIMAL(19,4)  NULL,
        MaterialVariancePct    DECIMAL(19,4)  NULL,
        CostVariancePct        DECIMAL(19,4)  NULL,
        Remarks                NVARCHAR(2000) NULL,
        SnapshotJson           NVARCHAR(MAX)  NOT NULL,
        SnapshotHash           NVARCHAR(64)   NOT NULL,  -- SHA-256 of SnapshotJson: a snapshot changed outside the application is reported, never trusted
        ClosedBy               NVARCHAR(100)  NOT NULL,
        ClosedAt               DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
        ReopenRequestId        INT            NULL REFERENCES dbo.PpcWorkOrderClosureRequests (Id),
        ReopenedBy             NVARCHAR(100)  NULL,
        ReopenedAt             DATETIME2      NULL,
        ReopenReason           NVARCHAR(1000) NULL
    );
    EXEC (N'CREATE UNIQUE INDEX UX_PpcWorkOrderClosures_No ON dbo.PpcWorkOrderClosures (CompanyCode, WorkOrderId, ClosureNo)');
    EXEC (N'CREATE UNIQUE INDEX UX_PpcWorkOrderClosures_Active ON dbo.PpcWorkOrderClosures (CompanyCode, WorkOrderId) WHERE Status = ''Active''');
    EXEC (N'CREATE UNIQUE INDEX UX_PpcWorkOrderClosures_Key ON dbo.PpcWorkOrderClosures (CompanyCode, RequestKey)');
END
