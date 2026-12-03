-- Runs on every deployment (idempotent). The Function App's identity imports addresses:
-- read/write data and execute the upsert procedure, no DDL.
-- Requires the migrator itself to connect as a Microsoft Entra principal.
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'$IdentityName$')
    CREATE USER [$IdentityName$] FROM EXTERNAL PROVIDER;

ALTER ROLE db_datareader ADD MEMBER [$IdentityName$];
ALTER ROLE db_datawriter ADD MEMBER [$IdentityName$];
GRANT EXECUTE ON SCHEMA::dbo TO [$IdentityName$];
GRANT EXECUTE ON TYPE::dbo.AddressTableType TO [$IdentityName$];
