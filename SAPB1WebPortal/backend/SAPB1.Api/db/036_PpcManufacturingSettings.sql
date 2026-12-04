-- Manufacturing settings per company (ERPNext "Manufacturing Settings"). First setting: whether a work order may be finished while good units of its
-- last operation are still to be received as finished goods. Off by default: the behaviour before 036 (unreceived units are only noted).
-- PORTAL database only: nothing here touches SAP. Additive and safe to re-run. Run after 035, after a backup.
-- Rollback: 036_PpcManufacturingSettings_rollback.sql

IF OBJECT_ID('dbo.PpcManufacturingSettings') IS NULL
    CREATE TABLE dbo.PpcManufacturingSettings (
        CompanyCode                   NVARCHAR(20)  NOT NULL PRIMARY KEY,
        RequireFgReceiptBeforeFinish  BIT           NOT NULL DEFAULT 0,
        Version                       INT           NOT NULL DEFAULT 1,
        UpdatedBy                     NVARCHAR(100) NULL,
        UpdatedAt                     DATETIME2     NULL
    );
