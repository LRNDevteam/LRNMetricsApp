-- Lab Mapping Manager 1/5: tables, constraints and indexes.
--
-- Holds each lab's Excel header schema (what used to be only in LRN.MasterFileProcessorWorker/Schemas:
-- *_ClaimLevel.schema.json, *_LineLevel.schema.json, *_LIMS_Schema.json) as versioned JSON.
--
--   dbo.LabMappingSchema         one row per lab + schema type; points at the Active version
--   dbo.LabMappingSchemaVersion  one row per save; the JSON never changes after insert
--   dbo.LabMappingAuditLog       one row per field-level change; insert only
--
-- All times are UTC. Idempotent: safe to run more than once.
USE LRNMaster;
GO

-- Filtered indexes and the persisted JsonHash column need these ON (sqlcmd defaults QUOTED_IDENTIFIER to OFF).
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

IF OBJECT_ID(N'dbo.LabMappingSchema', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.LabMappingSchema
    (
        LabMappingSchemaId INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_LabMappingSchema PRIMARY KEY,
        LabId              INT               NOT NULL,   -- dbo.Labs.LabId
        SchemaType         VARCHAR(20)       NOT NULL,
        ActiveVersionId    INT               NULL,
        -- Every save, approval and restore updates this row, so RowVersion changes with it and
        -- ModifiedBy / ModifiedOn name the person an out-of-date editor lost to.
        ModifiedBy         NVARCHAR(200)     NOT NULL,
        ModifiedOn         DATETIME2(3)      NOT NULL CONSTRAINT DF_LabMappingSchema_ModifiedOn DEFAULT SYSUTCDATETIME(),
        RowVersion         ROWVERSION        NOT NULL,

        CONSTRAINT UQ_LabMappingSchema_Lab_Type UNIQUE (LabId, SchemaType),
        CONSTRAINT CK_LabMappingSchema_Type CHECK (SchemaType IN ('ClaimLevel', 'LineLevel', 'LIS'))
    );
    PRINT 'Created dbo.LabMappingSchema.';
END
GO

IF OBJECT_ID(N'dbo.LabMappingSchemaVersion', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.LabMappingSchemaVersion
    (
        VersionId     INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_LabMappingSchemaVersion PRIMARY KEY,
        LabId         INT               NOT NULL,
        SchemaType    VARCHAR(20)       NOT NULL,
        VersionNo     INT               NOT NULL,
        -- The version this one was edited from. Approval is refused when it is no longer the Active
        -- one, so an old pending change cannot undo a newer mapping.
        BaseVersionId INT               NULL,
        MappingJson   NVARCHAR(MAX)     NOT NULL,
        Status        VARCHAR(20)       NOT NULL,
        ChangeReason  NVARCHAR(1000)    NOT NULL,
        CreatedBy     NVARCHAR(200)     NOT NULL,
        CreatedOn     DATETIME2(3)      NOT NULL CONSTRAINT DF_LabMappingSchemaVersion_CreatedOn DEFAULT SYSUTCDATETIME(),
        ApprovedBy    NVARCHAR(200)     NULL,   -- who approved or rejected it
        ApprovedOn    DATETIME2(3)      NULL,
        ReviewComment NVARCHAR(1000)    NULL,
        -- Computed, so it can never disagree with the JSON. In C#: SHA256.HashData(Encoding.Unicode.GetBytes(json)).
        JsonHash      AS CONVERT(BINARY(32), HASHBYTES('SHA2_256', MappingJson)) PERSISTED,

        CONSTRAINT UQ_LabMappingSchemaVersion_No UNIQUE (LabId, SchemaType, VersionNo),
        -- Target of FK_LabMappingSchema_ActiveVersion.
        CONSTRAINT UQ_LabMappingSchemaVersion_Owner UNIQUE (VersionId, LabId, SchemaType),
        CONSTRAINT FK_LabMappingSchemaVersion_Schema FOREIGN KEY (LabId, SchemaType)
            REFERENCES dbo.LabMappingSchema (LabId, SchemaType),
        CONSTRAINT FK_LabMappingSchemaVersion_Base FOREIGN KEY (BaseVersionId, LabId, SchemaType)
            REFERENCES dbo.LabMappingSchemaVersion (VersionId, LabId, SchemaType),
        CONSTRAINT CK_LabMappingSchemaVersion_Json CHECK (ISJSON(MappingJson) = 1),
        CONSTRAINT CK_LabMappingSchemaVersion_Status
            CHECK (Status IN ('Draft', 'PendingApproval', 'Active', 'Archived', 'Rejected')),
        CONSTRAINT CK_LabMappingSchemaVersion_Reason CHECK (LEN(LTRIM(RTRIM(ChangeReason))) > 0)
    );
    PRINT 'Created dbo.LabMappingSchemaVersion.';
END
GO

-- The Active version must belong to the same lab and schema type.
IF OBJECT_ID(N'dbo.FK_LabMappingSchema_ActiveVersion', N'F') IS NULL
    ALTER TABLE dbo.LabMappingSchema ADD CONSTRAINT FK_LabMappingSchema_ActiveVersion
        FOREIGN KEY (ActiveVersionId, LabId, SchemaType)
        REFERENCES dbo.LabMappingSchemaVersion (VersionId, LabId, SchemaType);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_LabMappingSchemaVersion_OneActive'
               AND object_id = OBJECT_ID(N'dbo.LabMappingSchemaVersion'))
    CREATE UNIQUE INDEX UX_LabMappingSchemaVersion_OneActive
        ON dbo.LabMappingSchemaVersion (LabId, SchemaType) WHERE Status = 'Active';

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_LabMappingSchemaVersion_OnePending'
               AND object_id = OBJECT_ID(N'dbo.LabMappingSchemaVersion'))
    CREATE UNIQUE INDEX UX_LabMappingSchemaVersion_OnePending
        ON dbo.LabMappingSchemaVersion (LabId, SchemaType) WHERE Status = 'PendingApproval';
GO

IF OBJECT_ID(N'dbo.LabMappingAuditLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.LabMappingAuditLog
    (
        AuditId      BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_LabMappingAuditLog PRIMARY KEY,
        VersionId    INT               NOT NULL,
        LabId        INT               NOT NULL,
        SchemaType   VARCHAR(20)       NOT NULL,
        Action       VARCHAR(20)       NOT NULL,
        FieldKey     NVARCHAR(400)     NULL,   -- NULL for whole-version actions (Activated, Approved, ...)
        PropertyName NVARCHAR(100)     NULL,
        OldValue     NVARCHAR(MAX)     NULL,
        NewValue     NVARCHAR(MAX)     NULL,
        ChangedBy    NVARCHAR(200)     NOT NULL,
        ChangedOn    DATETIME2(3)      NOT NULL CONSTRAINT DF_LabMappingAuditLog_ChangedOn DEFAULT SYSUTCDATETIME(),
        ClientIp     VARCHAR(45)       NULL,
        UserAgent    NVARCHAR(512)     NULL,

        CONSTRAINT FK_LabMappingAuditLog_Version FOREIGN KEY (VersionId, LabId, SchemaType)
            REFERENCES dbo.LabMappingSchemaVersion (VersionId, LabId, SchemaType),
        CONSTRAINT CK_LabMappingAuditLog_Action
            CHECK (Action IN ('Added', 'Updated', 'Removed', 'Activated', 'RolledBack', 'Approved', 'Rejected'))
    );
    PRINT 'Created dbo.LabMappingAuditLog.';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_LabMappingAuditLog_Lab_Type_On'
               AND object_id = OBJECT_ID(N'dbo.LabMappingAuditLog'))
    CREATE INDEX IX_LabMappingAuditLog_Lab_Type_On ON dbo.LabMappingAuditLog (LabId, SchemaType, ChangedOn DESC);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_LabMappingAuditLog_On'
               AND object_id = OBJECT_ID(N'dbo.LabMappingAuditLog'))
    CREATE INDEX IX_LabMappingAuditLog_On ON dbo.LabMappingAuditLog (ChangedOn DESC);

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_LabMappingAuditLog_Version'
               AND object_id = OBJECT_ID(N'dbo.LabMappingAuditLog'))
    CREATE INDEX IX_LabMappingAuditLog_Version ON dbo.LabMappingAuditLog (VersionId);
GO
