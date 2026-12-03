-- Rollback of 029_PpcProductionScheduling.sql. Drops the maintenance windows and their history, and the added columns. Back up first.
IF OBJECT_ID('dbo.PpcMaintenanceHistory', 'U') IS NOT NULL DROP TABLE dbo.PpcMaintenanceHistory;
IF OBJECT_ID('dbo.PpcMaintenanceWindows', 'U') IS NOT NULL DROP TABLE dbo.PpcMaintenanceWindows;
IF COL_LENGTH('dbo.PpcScheduleRevisions', 'Action') IS NOT NULL ALTER TABLE dbo.PpcScheduleRevisions DROP COLUMN Action;
IF COL_LENGTH('dbo.PpcScheduleRevisions', 'FromWorkstationId') IS NOT NULL ALTER TABLE dbo.PpcScheduleRevisions DROP COLUMN FromWorkstationId, JobCardId, FromMinutes, ToMinutes, RevisionNo;
IF COL_LENGTH('dbo.PpcWorkOrderOperations', 'ScheduledMinutes') IS NOT NULL ALTER TABLE dbo.PpcWorkOrderOperations DROP COLUMN ScheduledMinutes;
IF COL_LENGTH('dbo.PpcWorkstations', 'ShiftCount') IS NOT NULL ALTER TABLE dbo.PpcWorkstations DROP COLUMN ShiftCount;
IF COL_LENGTH('dbo.PpcWorkstations', 'MinBatchQty') IS NOT NULL ALTER TABLE dbo.PpcWorkstations DROP COLUMN MinBatchQty, MaxBatchQty;
IF COL_LENGTH('dbo.PpcWorkstations', 'EfficiencyPercent') IS NOT NULL ALTER TABLE dbo.PpcWorkstations DROP COLUMN EfficiencyPercent;
IF COL_LENGTH('dbo.PpcWorkstations', 'Capabilities') IS NOT NULL ALTER TABLE dbo.PpcWorkstations DROP COLUMN Capabilities;
IF COL_LENGTH('dbo.PpcWorkstations', 'MachineCategory') IS NOT NULL ALTER TABLE dbo.PpcWorkstations DROP COLUMN MachineCategory;
IF COL_LENGTH('dbo.PpcWorkstations', 'WorkCenter') IS NOT NULL ALTER TABLE dbo.PpcWorkstations DROP COLUMN WorkCenter;
