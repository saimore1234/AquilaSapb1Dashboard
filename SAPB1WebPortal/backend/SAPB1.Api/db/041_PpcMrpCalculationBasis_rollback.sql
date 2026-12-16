-- Rolls back 041: removes the calculation basis columns (the recorded basis is lost; nothing else changes).
IF COL_LENGTH('dbo.PpcMrpVersions', 'CalculationBasis') IS NOT NULL ALTER TABLE dbo.PpcMrpVersions DROP COLUMN CalculationBasis;
IF COL_LENGTH('dbo.PpcMrpRuns', 'CalculationBasis') IS NOT NULL ALTER TABLE dbo.PpcMrpRuns DROP COLUMN CalculationBasis;
