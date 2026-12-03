-- Rollback of 032_PpcMachineRecommendations.sql. Removes only the recommendation tables (advisory data); nothing else depends on them.
IF OBJECT_ID('dbo.PpcMachineRecommendationLines') IS NOT NULL DROP TABLE dbo.PpcMachineRecommendationLines;
IF OBJECT_ID('dbo.PpcMachineRecommendations') IS NOT NULL DROP TABLE dbo.PpcMachineRecommendations;
IF OBJECT_ID('dbo.PpcRecommendationSettings') IS NOT NULL DROP TABLE dbo.PpcRecommendationSettings;
