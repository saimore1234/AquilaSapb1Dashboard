-- Rollback of 023_PpcCapacityScheduling.sql. Deletes all capacity reservations, schedule revisions, sync history, workstation shifts and capabilities.
-- Take a backup first. SAP is not affected.

IF OBJECT_ID('dbo.PpcMrpSyncRuns', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpSyncRuns;
IF OBJECT_ID('dbo.PpcScheduleRevisions', 'U') IS NOT NULL DROP TABLE dbo.PpcScheduleRevisions;
IF OBJECT_ID('dbo.PpcOperationAllocations', 'U') IS NOT NULL DROP TABLE dbo.PpcOperationAllocations;
IF OBJECT_ID('dbo.PpcWorkstationCapabilities', 'U') IS NOT NULL DROP TABLE dbo.PpcWorkstationCapabilities;
IF OBJECT_ID('dbo.PpcWorkstationShifts', 'U') IS NOT NULL DROP TABLE dbo.PpcWorkstationShifts;
IF COL_LENGTH('dbo.PpcWorkstations', 'ParallelCapacity') IS NOT NULL ALTER TABLE dbo.PpcWorkstations DROP COLUMN ParallelCapacity;
IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'OriginalStart') IS NOT NULL ALTER TABLE dbo.PpcWorkOrderOperations DROP COLUMN OriginalStart, OriginalEnd, ScheduledStart, ScheduledEnd;
