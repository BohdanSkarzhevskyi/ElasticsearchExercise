-- Runs on every deployment (idempotent). Web App identities (dev and feature branches) only read:
-- search, details and statistics. Imports go through the queue to the Function App.
-- Also downgrades identities that were writers before the identities were split.
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'$IdentityName$')
    CREATE USER [$IdentityName$] FROM EXTERNAL PROVIDER;

ALTER ROLE db_datareader ADD MEMBER [$IdentityName$];
IF IS_ROLEMEMBER('db_datawriter', N'$IdentityName$') = 1
    ALTER ROLE db_datawriter DROP MEMBER [$IdentityName$];
REVOKE EXECUTE ON SCHEMA::dbo FROM [$IdentityName$];
REVOKE EXECUTE ON TYPE::dbo.AddressTableType FROM [$IdentityName$];
