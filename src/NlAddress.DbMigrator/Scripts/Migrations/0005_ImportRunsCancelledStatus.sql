-- Runs interrupted by a function timeout / host shutdown are recorded as 'Cancelled' instead of staying 'Running'.
-- Expand-only change: older app versions never write the new value, so feature environments stay compatible.
ALTER TABLE dbo.ImportRuns DROP CONSTRAINT CK_ImportRuns_Status;
GO

ALTER TABLE dbo.ImportRuns ADD CONSTRAINT CK_ImportRuns_Status
    CHECK (Status IN ('Running', 'Succeeded', 'CompletedWithErrors', 'Failed', 'Cancelled'));
GO

-- Supports the "changed since" catch-up after an Elasticsearch rebuild.
CREATE INDEX IX_Addresses_UpdatedAt ON dbo.Addresses (UpdatedAt);
GO
