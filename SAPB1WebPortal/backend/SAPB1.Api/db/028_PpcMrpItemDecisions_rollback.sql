-- Rollback of 028_PpcMrpItemDecisions.sql. Removes the MRP item decisions, item supplier defaults and the portal purchase requests and orders
-- WITH THEIR DATA. Back up the portal database first. SAP is not affected (nothing was ever written to SAP).

IF OBJECT_ID('dbo.PpcPurchaseHistory', 'U') IS NOT NULL DROP TABLE dbo.PpcPurchaseHistory;
IF OBJECT_ID('dbo.PpcPurchaseOrderLines', 'U') IS NOT NULL DROP TABLE dbo.PpcPurchaseOrderLines;
IF OBJECT_ID('dbo.PpcPurchaseOrders', 'U') IS NOT NULL DROP TABLE dbo.PpcPurchaseOrders;
IF OBJECT_ID('dbo.PpcPurchaseRequestLines', 'U') IS NOT NULL DROP TABLE dbo.PpcPurchaseRequestLines;
IF OBJECT_ID('dbo.PpcPurchaseRequests', 'U') IS NOT NULL DROP TABLE dbo.PpcPurchaseRequests;
IF OBJECT_ID('dbo.PpcPurchaseSettings', 'U') IS NOT NULL DROP TABLE dbo.PpcPurchaseSettings;
IF OBJECT_ID('dbo.PpcItemSuppliers', 'U') IS NOT NULL DROP TABLE dbo.PpcItemSuppliers;
IF OBJECT_ID('dbo.PpcMrpDecisionAudit', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpDecisionAudit;
IF OBJECT_ID('dbo.PpcMrpItemDecisions', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpItemDecisions;
