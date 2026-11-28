-- Notification delivery: queue details, send ledger, rate limit and queue pause (portal database SAPB1PortalAdmin).
-- Run AFTER 011 and 012. ADDITIVE ONLY. NOT applied automatically: run by hand in SSMS after a backup. Safe to re-run.
-- No SAP database is touched. Nothing can send because this script ran: the engine switch stays off and is not changed here.
-- Remove with 013_NotificationDelivery_rollback.sql.

USE [SAPB1PortalAdmin];
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID('dbo.NotificationUserEmail', 'U') IS NULL
    THROW 50030, N'Run 011_Notifications.sql and 012_NotificationRecipients.sql first. Nothing was changed.', 1;

IF COL_LENGTH('dbo.NotificationQueue', 'SalespersonCode') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD SalespersonCode INT NULL;
-- what is needed to check the recipients again just before sending; removed with the body
IF COL_LENGTH('dbo.NotificationQueue', 'ContextJson') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD ContextJson NVARCHAR(MAX) NULL;
IF COL_LENGTH('dbo.NotificationQueue', 'RecipientDetailJson') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD RecipientDetailJson NVARCHAR(MAX) NULL;
IF COL_LENGTH('dbo.NotificationQueue', 'RecipientSetHash') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD RecipientSetHash CHAR(64) NULL;
IF COL_LENGTH('dbo.NotificationQueue', 'MessageId') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD MessageId NVARCHAR(200) NULL;
-- set just before the mail server is contacted: an interrupted message with this set is never resent automatically
IF COL_LENGTH('dbo.NotificationQueue', 'SendStartedAtUtc') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD SendStartedAtUtc DATETIME2 NULL;
IF COL_LENGTH('dbo.NotificationQueue', 'FinishedAtUtc') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD FinishedAtUtc DATETIME2 NULL;
IF COL_LENGTH('dbo.NotificationQueue', 'BodyPurgedAtUtc') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD BodyPurgedAtUtc DATETIME2 NULL;
IF COL_LENGTH('dbo.NotificationQueue', 'ResolvedBy') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD ResolvedBy NVARCHAR(200) NULL;
IF COL_LENGTH('dbo.NotificationQueue', 'ResolvedAtUtc') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD ResolvedAtUtc DATETIME2 NULL;
IF COL_LENGTH('dbo.NotificationQueue', 'ResolutionNote') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD ResolutionNote NVARCHAR(500) NULL;

-- the hourly limit can be lowered, never raised above 100: the database refuses it as well as the application
IF COL_LENGTH('dbo.NotificationSetting', 'HourlyLimit') IS NULL
    ALTER TABLE dbo.NotificationSetting ADD HourlyLimit INT NOT NULL DEFAULT 100 CHECK (HourlyLimit BETWEEN 1 AND 100);
IF COL_LENGTH('dbo.NotificationSetting', 'PausedUntilUtc') IS NULL
    ALTER TABLE dbo.NotificationSetting ADD PausedUntilUtc DATETIME2 NULL;
IF COL_LENGTH('dbo.NotificationSetting', 'PauseReason') IS NULL
    ALTER TABLE dbo.NotificationSetting ADD PauseReason NVARCHAR(500) NULL;

-- one row per attempt to hand a message to the mail server (queued or test): the delivery history and the rate limit
IF OBJECT_ID('dbo.NotificationSendAttempt', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.NotificationSendAttempt (
        Id             BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        CompanyCode    NVARCHAR(50)  NOT NULL,
        QueueId        BIGINT        NULL,          -- null for a test message
        WorkerId       NVARCHAR(100) NOT NULL,
        StartedAtUtc   DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
        FinishedAtUtc  DATETIME2     NULL,
        ToAddresses    NVARCHAR(2000) NULL,         -- who this attempt was actually addressed to
        CcAddresses    NVARCHAR(2000) NULL,
        BccAddresses   NVARCHAR(2000) NULL,
        Outcome        NVARCHAR(20)  NULL,
        Detail         NVARCHAR(500) NULL
    );
    CREATE INDEX IX_NotificationSendAttempt_Rate ON dbo.NotificationSendAttempt (StartedAtUtc, CompanyCode);
    CREATE INDEX IX_NotificationSendAttempt_Queue ON dbo.NotificationSendAttempt (QueueId);
END

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_NotificationQueue_Claim' AND object_id = OBJECT_ID('dbo.NotificationQueue'))
    CREATE INDEX IX_NotificationQueue_Claim ON dbo.NotificationQueue (CompanyCode, Status, ScheduledAtUtc);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_NotificationLog_Queue' AND object_id = OBJECT_ID('dbo.NotificationLog'))
    CREATE INDEX IX_NotificationLog_Queue ON dbo.NotificationLog (QueueId);

COMMIT TRANSACTION;
