-- System of record for BAG addresses imported from PDOK.
CREATE TABLE dbo.Addresses
(
    Id                  varchar(16)    NOT NULL,  -- BAG nummeraanduiding id
    DisplayName         nvarchar(300)  NOT NULL,
    Street              nvarchar(200)  NOT NULL,
    HouseNumber         int            NOT NULL,
    HouseLetter         nvarchar(5)    NULL,
    HouseNumberAddition nvarchar(10)   NULL,
    PostalCode          char(6)        NOT NULL,
    PostalCodeArea      AS CAST(LEFT(PostalCode, 4) AS char(4)) PERSISTED,
    City                nvarchar(100)  NOT NULL,
    Municipality        nvarchar(100)  NOT NULL,
    MunicipalityCode    varchar(4)     NULL,
    Province            nvarchar(50)   NOT NULL,
    ProvinceCode        varchar(4)     NULL,
    Neighbourhood       nvarchar(200)  NULL,
    District            nvarchar(200)  NULL,
    AddressableObjectId varchar(16)    NULL,
    Latitude            decimal(9, 6)  NULL,
    Longitude           decimal(9, 6)  NULL,
    CreatedAt           datetime2(3)   NOT NULL CONSTRAINT DF_Addresses_CreatedAt DEFAULT SYSUTCDATETIME(),
    UpdatedAt           datetime2(3)   NOT NULL CONSTRAINT DF_Addresses_UpdatedAt DEFAULT SYSUTCDATETIME(),
    RowVer              rowversion     NOT NULL,
    CONSTRAINT PK_Addresses PRIMARY KEY CLUSTERED (Id),
    CONSTRAINT CK_Addresses_PostalCode CHECK (PostalCode LIKE '[1-9][0-9][0-9][0-9][A-Z][A-Z]'),
    CONSTRAINT CK_Addresses_HouseNumber CHECK (HouseNumber > 0)
);
GO

CREATE INDEX IX_Addresses_PostalCode       ON dbo.Addresses (PostalCode, HouseNumber) INCLUDE (DisplayName);
CREATE INDEX IX_Addresses_PostalCodeArea   ON dbo.Addresses (PostalCodeArea);
CREATE INDEX IX_Addresses_Street           ON dbo.Addresses (Street, HouseNumber) INCLUDE (DisplayName, City);
CREATE INDEX IX_Addresses_DisplayName      ON dbo.Addresses (DisplayName);
CREATE INDEX IX_Addresses_Province_Municipality ON dbo.Addresses (Province, Municipality, City);
GO
