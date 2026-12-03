CREATE TABLE dbo.ImportRuns
(
    Id           bigint IDENTITY(1, 1) NOT NULL CONSTRAINT PK_ImportRuns PRIMARY KEY,
    PostcodeArea char(4)        NOT NULL,
    StartedAt    datetime2(3)   NOT NULL CONSTRAINT DF_ImportRuns_StartedAt DEFAULT SYSUTCDATETIME(),
    CompletedAt  datetime2(3)   NULL,
    Status       varchar(32)    NOT NULL CONSTRAINT DF_ImportRuns_Status DEFAULT 'Running',
    Fetched      int            NOT NULL CONSTRAINT DF_ImportRuns_Fetched DEFAULT 0,
    Inserted     int            NOT NULL CONSTRAINT DF_ImportRuns_Inserted DEFAULT 0,
    Updated      int            NOT NULL CONSTRAINT DF_ImportRuns_Updated DEFAULT 0,
    Unchanged    int            NOT NULL CONSTRAINT DF_ImportRuns_Unchanged DEFAULT 0,
    Indexed      int            NOT NULL CONSTRAINT DF_ImportRuns_Indexed DEFAULT 0,
    RawBlobPath  nvarchar(400)  NULL,
    Error        nvarchar(2000) NULL,
    CONSTRAINT CK_ImportRuns_Status CHECK (Status IN ('Running', 'Succeeded', 'CompletedWithErrors', 'Failed'))
);
GO

CREATE INDEX IX_ImportRuns_StartedAt ON dbo.ImportRuns (StartedAt DESC) INCLUDE (PostcodeArea, Status);
GO
