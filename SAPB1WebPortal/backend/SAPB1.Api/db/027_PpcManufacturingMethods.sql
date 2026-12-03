-- Manufacturing settings of a work order (ERPNext Work Order: Transfer Material Against, Skip Material Transfer to WIP, Backflush Raw Materials
-- Based On, Produce semi-finished goods at each operation), the semi-finished output of each operation (method C), backflushed consumption
-- linked to its production report, and process loss on the finished goods receipt.
-- PORTAL database only; nothing here writes to SAP. Additive and safe to re-run. Run after 026, after a backup.
-- Existing work orders keep exactly their current behaviour: transfer against the work order, transfer to WIP, manual consumption,
-- finished goods at the work order, no process loss.
-- Rollback: 027_PpcManufacturingMethods_rollback.sql

IF COL_LENGTH('dbo.PpcWorkOrders', 'TransferAgainst') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD TransferAgainst NVARCHAR(10) NOT NULL DEFAULT 'WorkOrder'
        CHECK (TransferAgainst IN ('WorkOrder','JobCard'));
IF COL_LENGTH('dbo.PpcWorkOrders', 'SkipTransfer') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD SkipTransfer BIT NOT NULL DEFAULT 0;
IF COL_LENGTH('dbo.PpcWorkOrders', 'Backflush') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD Backflush NVARCHAR(12) NOT NULL DEFAULT 'Manual'
        CHECK (Backflush IN ('Manual','BOM','Transferred'));
IF COL_LENGTH('dbo.PpcWorkOrders', 'FgPerOperation') IS NULL
    ALTER TABLE dbo.PpcWorkOrders ADD FgPerOperation BIT NOT NULL DEFAULT 0;

-- method C: the semi-finished item an operation hands to the next one (NULL = no intermediate item; the last operation always makes the work order's item)
IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'OutputItemCode') IS NULL
    ALTER TABLE dbo.PpcWorkOrderOperations ADD OutputItemCode NVARCHAR(50) NULL;

-- consumption made automatically by backflush points at the production report that caused it, so reversing the report reverses it
IF COL_LENGTH('dbo.PpcMaterialMovements', 'ReportId') IS NULL
    ALTER TABLE dbo.PpcMaterialMovements ADD ReportId INT NULL;

-- units produced but lost in the process (not good, not rejected, not received)
IF COL_LENGTH('dbo.PpcFinishedGoodsReceipts', 'ProcessLossQty') IS NULL
    ALTER TABLE dbo.PpcFinishedGoodsReceipts ADD ProcessLossQty DECIMAL(19,6) NOT NULL DEFAULT 0
        CHECK (ProcessLossQty >= 0);

-- method C: the semi-finished output of an operation into WIP, and its use by the next operation. Portal records only.
IF OBJECT_ID('dbo.PpcSemiFinishedMoves', 'U') IS NULL
CREATE TABLE dbo.PpcSemiFinishedMoves (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)   NOT NULL,
    WorkOrderId    INT            NOT NULL,
    OperationRowId INT            NOT NULL,
    ReportId       INT            NOT NULL,
    Direction      NVARCHAR(6)    NOT NULL CHECK (Direction IN ('Output','Input')),
    ItemCode       NVARCHAR(50)   NOT NULL,
    Quantity       DECIMAL(19,6)  NOT NULL CHECK (Quantity > 0),
    Warehouse      NVARCHAR(20)   NULL,
    UnitCost       DECIMAL(19,6)  NOT NULL DEFAULT 0,
    Status         NVARCHAR(10)   NOT NULL DEFAULT 'Posted' CHECK (Status IN ('Posted','Reversed')),
    CreatedBy      NVARCHAR(100)  NOT NULL,
    CreatedAt      DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    UNIQUE (ReportId, Direction)
);
