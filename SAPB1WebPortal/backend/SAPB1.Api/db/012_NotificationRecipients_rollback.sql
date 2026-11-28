-- ONLY if increment 3 is being removed. PERMANENTLY DELETES portal user email addresses, test and administrator
-- recipient lists and manager status/user links. Manager names and addresses (table from 011) are kept. Back up first.
-- Run before 011_Notifications_rollback.sql if removing both.
USE [SAPB1PortalAdmin];
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DROP TABLE IF EXISTS dbo.NotificationUserEmail;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_NotificationLog_Rule' AND object_id = OBJECT_ID('dbo.NotificationLog'))
    DROP INDEX IX_NotificationLog_Rule ON dbo.NotificationLog;

-- the added columns have unnamed default constraints: find and drop them before the columns
DECLARE @sql nvarchar(max) = N'';
SELECT @sql += N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(d.parent_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(d.parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(d.name) + N';'
FROM sys.default_constraints d
JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
WHERE (d.parent_object_id = OBJECT_ID('dbo.NotificationSetting') AND c.name IN ('AllowTypedExternal', 'AllowTestSend'))
   OR (d.parent_object_id = OBJECT_ID('dbo.NotificationManager') AND c.name = 'IsActive');
EXEC sys.sp_executesql @sql;

IF COL_LENGTH('dbo.NotificationSetting', 'AllowTypedExternal') IS NOT NULL ALTER TABLE dbo.NotificationSetting DROP COLUMN AllowTypedExternal;
IF COL_LENGTH('dbo.NotificationSetting', 'AllowTestSend') IS NOT NULL ALTER TABLE dbo.NotificationSetting DROP COLUMN AllowTestSend;
IF COL_LENGTH('dbo.NotificationSetting', 'TestRecipients') IS NOT NULL ALTER TABLE dbo.NotificationSetting DROP COLUMN TestRecipients;
IF COL_LENGTH('dbo.NotificationSetting', 'AdministratorEmails') IS NOT NULL ALTER TABLE dbo.NotificationSetting DROP COLUMN AdministratorEmails;
IF COL_LENGTH('dbo.NotificationManager', 'IsActive') IS NOT NULL ALTER TABLE dbo.NotificationManager DROP COLUMN IsActive;
IF COL_LENGTH('dbo.NotificationManager', 'ManagerUsername') IS NOT NULL ALTER TABLE dbo.NotificationManager DROP COLUMN ManagerUsername;

COMMIT TRANSACTION;
