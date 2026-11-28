-- Email notification rules and automation (portal database SAPB1PortalAdmin). ADDITIVE ONLY: new tables and permissions.
-- NOT applied automatically: run by hand in SSMS after a backup. Safe to re-run. No SAP database is touched.
-- Nothing can send because this script ran: the engine and external recipients are off by default.
-- Remove with 011_Notifications_rollback.sql.

USE [SAPB1PortalAdmin];
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID('dbo.NotificationSetting', 'U') IS NULL
CREATE TABLE dbo.NotificationSetting (
    CompanyCode           NVARCHAR(50)   NOT NULL PRIMARY KEY,
    EngineEnabled         BIT            NOT NULL DEFAULT 0,
    AllowCustomerEmails   BIT            NOT NULL DEFAULT 0,
    AllowSupplierEmails   BIT            NOT NULL DEFAULT 0,
    ApprovedDomains       NVARCHAR(2000) NULL,
    MaxAttempts           INT            NOT NULL DEFAULT 5 CHECK (MaxAttempts BETWEEN 1 AND 20),
    RetryMinutes          INT            NOT NULL DEFAULT 5 CHECK (RetryMinutes BETWEEN 1 AND 1440),
    BatchSize             INT            NOT NULL DEFAULT 20 CHECK (BatchSize BETWEEN 1 AND 200),
    MaxRecipientsPerRun   INT            NOT NULL DEFAULT 100 CHECK (MaxRecipientsPerRun BETWEEN 1 AND 5000),
    LogRetentionDays      INT            NOT NULL DEFAULT 90 CHECK (LogRetentionDays BETWEEN 7 AND 3650),
    UpdatedBy             NVARCHAR(200)  NOT NULL,
    UpdatedAtUtc          DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME()
);

IF OBJECT_ID('dbo.NotificationTemplate', 'U') IS NULL
CREATE TABLE dbo.NotificationTemplate (
    Id            INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    CompanyCode   NVARCHAR(50)   NOT NULL,
    Name          NVARCHAR(150)  NOT NULL,
    Category      NVARCHAR(50)   NOT NULL,
    EventId       NVARCHAR(80)   NOT NULL,
    Subject       NVARCHAR(300)  NOT NULL,
    BodyHtml      NVARCHAR(MAX)  NOT NULL,
    BodyText      NVARCHAR(MAX)  NULL,
    IsEnabled     BIT            NOT NULL DEFAULT 1,
    CreatedBy     NVARCHAR(200)  NOT NULL,
    CreatedAtUtc  DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy     NVARCHAR(200)  NOT NULL,
    UpdatedAtUtc  DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    UNIQUE (CompanyCode, Name)
);

IF OBJECT_ID('dbo.NotificationRule', 'U') IS NULL
CREATE TABLE dbo.NotificationRule (
    Id             INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    CompanyCode    NVARCHAR(50)   NOT NULL,
    Name           NVARCHAR(150)  NOT NULL,
    Description    NVARCHAR(1000) NULL,
    Category       NVARCHAR(50)   NOT NULL,
    EventId        NVARCHAR(80)   NOT NULL,
    TriggerType    NVARCHAR(20)   NOT NULL CHECK (TriggerType IN ('Event', 'Scheduled', 'Recurring', 'Conditional')),
    Priority       NVARCHAR(10)   NOT NULL DEFAULT 'Normal' CHECK (Priority IN ('Low', 'Normal', 'High')),
    Status         NVARCHAR(10)   NOT NULL DEFAULT 'Draft' CHECK (Status IN ('Draft', 'Active', 'Disabled', 'Error')),
    ConditionsJson NVARCHAR(MAX)  NULL,
    TemplateId     INT            NULL REFERENCES dbo.NotificationTemplate(Id),
    Owner          NVARCHAR(200)  NOT NULL,
    LastError      NVARCHAR(500)  NULL,
    LastRunAtUtc   DATETIME2      NULL,
    CreatedBy      NVARCHAR(200)  NOT NULL,
    CreatedAtUtc   DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy      NVARCHAR(200)  NOT NULL,
    UpdatedAtUtc   DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    IsDeleted      BIT            NOT NULL DEFAULT 0   -- history keeps pointing at deleted rules
);

IF OBJECT_ID('dbo.NotificationRuleRecipient', 'U') IS NULL
CREATE TABLE dbo.NotificationRuleRecipient (
    Id             INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    RuleId         INT            NOT NULL REFERENCES dbo.NotificationRule(Id),
    Kind           NVARCHAR(3)    NOT NULL CHECK (Kind IN ('To', 'Cc', 'Bcc')),
    RecipientType  NVARCHAR(40)   NOT NULL,
    Value          NVARCHAR(254)  NULL,
    ConditionsJson NVARCHAR(MAX)  NULL
);

IF OBJECT_ID('dbo.NotificationSchedule', 'U') IS NULL
CREATE TABLE dbo.NotificationSchedule (
    RuleId          INT            NOT NULL PRIMARY KEY REFERENCES dbo.NotificationRule(Id),
    Frequency       NVARCHAR(10)   NOT NULL CHECK (Frequency IN ('Daily', 'Weekly', 'Monthly', 'Interval')),
    TimeOfDay       TIME(0)        NULL,
    DaysOfWeek      NVARCHAR(60)   NULL,
    DayOfMonth      INT            NULL CHECK (DayOfMonth BETWEEN 1 AND 31),
    IntervalMinutes INT            NULL CHECK (IntervalMinutes BETWEEN 15 AND 10080),
    TimeZoneId      NVARCHAR(60)   NOT NULL DEFAULT 'India Standard Time',
    StartDate       DATE           NOT NULL,
    EndDate         DATE           NULL,
    IsEnabled       BIT            NOT NULL DEFAULT 1,
    NextRunAtUtc    DATETIME2      NULL
);

IF OBJECT_ID('dbo.NotificationScheduleRun', 'U') IS NULL
CREATE TABLE dbo.NotificationScheduleRun (
    Id               BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    RuleId           INT           NOT NULL REFERENCES dbo.NotificationRule(Id),
    OccurrenceAtUtc  DATETIME2     NOT NULL,
    StartedAtUtc     DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    FinishedAtUtc    DATETIME2     NULL,
    Status           NVARCHAR(10)  NOT NULL DEFAULT 'Running' CHECK (Status IN ('Running', 'Done', 'Failed', 'Skipped')),
    Queued           INT           NOT NULL DEFAULT 0,
    Error            NVARCHAR(500) NULL,
    UNIQUE (RuleId, OccurrenceAtUtc)              -- an occurrence can be claimed once
);

IF OBJECT_ID('dbo.NotificationEventPosition', 'U') IS NULL
CREATE TABLE dbo.NotificationEventPosition (
    CompanyCode   NVARCHAR(50)  NOT NULL,
    EventId       NVARCHAR(80)  NOT NULL,
    Position      NVARCHAR(100) NOT NULL,
    UpdatedAtUtc  DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    PRIMARY KEY (CompanyCode, EventId)
);

IF OBJECT_ID('dbo.NotificationQueue', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.NotificationQueue (
        Id               BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        CompanyCode      NVARCHAR(50)   NOT NULL,
        RuleId           INT            NULL REFERENCES dbo.NotificationRule(Id),
        EventId          NVARCHAR(80)   NOT NULL,
        EventReference   NVARCHAR(100)  NOT NULL,
        DocumentNumber   NVARCHAR(50)   NULL,
        ToAddresses      NVARCHAR(2000) NOT NULL,
        CcAddresses      NVARCHAR(2000) NULL,
        BccAddresses     NVARCHAR(2000) NULL,
        Subject          NVARCHAR(300)  NOT NULL,
        BodyHtml         NVARCHAR(MAX)  NOT NULL,
        BodyText         NVARCHAR(MAX)  NULL,
        Status           NVARCHAR(12)   NOT NULL DEFAULT 'Pending'
                         CHECK (Status IN ('Pending', 'Processing', 'Sent', 'Failed', 'RetryPending', 'Cancelled', 'CheckNeeded')),
        Attempts         INT            NOT NULL DEFAULT 0,
        IdempotencyKey   CHAR(64)       NOT NULL UNIQUE,   -- the same message can never be queued twice
        CreatedAtUtc     DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
        ScheduledAtUtc   DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
        SentAtUtc        DATETIME2      NULL,
        LockedBy         NVARCHAR(100)  NULL,
        LockedUntilUtc   DATETIME2      NULL,
        LastError        NVARCHAR(500)  NULL
    );
    CREATE INDEX IX_NotificationQueue_Due ON dbo.NotificationQueue (Status, ScheduledAtUtc);
    CREATE INDEX IX_NotificationQueue_History ON dbo.NotificationQueue (CompanyCode, CreatedAtUtc);
END

IF OBJECT_ID('dbo.NotificationLog', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.NotificationLog (
        Id          BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        CompanyCode NVARCHAR(50)   NOT NULL,
        AtUtc       DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
        Level       NVARCHAR(8)    NOT NULL CHECK (Level IN ('Info', 'Warning', 'Error')),
        Stage       NVARCHAR(30)   NOT NULL,
        RuleId      INT            NULL,
        QueueId     BIGINT         NULL,
        Message     NVARCHAR(1000) NOT NULL
    );
    CREATE INDEX IX_NotificationLog_At ON dbo.NotificationLog (CompanyCode, AtUtc);
END

IF OBJECT_ID('dbo.NotificationAudit', 'U') IS NULL
CREATE TABLE dbo.NotificationAudit (
    Id          BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    CompanyCode NVARCHAR(50)   NOT NULL,
    AtUtc       DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    Username    NVARCHAR(200)  NOT NULL,
    Action      NVARCHAR(40)   NOT NULL,
    Entity      NVARCHAR(30)   NOT NULL,
    EntityId    NVARCHAR(40)   NOT NULL,
    Detail      NVARCHAR(MAX)  NULL
);

IF OBJECT_ID('dbo.NotificationManager', 'U') IS NULL
CREATE TABLE dbo.NotificationManager (
    CompanyCode   NVARCHAR(50)  NOT NULL,
    SapSlpCode    INT           NOT NULL,
    ManagerName   NVARCHAR(200) NOT NULL,
    ManagerEmail  NVARCHAR(254) NOT NULL,
    UpdatedBy     NVARCHAR(200) NOT NULL,
    UpdatedAtUtc  DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    PRIMARY KEY (CompanyCode, SapSlpCode)
);

INSERT INTO dbo.Permissions (Module, Action, PermissionKey, Description)
SELECT 'Notification', v.Action, 'Notification.' + v.Action, v.Description
FROM (VALUES
    ('View', 'See notification rules, templates and the dashboard'),
    ('Create', 'Create rules and templates'),
    ('Edit', 'Change rules and templates'),
    ('Activate', 'Activate and disable rules'),
    ('Delete', 'Delete rules and templates'),
    ('Test', 'Preview rules and send test emails'),
    ('QueueView', 'See queued notifications'),
    ('QueueRetry', 'Retry or cancel queued notifications'),
    ('HistoryView', 'See sent and failed notifications and their content'),
    ('LogsView', 'See notification logs'),
    ('SettingsManage', 'Change notification settings and the manager mapping'),
    ('ExternalEnable', 'Allow emails to customers or suppliers')
) AS v (Action, Description)
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions p WHERE p.PermissionKey = 'Notification.' + v.Action);

INSERT INTO dbo.RolePermissions (RoleId, PermissionId)
SELECT r.Id, p.Id
FROM dbo.Roles r CROSS JOIN dbo.Permissions p
WHERE r.Name = 'Administrator' AND p.Module = 'Notification'
  AND NOT EXISTS (SELECT 1 FROM dbo.RolePermissions x WHERE x.RoleId = r.Id AND x.PermissionId = p.Id);

COMMIT TRANSACTION;
