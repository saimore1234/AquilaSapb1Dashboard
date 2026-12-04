-- Rollback of 036_PpcManufacturingSettings.sql. Without the table every company behaves as before 036 (finished goods receipt is not required to finish).
IF OBJECT_ID('dbo.PpcManufacturingSettings') IS NOT NULL
    DROP TABLE dbo.PpcManufacturingSettings;
