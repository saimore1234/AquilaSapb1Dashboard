-- Machine recommendations for proposed production (MRP versions and the sales orders they come from).
-- PORTAL database only: nothing here touches SAP. Advisory data: a recommendation reserves no machine capacity and creates no document.
-- Additive and safe to re-run. Run after 031, after a backup. Rollback: 032_PpcMachineRecommendations_rollback.sql

-- one calculation of the recommendations for one MRP version; every calculation is kept for audit and comparison
IF OBJECT_ID('dbo.PpcMachineRecommendations') IS NULL
CREATE TABLE dbo.PpcMachineRecommendations (
    Id               INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode      NVARCHAR(50)   NOT NULL,
    MrpId            INT            NOT NULL,
    VersionNo        INT            NOT NULL,
    SalesOrderEntry  INT            NULL,
    SalesOrderNum    INT            NULL,
    TriggerKind      NVARCHAR(20)   NOT NULL,          -- SalesOrder | Mrp | Recalculate
    Status           NVARCHAR(20)   NOT NULL DEFAULT 'Current',   -- Current | Superseded
    StampsJson       NVARCHAR(MAX)  NOT NULL,          -- what the calculation was based on (demand, BOM and routing, machines and calendars, schedule)
    TotalMakeQty     DECIMAL(19,6)  NOT NULL DEFAULT 0,
    TotalBuyQty      DECIMAL(19,6)  NOT NULL DEFAULT 0,
    MachinesEvaluated INT           NOT NULL DEFAULT 0,
    WeightsJson      NVARCHAR(MAX)  NULL,
    NotesJson        NVARCHAR(MAX)  NULL,              -- lines not recommended (Buy, excluded, subcontract) with the reason
    CalculatedBy     NVARCHAR(100)  NOT NULL,
    CalculatedAt     DATETIME2      NOT NULL DEFAULT SYSDATETIME()   -- local time of the portal, as the schedule
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcMachineRecommendations_Mrp' AND object_id = OBJECT_ID('dbo.PpcMachineRecommendations'))
    CREATE INDEX IX_PpcMachineRecommendations_Mrp ON dbo.PpcMachineRecommendations (CompanyCode, MrpId, VersionNo, Status);

-- one operation of one item to make, with the ranked machines
IF OBJECT_ID('dbo.PpcMachineRecommendationLines') IS NULL
CREATE TABLE dbo.PpcMachineRecommendationLines (
    Id                      INT IDENTITY(1,1) PRIMARY KEY,
    RecommendationId        INT            NOT NULL REFERENCES dbo.PpcMachineRecommendations(Id),
    RequirementId           INT            NULL,
    ItemCode                NVARCHAR(50)   NOT NULL,
    ItemName                NVARCHAR(200)  NULL,
    Level                   INT            NOT NULL DEFAULT 0,
    BomSource               NVARCHAR(10)   NULL,
    BomRef                  NVARCHAR(60)   NULL,
    BomVersion              INT            NULL,
    MakeQty                 DECIMAL(19,6)  NOT NULL,
    RequiredDate            DATE           NULL,
    OperationSeq            INT            NOT NULL,       -- 0 when the item has no operation to recommend for
    OperationId             INT            NULL,
    OperationName           NVARCHAR(200)  NULL,
    RequiredWorkstationId   INT            NULL,
    RequiredWorkstation     NVARCHAR(200)  NULL,
    RecommendedWorkstationId INT           NULL,
    SelectedWorkstationId   INT            NULL,
    SelectionMode           NVARCHAR(12)   NOT NULL DEFAULT 'Recommended',   -- Recommended | Manual
    SelectionReason         NVARCHAR(400)  NULL,
    SelectedBy              NVARCHAR(100)  NULL,
    SelectedAt              DATETIME2      NULL,
    Status                  NVARCHAR(30)   NOT NULL,       -- RecommendationAvailable | ManualSelectionRequired | NoSuitableMachine | CapacityConflict
    MachineStatus           NVARCHAR(20)   NULL,           -- Available | Conflict | Maintenance
    MaterialStatus          NVARCHAR(20)   NULL,           -- Ready | Partial | Shortage | Unknown
    RequiredHours           DECIMAL(19,4)  NULL,
    AvailableHours          DECIMAL(19,4)  NULL,
    PlannedStart            DATETIME2      NULL,
    PlannedEnd              DATETIME2      NULL,
    Score                   DECIMAL(9,2)   NULL,
    DetailJson              NVARCHAR(MAX)  NOT NULL,       -- candidates, excluded machines, calculation steps, warnings, dependencies
    Version                 INT            NOT NULL DEFAULT 1
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UX_PpcMachineRecommendationLines_Op' AND object_id = OBJECT_ID('dbo.PpcMachineRecommendationLines'))
    CREATE UNIQUE INDEX UX_PpcMachineRecommendationLines_Op ON dbo.PpcMachineRecommendationLines (RecommendationId, RequirementId, OperationSeq) WHERE RequirementId IS NOT NULL;

-- the scoring weights of a company (percentages); without a row the defaults below are used
IF OBJECT_ID('dbo.PpcRecommendationSettings') IS NULL
CREATE TABLE dbo.PpcRecommendationSettings (
    CompanyCode        NVARCHAR(50)  NOT NULL PRIMARY KEY,
    CompatibilityWeight DECIMAL(9,2) NOT NULL DEFAULT 30,
    CapacityWeight      DECIMAL(9,2) NOT NULL DEFAULT 25,
    DeliveryWeight      DECIMAL(9,2) NOT NULL DEFAULT 20,
    WorkloadWeight      DECIMAL(9,2) NOT NULL DEFAULT 15,
    CostWeight          DECIMAL(9,2) NOT NULL DEFAULT 10,
    UpdatedBy           NVARCHAR(100) NOT NULL,
    UpdatedAt           DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    Version             INT           NOT NULL DEFAULT 1
);
