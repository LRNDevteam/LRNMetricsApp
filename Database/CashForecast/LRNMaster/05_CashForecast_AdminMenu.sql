-- Cash Forecast & Performance - LRNMaster 05: Admin > Forecasting Summary (CashForecastAdmin/Index).
-- Run on: LRNMaster, after 02, ONLY once the dashboard build with the admin screen is deployed: before that the
-- row would open a page that does not exist.
--
-- The screen has two tabs: the per-lab calculation settings (date basis, lookback weeks, minimum payments,
-- write-off statuses) and the shared payer grouping. The controller is Admin / Super Admin / LRN Admin only,
-- whatever the role menu mapping says; the row is granted to those roles (and the Admin group) when it is
-- first created. A later change in Admin > Role Menu Mapping is never undone by a re-run.
--
-- Idempotent: safe to run more than once. Menus are cached for 30 minutes (MenuService).
USE LRNMaster;
GO

SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO

DECLARE @ParentId INT =
    (SELECT TOP (1) MenuItemId FROM dbo.MenuItems
     WHERE MenuName = N'Admin' AND ParentMenuItemId IS NULL AND IsDeleted = 0 ORDER BY MenuItemId);
DECLARE @MenuItemId INT =
    (SELECT TOP (1) MenuItemId FROM dbo.MenuItems
     WHERE ControllerName = N'CashForecastAdmin' AND ActionName = N'Index' ORDER BY MenuItemId);

IF @ParentId IS NULL AND @MenuItemId IS NULL
    RAISERROR('NOT ADDED: there is no top-level Admin menu. Add the page in Admin > Menu Master (controller CashForecastAdmin, action Index).', 16, 1);
ELSE IF @MenuItemId IS NOT NULL
BEGIN
    UPDATE dbo.MenuItems
    SET    MenuName = N'Forecasting Summary', IconClass = N'bi-diagram-3', IsDeleted = 0,
           ModifiedBy = N'system', ModifiedOn = SYSUTCDATETIME()
    WHERE  MenuItemId = @MenuItemId;
    PRINT 'Forecasting Summary (admin) is already in the menu (MenuItemId ' + CAST(@MenuItemId AS VARCHAR(12)) + '); name and icon refreshed, roles unchanged.';
END
ELSE
BEGIN
    BEGIN TRANSACTION;

    DECLARE @MenuOrder INT =
        (SELECT ISNULL(MAX(MenuOrder), 0) + 1 FROM dbo.MenuItems WHERE ParentMenuItemId = @ParentId AND IsDeleted = 0);

    INSERT dbo.MenuItems (ParentMenuItemId, MenuName, ControllerName, ActionName, AreaName,
                          IconClass, MenuOrder, IsDisabled, IsDeleted, CreatedBy, CreatedOn)
    VALUES (@ParentId, N'Forecasting Summary', N'CashForecastAdmin', N'Index', NULL,
            N'bi-diagram-3', @MenuOrder, 0, 0, N'system', SYSUTCDATETIME());
    SET @MenuItemId = SCOPE_IDENTITY();

    INSERT dbo.UserRoleMenu (RoleId, MenuItemId, CreatedBy)
    SELECT r.RoleID, m.MenuItemId, N'system'
    FROM   dbo.Roles r
    CROSS JOIN (VALUES (@ParentId), (@MenuItemId)) m (MenuItemId)
    WHERE  UPPER(REPLACE(r.RoleName, N' ', N'')) IN (N'ADMIN', N'SUPERADMIN', N'LRNADMIN')
      AND  NOT EXISTS (SELECT 1 FROM dbo.UserRoleMenu x WHERE x.RoleId = r.RoleID AND x.MenuItemId = m.MenuItemId);

    COMMIT TRANSACTION;
    PRINT 'Forecasting Summary added under Admin (MenuItemId ' + CAST(@MenuItemId AS VARCHAR(12)) + ').';
END
GO

/* ----------------------------------------------------------------- Verify */
SELECT m.MenuItemId, p.MenuName AS Parent, m.MenuName, m.ControllerName, m.ActionName, m.MenuOrder, m.IsDeleted
FROM   dbo.MenuItems m
LEFT JOIN dbo.MenuItems p ON p.MenuItemId = m.ParentMenuItemId
WHERE  m.ControllerName = N'CashForecastAdmin';

SELECT r.RoleName
FROM   dbo.MenuItems m
JOIN   dbo.UserRoleMenu rm ON rm.MenuItemId = m.MenuItemId
JOIN   dbo.Roles r         ON r.RoleID = rm.RoleId
WHERE  m.ControllerName = N'CashForecastAdmin'
ORDER  BY r.RoleName;
GO
