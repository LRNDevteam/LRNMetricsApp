-- Lab Mapping Manager 5/5: Admin menu item, visible to Admin, Super Admin, LRN Admin and Lab Admin.
--
-- Role access is granted only when the item is first created, so a later change in Admin > Role Menu
-- Mapping is never undone by a re-run. Idempotent: safe to run more than once.
-- Menus are cached for 30 minutes - recycle the dashboard app, or save any Menu Master screen, to refresh.
USE LRNMaster;
GO

-- dbo.MenuItems carries a filtered index, so writes require these ON (sqlcmd defaults them OFF).
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

DECLARE @ParentId INT =
    (SELECT TOP (1) MenuItemId FROM dbo.MenuItems
     WHERE MenuName = N'Admin' AND ParentMenuItemId IS NULL AND IsDeleted = 0 ORDER BY MenuItemId);

IF EXISTS (SELECT 1 FROM dbo.MenuItems WHERE ControllerName = N'LabMapping' AND ActionName = N'Index' AND IsDeleted = 0)
    PRINT 'Lab Mapping Manager is already in the menu.';
ELSE IF @ParentId IS NULL
    RAISERROR('NOT ADDED: there is no top-level Admin menu. Add the page in Admin > Menu Master (controller LabMapping, action Index).', 16, 1);
ELSE
BEGIN
    BEGIN TRANSACTION;

    DECLARE @MenuItemId INT;
    DECLARE @MenuOrder INT =
        (SELECT ISNULL(MAX(MenuOrder), 0) + 1 FROM dbo.MenuItems WHERE ParentMenuItemId = @ParentId AND IsDeleted = 0);

    INSERT dbo.MenuItems (ParentMenuItemId, MenuName, ControllerName, ActionName, IconClass, MenuOrder, CreatedBy)
    VALUES (@ParentId, N'Lab Mapping Manager', N'LabMapping', N'Index', N'bi-diagram-3', @MenuOrder, N'system');
    SET @MenuItemId = SCOPE_IDENTITY();

    -- The Admin group has to be granted too, or the page has nothing to appear under.
    INSERT dbo.UserRoleMenu (RoleId, MenuItemId, CreatedBy)
    SELECT r.RoleID, m.MenuItemId, N'system'
    FROM   dbo.Roles r
    CROSS JOIN (VALUES (@ParentId), (@MenuItemId)) m (MenuItemId)
    WHERE  UPPER(REPLACE(r.RoleName, N' ', N'')) IN (N'ADMIN', N'SUPERADMIN', N'LRNADMIN', N'LABADMIN')
      AND  NOT EXISTS (SELECT 1 FROM dbo.UserRoleMenu x WHERE x.RoleId = r.RoleID AND x.MenuItemId = m.MenuItemId);

    COMMIT TRANSACTION;
    PRINT 'Lab Mapping Manager added to the Admin menu.';
END
GO

SELECT m.MenuName, r.RoleName
FROM   dbo.MenuItems m
LEFT JOIN dbo.UserRoleMenu rm ON rm.MenuItemId = m.MenuItemId
LEFT JOIN dbo.Roles r         ON r.RoleID = rm.RoleId
WHERE  m.ControllerName = N'LabMapping' AND m.IsDeleted = 0
ORDER  BY r.RoleName;
GO
