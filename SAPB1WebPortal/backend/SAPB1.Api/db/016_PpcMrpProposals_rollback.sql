-- Removes the MRP runs AND every proposal and decision stored in them. Back up first.
IF OBJECT_ID('dbo.PpcMrpProposals', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpProposals;
IF OBJECT_ID('dbo.PpcMrpRuns', 'U') IS NOT NULL DROP TABLE dbo.PpcMrpRuns;
