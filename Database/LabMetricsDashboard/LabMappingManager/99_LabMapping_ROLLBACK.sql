-- Lab Mapping Manager: removes the three tables and everything in them.
--
-- The menu item stays; switch it off in Admin > Menu Master.
-- Refuses to run once anyone has saved a mapping, because the history and audit log cannot be
-- recovered. Set @Force = 1 only after backing the tables up.
USE LRNMaster;
GO

SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @Force BIT = 0;
DECLARE @UserVersions INT = 0;

IF OBJECT_ID(N'dbo.LabMappingSchemaVersion', N'U') IS NOT NULL
    EXEC sp_executesql
        N'SELECT @n = COUNT(*) FROM dbo.LabMappingSchemaVersion WHERE CreatedBy <> N''SYSTEM_MIGRATION'';',
        N'@n INT OUTPUT', @n = @UserVersions OUTPUT;

IF @UserVersions > 0 AND @Force = 0
    RAISERROR('NOT ROLLED BACK: %d mapping version(s) were saved by users. Back them up, then set @Force = 1.', 16, 1, @UserVersions);
ELSE
BEGIN
    BEGIN TRANSACTION;

    IF OBJECT_ID(N'dbo.FK_LabMappingSchema_ActiveVersion', N'F') IS NOT NULL
        ALTER TABLE dbo.LabMappingSchema DROP CONSTRAINT FK_LabMappingSchema_ActiveVersion;

    DROP TABLE IF EXISTS dbo.LabMappingAuditLog;
    DROP TABLE IF EXISTS dbo.LabMappingSchemaVersion;
    DROP TABLE IF EXISTS dbo.LabMappingSchema;

    COMMIT TRANSACTION;
    PRINT 'Lab Mapping Manager tables removed.';
END
GO
