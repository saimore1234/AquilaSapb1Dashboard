-- Portal database only. The demo host rewrites dbo.* to isolated temporary tables.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.SvcAssets','U') IS NULL
CREATE TABLE dbo.SvcAssets(
 Id int IDENTITY PRIMARY KEY, Company nvarchar(64) NOT NULL, Customer nvarchar(120) NOT NULL,
 Mobile varchar(16) NOT NULL, OrderNo nvarchar(60) NOT NULL, Site nvarchar(100) NOT NULL,
 Code varchar(10) NOT NULL, Address nvarchar(200) NOT NULL, SubLocation nvarchar(120) NOT NULL,
 Serial nvarchar(80) NOT NULL, Item nvarchar(80) NOT NULL, Model nvarchar(100) NOT NULL,
 ItemGroup nvarchar(80), AssetType nvarchar(80), Capacity nvarchar(60), Description nvarchar(300),
 Coverage varchar(10) NOT NULL, Starts date NOT NULL, Ends date NOT NULL,
 CreatedBy nvarchar(128) NOT NULL, CreatedAt datetime2 DEFAULT SYSUTCDATETIME(),
 UNIQUE(Company,Serial), CHECK(Starts<=Ends)
);
IF OBJECT_ID('dbo.SvcVisits','U') IS NULL
CREATE TABLE dbo.SvcVisits(
 Id int IDENTITY PRIMARY KEY, Company nvarchar(64) NOT NULL, Number nvarchar(40) NOT NULL,
 Customer nvarchar(120) NOT NULL, Site nvarchar(100) NOT NULL, Code varchar(10) NOT NULL,
 VisitDate date NOT NULL, Kind varchar(16) NOT NULL, State varchar(24) NOT NULL,
 Reason nvarchar(400), Technician nvarchar(128), TechPhone varchar(16),
 CheckIn datetime2, CheckOut datetime2, ClosedAt datetime2,
 Challenge varchar(512), Issued datetime2, Failures int NOT NULL DEFAULT 0,
 Version int NOT NULL DEFAULT 1, UNIQUE(Company,Number)
);
IF OBJECT_ID('dbo.SvcLines','U') IS NULL
CREATE TABLE dbo.SvcLines(
 Company nvarchar(64) NOT NULL, VisitId int NOT NULL, AssetId int NOT NULL,
 VisitDate date NOT NULL, Frequency varchar(20) NOT NULL, Outcome varchar(16) NOT NULL DEFAULT 'Pending',
 Notes nvarchar(500), FollowUp nvarchar(400), PRIMARY KEY(Company,VisitId,AssetId),
 UNIQUE(Company,AssetId,VisitDate,Frequency)
);
IF OBJECT_ID('dbo.SvcHistory','U') IS NULL
CREATE TABLE dbo.SvcHistory(
 Id bigint IDENTITY PRIMARY KEY, Company nvarchar(64) NOT NULL, VisitId int NOT NULL,
 Event nvarchar(80) NOT NULL, Actor nvarchar(128) NOT NULL, Recorded datetime2 DEFAULT SYSUTCDATETIME(),
 Latitude decimal(9,6), Longitude decimal(9,6), Item nvarchar(100), Quantity int, Details nvarchar(500)
);
IF OBJECT_ID('dbo.SvcMessages','U') IS NULL
CREATE TABLE dbo.SvcMessages(
 Id bigint IDENTITY PRIMARY KEY, Company nvarchar(64) NOT NULL, VisitId int NOT NULL,
 Channel varchar(10) NOT NULL, Recipient varchar(14) NOT NULL, Event varchar(30) NOT NULL,
 CreatedAt datetime2 DEFAULT SYSUTCDATETIME(), Status varchar(24) NOT NULL,
 ProtectedPayload nvarchar(max), Attempts int NOT NULL DEFAULT 0, RetryAt datetime2 DEFAULT SYSUTCDATETIME()
);
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.SvcVisits') AND name='SvcSchedule')
 CREATE INDEX SvcSchedule ON dbo.SvcVisits(Company,VisitDate,Kind);
COMMIT;
-- PORTAL PERMISSIONS
INSERT INTO dbo.Permissions(Module,Action,PermissionKey,Description)
SELECT 'Service',v.Action,'Service.'+v.Action,v.Description FROM (VALUES
 ('View','View maintenance schedules and calls'),('Create','Register installed assets and plan visits'),
 ('Edit','Execute assigned service calls'),('Assign','Assign internal service technicians'))
 v(Action,Description) WHERE NOT EXISTS(SELECT 1 FROM dbo.Permissions WHERE PermissionKey='Service.'+v.Action);
