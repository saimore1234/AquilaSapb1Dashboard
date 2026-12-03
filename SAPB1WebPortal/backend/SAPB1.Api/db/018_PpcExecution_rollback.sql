-- Removes portal work orders, job cards and production reports. ALL of that data is lost: back up first.
DROP TABLE IF EXISTS dbo.PpcProductionReports, dbo.PpcJobCards, dbo.PpcWorkOrderOperations, dbo.PpcWorkOrderMaterials, dbo.PpcWorkOrders;
