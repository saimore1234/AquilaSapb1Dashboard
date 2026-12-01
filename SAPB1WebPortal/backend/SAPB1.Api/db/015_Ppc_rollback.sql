-- Removes the PPC tables AND every plan stored in them. Back up first.
IF OBJECT_ID('dbo.PpcPlanHistory', 'U') IS NOT NULL DROP TABLE dbo.PpcPlanHistory;
IF OBJECT_ID('dbo.PpcPlanLines', 'U') IS NOT NULL DROP TABLE dbo.PpcPlanLines;
IF OBJECT_ID('dbo.PpcPlans', 'U') IS NOT NULL DROP TABLE dbo.PpcPlans;
