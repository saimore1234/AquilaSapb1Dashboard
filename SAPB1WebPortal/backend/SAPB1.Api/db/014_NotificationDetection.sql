-- Notification detection infrastructure: engine activation, queue expiry, detector state and ledger (portal database SAPB1PortalAdmin).
-- Run AFTER 011, 012 and 013. NOT applied automatically: run by hand in SSMS after a backup. Safe to re-run. No SAP database is touched.
--
-- This script SWITCHES THE ENGINE OFF if it was on. From now on the switch is turned like this (both columns, or SQL refuses it):
--   ON :  UPDATE dbo.NotificationSetting SET EngineEnabled = 1, EngineActivatedAtUtc = SYSUTCDATETIME() WHERE CompanyCode = N'...';
--   OFF:  UPDATE dbo.NotificationSetting SET EngineEnabled = 0, EngineActivatedAtUtc = NULL WHERE CompanyCode = N'...';
-- The activation time marks one "on" period: messages and detector positions from an earlier period are never used again.
-- Remove with 014_NotificationDetection_rollback.sql.

USE [SAPB1PortalAdmin];
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID('dbo.NotificationSendAttempt', 'U') IS NULL
    THROW 50040, N'Run 011, 012 and 013 first. Nothing was changed.', 1;

IF COL_LENGTH('dbo.NotificationSetting', 'EngineActivatedAtUtc') IS NULL
BEGIN
    ALTER TABLE dbo.NotificationSetting ADD EngineActivatedAtUtc DATETIME2 NULL;
    -- dynamic only because the new column cannot be named in the batch that adds it; the text is fixed
    EXEC sys.sp_executesql N'
        INSERT INTO dbo.NotificationAudit (CompanyCode, Username, Action, Entity, EntityId, Detail)
        SELECT CompanyCode, N''migration'', N''EngineOff'', N''Settings'', CompanyCode, N''Switched off by 014. Switch on again with an activation time.''
        FROM dbo.NotificationSetting WHERE EngineEnabled = 1;
        UPDATE dbo.NotificationSetting SET EngineEnabled = 0 WHERE EngineEnabled = 1;
        ALTER TABLE dbo.NotificationSetting ADD CHECK ((EngineEnabled = 0 AND EngineActivatedAtUtc IS NULL) OR (EngineEnabled = 1 AND EngineActivatedAtUtc IS NOT NULL));';
END

-- A message without an expiry (queued before this script) is treated as expired and is never sent.
IF COL_LENGTH('dbo.NotificationQueue', 'ExpiresAtUtc') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD ExpiresAtUtc DATETIME2 NULL;
IF COL_LENGTH('dbo.NotificationQueue', 'EngineActivatedAtUtc') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD EngineActivatedAtUtc DATETIME2 NULL;
IF COL_LENGTH('dbo.NotificationQueue', 'CancelReason') IS NULL
    ALTER TABLE dbo.NotificationQueue ADD CancelReason NVARCHAR(20) NULL;

-- how far each rule's detector has read, and who is working on it
IF OBJECT_ID('dbo.NotificationDetectorState', 'U') IS NULL
    CREATE TABLE dbo.NotificationDetectorState (
        CompanyCode          NVARCHAR(50)   NOT NULL,
        RuleId               INT            NOT NULL REFERENCES dbo.NotificationRule(Id),
        Detector             NVARCHAR(100)  NOT NULL,
        EventId              NVARCHAR(80)   NOT NULL,
        RuleVersion          BIGINT         NULL,     -- the rule as it was when this position was started
        EngineEpoch          VARCHAR(33)    NULL,     -- the engine "on" period it belongs to
        FloorPosition        BIGINT         NULL,     -- nothing at or below this is ever announced
        HighPosition         BIGINT         NULL,     -- everything up to here has been dealt with
        Status               NVARCHAR(12)   NOT NULL DEFAULT 'New'
                             CHECK (Status IN ('New', 'Ok', 'EngineOff', 'Halted', 'Error')),
        Note                 NVARCHAR(300)  NULL,
        LastRunAtUtc         DATETIME2      NULL,
        LastSuccessAtUtc     DATETIME2      NULL,
        NextRunAtUtc         DATETIME2      NULL,
        ConsecutiveFailures  INT            NOT NULL DEFAULT 0,
        QueuedTotal          INT            NOT NULL DEFAULT 0,
        LeaseOwner           NVARCHAR(100)  NULL,
        LeaseUntilUtc        DATETIME2      NULL,
        PRIMARY KEY (CompanyCode, RuleId, Detector)
    );

-- one row per thing already looked at, so that re-reading it never queues or evaluates it again
IF OBJECT_ID('dbo.NotificationDetectionLedger', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.NotificationDetectionLedger (
        Id                 BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        CompanyCode        NVARCHAR(50)   NOT NULL,
        RuleId             INT            NOT NULL REFERENCES dbo.NotificationRule(Id),
        Fingerprint        CHAR(64)       NOT NULL,
        Position           BIGINT         NOT NULL,
        EventReference     NVARCHAR(100)  NOT NULL,
        Outcome            NVARCHAR(20)   NOT NULL,
        QueueId            BIGINT         NULL,
        AtUtc              DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
        UNIQUE (CompanyCode, RuleId, Fingerprint)
    );
    CREATE INDEX IX_NotificationDetectionLedger_Age ON dbo.NotificationDetectionLedger (CompanyCode, AtUtc);
END

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_NotificationQueue_Expiry' AND object_id = OBJECT_ID('dbo.NotificationQueue'))
    CREATE INDEX IX_NotificationQueue_Expiry ON dbo.NotificationQueue (CompanyCode, Status, ExpiresAtUtc);

COMMIT TRANSACTION;
