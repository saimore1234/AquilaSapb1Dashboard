-- Run after 043 in the portal DB. Preserve existing per-unit addresses and service history.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.SvcCustomers','U') IS NULL
CREATE TABLE dbo.SvcCustomers(
 Id int IDENTITY PRIMARY KEY, Company nvarchar(64) NOT NULL, Name nvarchar(120) NOT NULL,
 Category nvarchar(20) NOT NULL DEFAULT 'Company', BillingAddress nvarchar(240), Gstin varchar(15), Pan varchar(10),
 Terms nvarchar(120), Active bit NOT NULL DEFAULT 1, Version int NOT NULL DEFAULT 1,
 ChangedBy nvarchar(128) NOT NULL, ChangedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),
 UNIQUE(Company,Name)
);
IF OBJECT_ID('dbo.SvcSites','U') IS NULL
CREATE TABLE dbo.SvcSites(
 Company nvarchar(64) NOT NULL, CustomerId int NOT NULL, Code varchar(10) NOT NULL, Site nvarchar(100) NOT NULL,
 Address nvarchar(240) NOT NULL, Contact nvarchar(120) NOT NULL, Phone varchar(16) NOT NULL,
 WhatsApp varchar(16) NOT NULL, Email nvarchar(160), PRIMARY KEY(Company,CustomerId,Code),
 UNIQUE(Company,CustomerId,Site)
);
INSERT dbo.SvcCustomers(Company,Name,ChangedBy)
SELECT DISTINCT a.Company,a.Customer,'migration' FROM dbo.SvcAssets a
WHERE NOT EXISTS(SELECT 1 FROM dbo.SvcCustomers c WHERE c.Company=a.Company AND c.Name=a.Customer);
INSERT dbo.SvcSites(Company,CustomerId,Code,Site,Address,Contact,Phone,WhatsApp)
SELECT a.Company,c.Id,a.Code,a.Site,CASE WHEN COUNT(DISTINCT a.Address)=1 THEN MIN(a.Address) ELSE a.Site END,
 c.Name,MIN(a.Mobile),MIN(a.Mobile)
FROM dbo.SvcAssets a JOIN dbo.SvcCustomers c ON c.Company=a.Company AND c.Name=a.Customer
WHERE NOT EXISTS(SELECT 1 FROM dbo.SvcSites s WHERE s.Company=a.Company AND s.CustomerId=c.Id AND s.Code=a.Code)
GROUP BY a.Company,c.Id,a.Code,a.Site,c.Name;
COMMIT;
