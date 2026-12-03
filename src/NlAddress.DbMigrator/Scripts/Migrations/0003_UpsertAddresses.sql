-- Table-valued parameter so a whole batch is sent in one round trip.
CREATE TYPE dbo.AddressTableType AS TABLE
(
    Id                  varchar(16)    NOT NULL PRIMARY KEY,
    DisplayName         nvarchar(300)  NOT NULL,
    Street              nvarchar(200)  NOT NULL,
    HouseNumber         int            NOT NULL,
    HouseLetter         nvarchar(5)    NULL,
    HouseNumberAddition nvarchar(10)   NULL,
    PostalCode          char(6)        NOT NULL,
    City                nvarchar(100)  NOT NULL,
    Municipality        nvarchar(100)  NOT NULL,
    MunicipalityCode    varchar(4)     NULL,
    Province            nvarchar(50)   NOT NULL,
    ProvinceCode        varchar(4)     NULL,
    Neighbourhood       nvarchar(200)  NULL,
    District            nvarchar(200)  NULL,
    AddressableObjectId varchar(16)    NULL,
    Latitude            decimal(9, 6)  NULL,
    Longitude           decimal(9, 6)  NULL
);
GO

-- Idempotent upsert. Rows are only touched when a column actually changed
-- (NULL-safe comparison via EXCEPT), so re-importing an unchanged area is cheap
-- and UpdatedAt stays meaningful.
CREATE OR ALTER PROCEDURE dbo.usp_UpsertAddresses
    @Addresses dbo.AddressTableType READONLY
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @changes TABLE (Action nvarchar(10) NOT NULL);

    MERGE dbo.Addresses WITH (HOLDLOCK) AS t
    USING @Addresses AS s
        ON t.Id = s.Id
    WHEN MATCHED AND EXISTS (
        SELECT s.DisplayName, s.Street, s.HouseNumber, s.HouseLetter, s.HouseNumberAddition, s.PostalCode,
               s.City, s.Municipality, s.MunicipalityCode, s.Province, s.ProvinceCode, s.Neighbourhood,
               s.District, s.AddressableObjectId, s.Latitude, s.Longitude
        EXCEPT
        SELECT t.DisplayName, t.Street, t.HouseNumber, t.HouseLetter, t.HouseNumberAddition, t.PostalCode,
               t.City, t.Municipality, t.MunicipalityCode, t.Province, t.ProvinceCode, t.Neighbourhood,
               t.District, t.AddressableObjectId, t.Latitude, t.Longitude)
    THEN UPDATE SET
        DisplayName = s.DisplayName, Street = s.Street, HouseNumber = s.HouseNumber, HouseLetter = s.HouseLetter,
        HouseNumberAddition = s.HouseNumberAddition, PostalCode = s.PostalCode, City = s.City,
        Municipality = s.Municipality, MunicipalityCode = s.MunicipalityCode, Province = s.Province,
        ProvinceCode = s.ProvinceCode, Neighbourhood = s.Neighbourhood, District = s.District,
        AddressableObjectId = s.AddressableObjectId, Latitude = s.Latitude, Longitude = s.Longitude,
        UpdatedAt = SYSUTCDATETIME()
    WHEN NOT MATCHED BY TARGET THEN INSERT
        (Id, DisplayName, Street, HouseNumber, HouseLetter, HouseNumberAddition, PostalCode, City, Municipality,
         MunicipalityCode, Province, ProvinceCode, Neighbourhood, District, AddressableObjectId, Latitude, Longitude)
    VALUES
        (s.Id, s.DisplayName, s.Street, s.HouseNumber, s.HouseLetter, s.HouseNumberAddition, s.PostalCode, s.City,
         s.Municipality, s.MunicipalityCode, s.Province, s.ProvinceCode, s.Neighbourhood, s.District,
         s.AddressableObjectId, s.Latitude, s.Longitude)
    OUTPUT $action INTO @changes;

    DECLARE @total int = (SELECT COUNT(*) FROM @Addresses);

    SELECT
        Inserted  = COUNT(CASE WHEN Action = N'INSERT' THEN 1 END),
        Updated   = COUNT(CASE WHEN Action = N'UPDATE' THEN 1 END),
        Unchanged = @total - COUNT(*)
    FROM @changes;
END
GO
