-- Production plan as the main PPC entry (ERPNext-style "New Production Plan"): open sales orders -> finished goods (assembly items)
-- -> sub-assembly items -> raw materials for purchase or transfer. Approval hands the plan over as DRAFT portal work orders and DRAFT
-- portal purchase requests. PORTAL database only: nothing here touches SAP. Additive and safe to re-run. Run after 032, after a backup.
-- Rollback: 033_PpcProductionPlanning_rollback.sql

-- the plan's options (consolidate, skip available, warehouses, material request planning flags) as JSON; NULL = a plan made before 033
IF COL_LENGTH('dbo.PpcPlans', 'OptionsJson') IS NULL
    ALTER TABLE dbo.PpcPlans ADD OptionsJson NVARCHAR(MAX) NULL;
IF COL_LENGTH('dbo.PpcPlans', 'GetItemsFrom') IS NULL
    ALTER TABLE dbo.PpcPlans ADD GetItemsFrom NVARCHAR(20) NULL;          -- 'Sales Order' or NULL (manual lines only)

-- plan lines: an assembly item (the finished good, level 0) or a sub-assembly made for it; the BOM each one is made with
IF COL_LENGTH('dbo.PpcPlanLines', 'LineType') IS NULL
    ALTER TABLE dbo.PpcPlanLines ADD LineType NVARCHAR(12) NOT NULL DEFAULT 'Assembly';
IF COL_LENGTH('dbo.PpcPlanLines', 'BomLevel') IS NULL
    ALTER TABLE dbo.PpcPlanLines ADD BomLevel INT NOT NULL DEFAULT 0;
IF COL_LENGTH('dbo.PpcPlanLines', 'ParentItemCode') IS NULL
    ALTER TABLE dbo.PpcPlanLines ADD ParentItemCode NVARCHAR(50) NULL;     -- NULL for an assembly item, or when sub-assemblies are consolidated
IF COL_LENGTH('dbo.PpcPlanLines', 'ManufacturingType') IS NULL
    ALTER TABLE dbo.PpcPlanLines ADD ManufacturingType NVARCHAR(12) NULL;  -- 'In House' or 'Subcontract'
IF COL_LENGTH('dbo.PpcPlanLines', 'BomSource') IS NULL
    ALTER TABLE dbo.PpcPlanLines ADD BomSource NVARCHAR(10) NULL;
IF COL_LENGTH('dbo.PpcPlanLines', 'BomRef') IS NULL
    ALTER TABLE dbo.PpcPlanLines ADD BomRef NVARCHAR(60) NULL;
IF COL_LENGTH('dbo.PpcPlanLines', 'BomVersion') IS NULL
    ALTER TABLE dbo.PpcPlanLines ADD BomVersion INT NULL;
IF COL_LENGTH('dbo.PpcPlanLines', 'Uom') IS NULL
    ALTER TABLE dbo.PpcPlanLines ADD Uom NVARCHAR(20) NULL;

-- raw materials of the plan (the "Material Request Planning" table): what to purchase, or to transfer into the raw materials warehouse
IF OBJECT_ID('dbo.PpcPlanMaterials') IS NULL
CREATE TABLE dbo.PpcPlanMaterials (
    Id                INT IDENTITY(1,1) PRIMARY KEY,
    PlanId            INT            NOT NULL REFERENCES dbo.PpcPlans(Id) ON DELETE CASCADE,
    ItemCode          NVARCHAR(50)   NOT NULL,
    ItemName          NVARCHAR(200)  NULL,
    Uom               NVARCHAR(20)   NULL,
    Warehouse         NVARCHAR(8)    NOT NULL,          -- "For Warehouse"
    MaterialType      NVARCHAR(10)   NOT NULL CHECK (MaterialType IN ('Purchase','Transfer')),
    BomQty            DECIMAL(19,6)  NOT NULL,          -- "Qty As Per BOM"
    AvailableQty      DECIMAL(19,6)  NULL,              -- on hand less committed in the warehouse when calculated; NULL when stock was ignored
    SafetyStock       DECIMAL(19,6)  NOT NULL DEFAULT 0,
    MinOrderQty       DECIMAL(19,6)  NULL,
    PlanQty           DECIMAL(19,6)  NOT NULL CHECK (PlanQty >= 0),   -- "Plan to Request Qty"
    RequiredBy        DATE           NOT NULL,
    SupplierCode      NVARCHAR(15)   NULL,
    SupplierName      NVARCHAR(100)  NULL,
    Calculation       NVARCHAR(500)  NULL,              -- the formula with the real figures
    PurchaseRequestId INT            NULL               -- set by the approval hand-off (Purchase rows only)
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_PpcPlanMaterials_Plan' AND object_id = OBJECT_ID('dbo.PpcPlanMaterials'))
    CREATE INDEX IX_PpcPlanMaterials_Plan ON dbo.PpcPlanMaterials (PlanId);

-- purchase requests made by a production plan's approval (Source = 'Plan'); MRP-made requests keep PlanId NULL
IF COL_LENGTH('dbo.PpcPurchaseRequests', 'PlanId') IS NULL
    ALTER TABLE dbo.PpcPurchaseRequests ADD PlanId INT NULL;
IF COL_LENGTH('dbo.PpcPurchaseRequestLines', 'PlanId') IS NULL
    ALTER TABLE dbo.PpcPurchaseRequestLines ADD PlanId INT NULL;
