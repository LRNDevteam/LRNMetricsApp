-- Lab Mapping Manager 2/5: history cannot be rewritten.
--
-- These hold for every login, including ones a DENY does not bind (dbo, sysadmin).
-- Idempotent: safe to run more than once.
USE LRNMaster;
GO

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

-- A saved version may only change status and review details; everything else is fixed at insert.
CREATE OR ALTER TRIGGER dbo.TR_LabMappingSchemaVersion_Immutable
ON dbo.LabMappingSchemaVersion
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    IF NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    IF NOT EXISTS (SELECT 1 FROM inserted)
        THROW 51000, 'Lab mapping versions cannot be deleted.', 1;

    IF UPDATE(LabId) OR UPDATE(SchemaType) OR UPDATE(VersionNo) OR UPDATE(BaseVersionId)
       OR UPDATE(MappingJson) OR UPDATE(ChangeReason) OR UPDATE(CreatedBy) OR UPDATE(CreatedOn)
        THROW 51001, 'A saved lab mapping version cannot be edited. Save a new version instead.', 1;
END
GO

CREATE OR ALTER TRIGGER dbo.TR_LabMappingAuditLog_AppendOnly
ON dbo.LabMappingAuditLog
AFTER UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;

    IF EXISTS (SELECT 1 FROM deleted)
        THROW 51002, 'The lab mapping audit log is append-only.', 1;
END
GO
