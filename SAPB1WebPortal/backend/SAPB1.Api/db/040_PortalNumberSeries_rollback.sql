-- Rolls back 040: removes the portal series and their history (the numbers already used by records stay on those records).
IF OBJECT_ID('dbo.PpcNumberSeriesAudit', 'U') IS NOT NULL DROP TABLE dbo.PpcNumberSeriesAudit;
IF OBJECT_ID('dbo.PpcNumberSeries', 'U') IS NOT NULL DROP TABLE dbo.PpcNumberSeries;
