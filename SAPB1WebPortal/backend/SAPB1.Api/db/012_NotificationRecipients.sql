-- Notification recipients and safeguards (portal database SAPB1PortalAdmin). Run AFTER 011. ADDITIVE ONLY.
-- NOT applied automatically: run by hand in SSMS after a backup. Safe to re-run. No SAP database is touched.
-- Every new switch is OFF: customer, supplier and typed external recipients and test sending stay disabled.
-- Remove with 012_NotificationRecipients_rollback.sql.

USE [SAPB1PortalAdmin];
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID('dbo.NotificationSetting', 'U') IS NULL
    THROW 50020, N'Run 011_Notifications.sql first. Nothing was changed.', 1;

IF COL_LENGTH('dbo.NotificationSetting', 'AllowTypedExternal') IS NULL
    ALTER TABLE dbo.NotificationSetting ADD AllowTypedExternal BIT NOT NULL DEFAULT 0;
IF COL_LENGTH('dbo.NotificationSetting', 'AllowTestSend') IS NULL
    ALTER TABLE dbo.NotificationSetting ADD AllowTestSend BIT NOT NULL DEFAULT 0;
IF COL_LENGTH('dbo.NotificationSetting', 'TestRecipients') IS NULL
    ALTER TABLE dbo.NotificationSetting ADD TestRecipients NVARCHAR(2000) NULL;
IF COL_LENGTH('dbo.NotificationSetting', 'AdministratorEmails') IS NULL
    ALTER TABLE dbo.NotificationSetting ADD AdministratorEmails NVARCHAR(2000) NULL;

IF COL_LENGTH('dbo.NotificationManager', 'IsActive') IS NULL
    ALTER TABLE dbo.NotificationManager ADD IsActive BIT NOT NULL DEFAULT 1;
IF COL_LENGTH('dbo.NotificationManager', 'ManagerUsername') IS NULL
    ALTER TABLE dbo.NotificationManager ADD ManagerUsername NVARCHAR(100) NULL;

-- The portal's user table has no email address; notifications to users and roles need one, kept here.
IF OBJECT_ID('dbo.NotificationUserEmail', 'U') IS NULL
CREATE TABLE dbo.NotificationUserEmail (
    CompanyCode   NVARCHAR(50)  NOT NULL,
    Username      NVARCHAR(100) NOT NULL,
    Email         NVARCHAR(254) NOT NULL,
    UpdatedBy     NVARCHAR(200) NOT NULL,
    UpdatedAtUtc  DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    PRIMARY KEY (CompanyCode, Username)
);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_NotificationLog_Rule' AND object_id = OBJECT_ID('dbo.NotificationLog'))
    CREATE INDEX IX_NotificationLog_Rule ON dbo.NotificationLog (CompanyCode, RuleId, AtUtc);

COMMIT TRANSACTION;
