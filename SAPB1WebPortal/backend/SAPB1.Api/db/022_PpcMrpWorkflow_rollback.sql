-- Rollback of 022_PpcMrpWorkflow.sql. Deletes all MRP documents, versions, requirements, exceptions, notifications, revision requests,
-- sales order events and item planning settings, and the MRP links on plans, work orders and proposal runs. Take a backup first. SAP is not affected.

IF OBJECT_ID('dbo.PpcMrpRevisionRequests', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpRevisionRequests;
IF OBJECT_ID('dbo.PpcMrpNotifications', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpNotifications;
IF OBJECT_ID('dbo.PpcMrpSalesEvents', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpSalesEvents;
IF OBJECT_ID('dbo.PpcMrpExceptions', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpExceptions;
IF OBJECT_ID('dbo.PpcMrpRequirements', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpRequirements;
IF OBJECT_ID('dbo.PpcMrpVersions', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpVersions;
IF OBJECT_ID('dbo.PpcMrpDocs', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpDocs;
IF OBJECT_ID('dbo.PpcItemPlanning', 'U') IS NOT NULL DROP TABLE dbo.PpcItemPlanning;

IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'UQ_PpcPlans_MrpVersion') DROP INDEX UQ_PpcPlans_MrpVersion ON dbo.PpcPlans;
IF COL_LENGTH('dbo.PpcPlans', 'MrpId') IS NOT NULL ALTER TABLE dbo.PpcPlans DROP COLUMN MrpId, MrpVersionNo;
IF COL_LENGTH('dbo.PpcWorkOrders', 'MrpId') IS NOT NULL ALTER TABLE dbo.PpcWorkOrders DROP COLUMN MrpId, MrpVersionNo, ApprovedQty, SalesOrderNum, CustomerCode;
IF COL_LENGTH('dbo.PpcMrpRuns', 'MrpId') IS NOT NULL ALTER TABLE dbo.PpcMrpRuns DROP COLUMN MrpId, MrpVersionNo;
