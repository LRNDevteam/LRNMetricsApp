-- Turns the "Role Menu Mapping" menu item into "Access Control" (Admin/AccessControl) and removes
-- "Report Visibility", which is now a tab on that page. No saved access changes.
--
-- Run AFTER deploying the dashboard: the old version has no Admin/AccessControl page. Until it is run,
-- the two old menu items keep working and open the new page.
--
-- Idempotent: safe to run more than once. Re-running Menu_AddReportVisibility.sql would bring that item
-- back; run this again afterwards.
-- Menus are cached for 30 minutes - recycle the dashboard app, or save any role in Access Control, to refresh.
USE LRNMaster;
GO

-- dbo.MenuItems carries a filtered index, so writes require these ON (sqlcmd defaults them OFF).
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

BEGIN TRANSACTION;

-- Same row, so its position and role mappings stay as they are.
UPDATE dbo.MenuItems
SET    MenuName = N'Access Control', ActionName = N'AccessControl', ModifiedBy = N'system', ModifiedOn = SYSDATETIME()
WHERE  ControllerName = N'Admin' AND ActionName = N'RoleMenuMapping' AND IsDeleted = 0;

IF EXISTS (SELECT 1 FROM dbo.MenuItems WHERE ControllerName = N'Admin' AND ActionName = N'AccessControl' AND IsDeleted = 0)
    UPDATE dbo.MenuItems
    SET    IsDeleted = 1, ModifiedBy = N'system', ModifiedOn = SYSDATETIME()
    WHERE  ControllerName = N'Admin' AND ActionName = N'ReportVisibility' AND IsDeleted = 0;
ELSE
    PRINT 'No Role Menu Mapping item found. Add the page in Admin > Menu Master (controller Admin, action AccessControl).';

COMMIT TRANSACTION;
GO

SELECT MenuItemId, MenuName, ControllerName, ActionName, IsDisabled, IsDeleted
FROM   dbo.MenuItems
WHERE  ControllerName = N'Admin' AND ActionName IN (N'AccessControl', N'RoleMenuMapping', N'ReportVisibility');
GO
