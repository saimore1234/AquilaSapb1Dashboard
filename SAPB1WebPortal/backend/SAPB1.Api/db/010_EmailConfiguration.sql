-- Email configuration, Stage 1 (portal database SAPB1PortalAdmin). ADDITIVE ONLY: creates two tables and four permissions.
-- NOT applied automatically: run this file once in SSMS against SAPB1PortalAdmin. Safe to re-run.
-- Customer emails are switched off at database level (CK_EmailConfiguration_NoCustomerEmails).
-- ROLLBACK:
--   DROP TABLE dbo.SalespersonEmailMapping; DROP TABLE dbo.EmailConfiguration;
--   DELETE rp FROM dbo.RolePermissions rp JOIN dbo.Permissions p ON p.Id = rp.PermissionId WHERE p.Module = 'EmailConfiguration';
--   DELETE FROM dbo.Permissions WHERE Module = 'EmailConfiguration';

SET NOCOUNT ON;
SET XACT_ABORT ON;

BEGIN TRANSACTION;

IF OBJECT_ID('dbo.EmailConfiguration', 'U') IS NULL
CREATE TABLE dbo.EmailConfiguration (
    CompanyCode           NVARCHAR(50)   NOT NULL PRIMARY KEY,           -- portal company (from the login token)
    SmtpHost              NVARCHAR(255)  NOT NULL,
    SmtpPort              INT            NOT NULL CHECK (SmtpPort BETWEEN 1 AND 65535),
    Encryption            NVARCHAR(10)   NOT NULL CHECK (Encryption IN ('None', 'Ssl', 'StartTls')),
    UseAuthentication     BIT            NOT NULL,
    Username              NVARCHAR(255)  NULL,
    PasswordProtected     NVARCHAR(MAX)  NULL,                           -- ASP.NET Data Protection ciphertext, never plain text
    SenderEmail           NVARCHAR(254)  NOT NULL,
    SenderName            NVARCHAR(150)  NULL,
    DefaultCc             NVARCHAR(2000) NULL,
    DefaultBcc            NVARCHAR(2000) NULL,
    IsEnabled             BIT            NOT NULL DEFAULT 0,
    CustomerEmailsEnabled BIT            NOT NULL DEFAULT 0 CHECK (CustomerEmailsEnabled = 0),
    LastSuccessAtUtc      DATETIME2      NULL,
    LastFailureAtUtc      DATETIME2      NULL,
    LastError             NVARCHAR(500)  NULL,                           -- sanitised summary, never a secret
    CreatedBy             NVARCHAR(200)  NOT NULL,
    CreatedAtUtc          DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy             NVARCHAR(200)  NOT NULL,
    UpdatedAtUtc          DATETIME2      NOT NULL DEFAULT SYSUTCDATETIME()
);

IF OBJECT_ID('dbo.SalespersonEmailMapping', 'U') IS NULL
CREATE TABLE dbo.SalespersonEmailMapping (
    CompanyCode     NVARCHAR(50)  NOT NULL,
    SapSlpCode      INT           NOT NULL,                              -- SAP OSLP.SlpCode
    SalespersonName NVARCHAR(200) NOT NULL,                              -- snapshot for history
    Email           NVARCHAR(254) NOT NULL,
    IsEnabled       BIT           NOT NULL,
    CreatedBy       NVARCHAR(200) NOT NULL,
    CreatedAtUtc    DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    UpdatedBy       NVARCHAR(200) NOT NULL,
    UpdatedAtUtc    DATETIME2     NOT NULL DEFAULT SYSUTCDATETIME(),
    PRIMARY KEY (CompanyCode, SapSlpCode)                                -- one mapping per salesperson per company
);

INSERT INTO dbo.Permissions (Module, Action, PermissionKey, Description)
SELECT v.Module, v.Action, v.Module + '.' + v.Action, v.Description
FROM (VALUES
    ('EmailConfiguration', 'View',           'View email settings and salesperson email mapping'),
    ('EmailConfiguration', 'Edit',           'Change SMTP settings and password, enable or disable email'),
    ('EmailConfiguration', 'SendTest',       'Test the SMTP connection and send a test email'),
    ('EmailConfiguration', 'ManageMappings', 'Change salesperson email addresses')
) AS v (Module, Action, Description)
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions p WHERE p.PermissionKey = v.Module + '.' + v.Action);

INSERT INTO dbo.RolePermissions (RoleId, PermissionId)
SELECT r.Id, p.Id
FROM dbo.Roles r CROSS JOIN dbo.Permissions p
WHERE r.Name = 'Administrator' AND p.Module = 'EmailConfiguration'
  AND NOT EXISTS (SELECT 1 FROM dbo.RolePermissions x WHERE x.RoleId = r.Id AND x.PermissionId = p.Id);

COMMIT TRANSACTION;

-- Check: expected 2 tables and 4 permissions.
SELECT (SELECT COUNT(*) FROM sys.tables WHERE name IN ('EmailConfiguration', 'SalespersonEmailMapping')) AS TablesPresent,
       (SELECT COUNT(*) FROM dbo.Permissions WHERE Module = 'EmailConfiguration') AS PermissionsPresent;
