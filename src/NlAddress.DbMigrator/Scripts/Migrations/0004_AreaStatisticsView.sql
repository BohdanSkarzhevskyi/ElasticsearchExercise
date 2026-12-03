CREATE OR ALTER VIEW dbo.vw_AreaStatistics
AS
SELECT
    Province,
    Municipality,
    Addresses   = COUNT_BIG(*),
    LastUpdated = MAX(UpdatedAt)
FROM dbo.Addresses
GROUP BY Province, Municipality;
GO
