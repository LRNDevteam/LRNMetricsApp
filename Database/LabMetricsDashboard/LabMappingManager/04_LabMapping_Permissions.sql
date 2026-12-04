-- Lab Mapping Manager 4/5: permissions for the application's database user.
--
-- Run as an administrator, NOT as lrnmaster: SQL Server does not let a user change its own permissions.
-- Idempotent: safe to run more than once.
USE LRNMaster;
GO

SET NOCOUNT ON;

DECLARE @AppUser SYSNAME = N'lrnmaster';

-- The database user can be named differently from the login.
DECLARE @DbUser SYSNAME =
    COALESCE((SELECT name FROM sys.database_principals WHERE name = @AppUser AND type IN ('S', 'U', 'E')),
             (SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(@AppUser)));

IF @DbUser IS NULL
    RAISERROR('NOT APPLIED: no database user for ''%s'' exists in this database.', 16, 1, @AppUser);
ELSE IF @DbUser = N'dbo'
    RAISERROR('NOT APPLIED: ''%s'' is dbo here, and dbo cannot be denied anything. The triggers from script 02 still protect the audit log.', 16, 1, @AppUser);
ELSE IF @DbUser = USER_NAME()
    RAISERROR('NOT APPLIED: you are connected as ''%s''. Run this script as an administrator.', 16, 1, @AppUser);
ELSE
BEGIN
    DECLARE @User NVARCHAR(258) = QUOTENAME(@DbUser);

    EXEC (N'GRANT SELECT, INSERT, UPDATE ON dbo.LabMappingSchema        TO ' + @User);
    EXEC (N'GRANT SELECT, INSERT, UPDATE ON dbo.LabMappingSchemaVersion TO ' + @User);
    EXEC (N'GRANT SELECT, INSERT         ON dbo.LabMappingAuditLog      TO ' + @User);
    EXEC (N'DENY  UPDATE, DELETE         ON dbo.LabMappingAuditLog      TO ' + @User);

    PRINT 'Permissions applied to ' + @User + '.';

    IF IS_SRVROLEMEMBER('sysadmin', @AppUser) = 1
        PRINT 'WARNING: this login is sysadmin, so the DENY has no effect. The triggers from script 02 still apply.';
END
GO
