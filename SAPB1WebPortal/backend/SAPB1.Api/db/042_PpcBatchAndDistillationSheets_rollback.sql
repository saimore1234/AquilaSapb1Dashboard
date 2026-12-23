-- Rollback of 042. Deletes every saved Distillation Sheet and Batch Sheet and the six masters. Take a backup first.
DROP TABLE IF EXISTS dbo.PpcBatchSheetBalance;
DROP TABLE IF EXISTS dbo.PpcBatchSheetProcess;
DROP TABLE IF EXISTS dbo.PpcBatchSheetParameters;
DROP TABLE IF EXISTS dbo.PpcBatchSheetMaterials;
DROP TABLE IF EXISTS dbo.PpcBatchSheetSafety;
DROP TABLE IF EXISTS dbo.PpcBatchSheets;
DROP TABLE IF EXISTS dbo.PpcDistillationBalance;
DROP TABLE IF EXISTS dbo.PpcDistillationFractions;
DROP TABLE IF EXISTS dbo.PpcDistillationReadings;
DROP TABLE IF EXISTS dbo.PpcDistillationSheets;
DROP TABLE IF EXISTS dbo.PpcDistillationVessels;
DROP TABLE IF EXISTS dbo.PpcDistillationCategories;
DROP TABLE IF EXISTS dbo.PpcBatchMaterialCategories;
DROP TABLE IF EXISTS dbo.PpcBatchProcessSteps;
DROP TABLE IF EXISTS dbo.PpcBatchParameters;
DROP TABLE IF EXISTS dbo.PpcBatchSafetyInstructions;
