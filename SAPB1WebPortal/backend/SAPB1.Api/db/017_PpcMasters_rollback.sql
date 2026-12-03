-- Removes the production masters (portal database only). ALL master data and its audit history is lost: back up first.
DROP TABLE IF EXISTS dbo.PpcRoutingOperations, dbo.PpcRoutings, dbo.PpcCalendarExceptions, dbo.PpcWorkingWeek, dbo.PpcOperators,
                     dbo.PpcOperations, dbo.PpcWorkstations, dbo.PpcShifts, dbo.PpcDepartments, dbo.PpcMasterAudit;
