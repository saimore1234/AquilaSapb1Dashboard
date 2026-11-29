-- ONLY if Phase 5A is being removed. PERMANENTLY DELETES detector positions, the detection ledger and message expiry details.
-- The engine is switched OFF and every waiting message is cancelled first: the older application knows nothing about expiry and
-- would otherwise send them. Rules, templates, history, logs and audit are kept. Back up first.
-- Run before 013_NotificationDelivery_rollback.sql if removing more.
USE [SAPB1PortalAdmin];
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID('dbo.NotificationQueue', 'U') IS NOT NULL
BEGIN
    UPDATE dbo.NotificationQueue SET Status = 'CheckNeeded', LockedBy = NULL, LockedUntilUtc = NULL,
        LastError = N'Delivery outcome unknown: detection tables were rolled back while it was being sent.'
    WHERE Status = 'Processing';
    UPDATE dbo.NotificationQueue SET Status = 'Cancelled', LockedBy = NULL, LockedUntilUtc = NULL,
        LastError = N'Cancelled: detection tables were rolled back.'
    WHERE Status IN ('Pending', 'RetryPending');
END

DROP TABLE IF EXISTS dbo.NotificationDetectionLedger;
DROP TABLE IF EXISTS dbo.NotificationDetectorState;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_NotificationQueue_Expiry' AND object_id = OBJECT_ID('dbo.NotificationQueue'))
    DROP INDEX IX_NotificationQueue_Expiry ON dbo.NotificationQueue;

IF COL_LENGTH('dbo.NotificationSetting', 'EngineActivatedAtUtc') IS NOT NULL
BEGIN
    -- the unnamed check that ties the switch to its activation time
    DECLARE @sql nvarchar(max) = N'';
    SELECT @sql += N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(d.parent_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(d.parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(d.name) + N';'
    FROM sys.check_constraints d
    WHERE d.parent_object_id = OBJECT_ID('dbo.NotificationSetting') AND d.definition LIKE N'%EngineActivatedAtUtc%';
    EXEC sys.sp_executesql @sql;
    UPDATE dbo.NotificationSetting SET EngineEnabled = 0;
    ALTER TABLE dbo.NotificationSetting DROP COLUMN EngineActivatedAtUtc;
END

IF COL_LENGTH('dbo.NotificationQueue', 'ExpiresAtUtc') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN ExpiresAtUtc;
IF COL_LENGTH('dbo.NotificationQueue', 'EngineActivatedAtUtc') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN EngineActivatedAtUtc;
IF COL_LENGTH('dbo.NotificationQueue', 'CancelReason') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN CancelReason;

COMMIT TRANSACTION;
