-- ONLY if the notification feature is being removed. PERMANENTLY DELETES rules, templates, queue, history, logs and settings.
-- Not needed to roll back the application: an older application ignores these tables. Back up first.
USE [SAPB1PortalAdmin];
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- tables added by 012 to 014, in case their own rollbacks were not run first
DROP TABLE IF EXISTS dbo.NotificationDetectionLedger;
DROP TABLE IF EXISTS dbo.NotificationDetectorState;
DROP TABLE IF EXISTS dbo.NotificationSendAttempt;
DROP TABLE IF EXISTS dbo.NotificationUserEmail;
DROP TABLE IF EXISTS dbo.NotificationManager;
DROP TABLE IF EXISTS dbo.NotificationAudit;
DROP TABLE IF EXISTS dbo.NotificationLog;
DROP TABLE IF EXISTS dbo.NotificationQueue;
DROP TABLE IF EXISTS dbo.NotificationEventPosition;
DROP TABLE IF EXISTS dbo.NotificationScheduleRun;
DROP TABLE IF EXISTS dbo.NotificationSchedule;
DROP TABLE IF EXISTS dbo.NotificationRuleRecipient;
DROP TABLE IF EXISTS dbo.NotificationRule;
DROP TABLE IF EXISTS dbo.NotificationTemplate;
DROP TABLE IF EXISTS dbo.NotificationSetting;
DELETE rp FROM dbo.RolePermissions rp JOIN dbo.Permissions p ON p.Id = rp.PermissionId WHERE p.Module = 'Notification';
DELETE FROM dbo.Permissions WHERE Module = 'Notification';

COMMIT TRANSACTION;
