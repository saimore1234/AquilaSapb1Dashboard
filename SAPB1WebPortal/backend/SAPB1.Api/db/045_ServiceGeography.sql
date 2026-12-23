-- Portal DB only, after 044. Older customers can supply location details when edited.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.SvcSites','City') IS NULL ALTER TABLE dbo.SvcSites ADD City nvarchar(100) NULL;
IF COL_LENGTH('dbo.SvcSites','Region') IS NULL ALTER TABLE dbo.SvcSites ADD Region nvarchar(100) NULL;
IF COL_LENGTH('dbo.SvcSites','Country') IS NULL ALTER TABLE dbo.SvcSites ADD Country nvarchar(100) NULL;
IF COL_LENGTH('dbo.SvcSites','PostalCode') IS NULL ALTER TABLE dbo.SvcSites ADD PostalCode nvarchar(20) NULL;
COMMIT;
