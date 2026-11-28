-- ONLY if increment 4 is being removed. PERMANENTLY DELETES the send ledger, manual resolution notes and delivery details.
-- Queue rows, rules, templates and logs are kept. Back up first.
-- Run before 012_NotificationRecipients_rollback.sql and 011_Notifications_rollback.sql if removing everything.
USE [SAPB1PortalAdmin];
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- A message being sent right now must not look "never started" if 013 is applied again later: hold it for a person.
IF OBJECT_ID('dbo.NotificationQueue', 'U') IS NOT NULL
    UPDATE dbo.NotificationQueue SET Status = 'CheckNeeded', LockedBy = NULL, LockedUntilUtc = NULL,
        LastError = N'Delivery outcome unknown: delivery tables were rolled back while it was being sent.'
    WHERE Status = 'Processing';

DROP TABLE IF EXISTS dbo.NotificationSendAttempt;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_NotificationQueue_Claim' AND object_id = OBJECT_ID('dbo.NotificationQueue'))
    DROP INDEX IX_NotificationQueue_Claim ON dbo.NotificationQueue;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_NotificationLog_Queue' AND object_id = OBJECT_ID('dbo.NotificationLog'))
    DROP INDEX IX_NotificationLog_Queue ON dbo.NotificationLog;

-- unnamed default and check constraints on the added columns: find and drop them before the columns
DECLARE @sql nvarchar(max) = N'';
SELECT @sql += N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(d.parent_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(d.parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(d.name) + N';'
FROM sys.default_constraints d
JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
WHERE d.parent_object_id = OBJECT_ID('dbo.NotificationSetting') AND c.name = 'HourlyLimit';
SELECT @sql += N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(d.parent_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(d.parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(d.name) + N';'
FROM sys.check_constraints d
JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
WHERE d.parent_object_id = OBJECT_ID('dbo.NotificationSetting') AND c.name = 'HourlyLimit';
EXEC sys.sp_executesql @sql;

IF COL_LENGTH('dbo.NotificationSetting', 'HourlyLimit') IS NOT NULL ALTER TABLE dbo.NotificationSetting DROP COLUMN HourlyLimit;
IF COL_LENGTH('dbo.NotificationSetting', 'PausedUntilUtc') IS NOT NULL ALTER TABLE dbo.NotificationSetting DROP COLUMN PausedUntilUtc;
IF COL_LENGTH('dbo.NotificationSetting', 'PauseReason') IS NOT NULL ALTER TABLE dbo.NotificationSetting DROP COLUMN PauseReason;

IF COL_LENGTH('dbo.NotificationQueue', 'SalespersonCode') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN SalespersonCode;
IF COL_LENGTH('dbo.NotificationQueue', 'ContextJson') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN ContextJson;
IF COL_LENGTH('dbo.NotificationQueue', 'RecipientDetailJson') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN RecipientDetailJson;
IF COL_LENGTH('dbo.NotificationQueue', 'RecipientSetHash') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN RecipientSetHash;
IF COL_LENGTH('dbo.NotificationQueue', 'MessageId') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN MessageId;
IF COL_LENGTH('dbo.NotificationQueue', 'SendStartedAtUtc') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN SendStartedAtUtc;
IF COL_LENGTH('dbo.NotificationQueue', 'FinishedAtUtc') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN FinishedAtUtc;
IF COL_LENGTH('dbo.NotificationQueue', 'BodyPurgedAtUtc') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN BodyPurgedAtUtc;
IF COL_LENGTH('dbo.NotificationQueue', 'ResolvedBy') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN ResolvedBy;
IF COL_LENGTH('dbo.NotificationQueue', 'ResolvedAtUtc') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN ResolvedAtUtc;
IF COL_LENGTH('dbo.NotificationQueue', 'ResolutionNote') IS NOT NULL ALTER TABLE dbo.NotificationQueue DROP COLUMN ResolutionNote;

COMMIT TRANSACTION;
