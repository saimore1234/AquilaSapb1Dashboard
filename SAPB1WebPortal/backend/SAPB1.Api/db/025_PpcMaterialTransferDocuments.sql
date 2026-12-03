-- Material Transfer for Manufacture documents: one document moves several components of a work order to its WIP warehouse at once.
-- Its lines are ordinary rows of PpcMaterialMovements (MovementType 'Transfer') carrying the document's id, so every existing rule and figure
-- (caps, stock, consumption, returns, readiness, costing) keeps working. PORTAL database only; nothing here writes to SAP.
-- Additive and safe to re-run. NOT applied automatically: a database administrator runs it after a backup, after 024.
-- Rollback: 025_PpcMaterialTransferDocuments_rollback.sql

IF OBJECT_ID('dbo.PpcMaterialTransfers', 'U') IS NULL
CREATE TABLE dbo.PpcMaterialTransfers (
    Id             INT IDENTITY(1,1) PRIMARY KEY,
    CompanyCode    NVARCHAR(50)   NOT NULL,
    RequestKey     NVARCHAR(40)   NOT NULL,            -- the same submission sent twice (double click, retry) is stored once
    WorkOrderId    INT            NOT NULL REFERENCES dbo.PpcWorkOrders(Id),
    TransferDate   DATE           NOT NULL,
    ToWarehouse    NVARCHAR(20)   NOT NULL,
    ReferenceNo    NVARCHAR(100)  NULL,
    Remarks        NVARCHAR(500)  NULL,
    ExcessReason   NVARCHAR(400)  NULL,                -- set when a line moves more than its pending requirement (needs approval)
    SkippedJson    NVARCHAR(MAX)  NULL,                -- components left out because their stock was short, as confirmed by the user
    Status         NVARCHAR(10)   NOT NULL CHECK (Status IN ('Posted','Reversed')),
    CreatedBy      NVARCHAR(100)  NOT NULL,
    CreatedAt      DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    ReversedAt     DATETIME2      NULL,
    ReversedBy     NVARCHAR(100)  NULL,
    ReversalReason NVARCHAR(400)  NULL,
    UNIQUE (CompanyCode, RequestKey)
);

IF COL_LENGTH('dbo.PpcMaterialMovements', 'TransferId') IS NULL
    ALTER TABLE dbo.PpcMaterialMovements ADD TransferId INT NULL;
