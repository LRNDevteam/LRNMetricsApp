-- Cash Forecast & Performance - LRNMaster 03: menu rows. Run on: LRNMaster, after 02.
--
-- 1. Analytics > Cash Forecast (plan Part 12): the forecast page
--    (CashForecast/Index), placed right after Forecasting Summary, which it replaces in Part 14.
--
-- Role access is granted only when the row is first created, so a later change in Admin > Role Menu Mapping is
-- never undone by a re-run. It goes to:
--   * every role that already has Forecasting Summary (Prediction/ForecastingSummary), and
--   * Admin, Super Admin and LRN Admin (they see every page anyway),
-- together with the Analytics group, so the page has somewhere to appear.
--
-- The menu still shows the page only while the active lab has "EnableCashForecast": true in its lab config
-- file; the page and its API check the same flag and the user's own labs.
--
-- Idempotent: safe to run more than once. Menus are cached for 30 minutes (MenuService): recycle the dashboard
-- app, or save any Menu Master screen, to see the change at once.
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
     WHERE MenuName = N'Analytics' AND ParentMenuItemId IS NULL AND IsDeleted = 0 ORDER BY MenuItemId);
DECLARE @OldPageId INT =
    (SELECT TOP (1) MenuItemId FROM dbo.MenuItems
     WHERE ControllerName = N'Prediction' AND ActionName = N'ForecastingSummary' AND IsDeleted = 0 ORDER BY MenuItemId);
DECLARE @MenuItemId INT =
    (SELECT TOP (1) MenuItemId FROM dbo.MenuItems
     WHERE ControllerName = N'CashForecast' AND ActionName = N'Index' ORDER BY MenuItemId);

IF @ParentId IS NULL AND @MenuItemId IS NULL
    RAISERROR('NOT ADDED: there is no top-level Analytics menu. Add the page in Admin > Menu Master (controller CashForecast, action Index).', 16, 1);
ELSE IF @MenuItemId IS NOT NULL
BEGIN
    -- Already there: bring it back if it was deleted and keep its name and icon; placement and roles are left alone.
    UPDATE dbo.MenuItems
    SET    MenuName = N'Cash Forecast', IconClass = N'bi-cash-coin', IsDeleted = 0,
           ModifiedBy = N'system', ModifiedOn = SYSUTCDATETIME()
    WHERE  MenuItemId = @MenuItemId;
    PRINT 'Cash Forecast is already in the menu (MenuItemId ' + CAST(@MenuItemId AS VARCHAR(12)) + '); name and icon refreshed, roles unchanged.';
END
ELSE
BEGIN
    BEGIN TRANSACTION;

    -- Right after Forecasting Summary when it is under Analytics; otherwise last.
    DECLARE @MenuOrder INT =
        (SELECT MenuOrder + 1 FROM dbo.MenuItems WHERE MenuItemId = @OldPageId AND ParentMenuItemId = @ParentId);
    IF @MenuOrder IS NULL
        SET @MenuOrder = (SELECT ISNULL(MAX(MenuOrder), 0) + 1 FROM dbo.MenuItems WHERE ParentMenuItemId = @ParentId AND IsDeleted = 0);
    ELSE
        UPDATE dbo.MenuItems SET MenuOrder = MenuOrder + 1
        WHERE  ParentMenuItemId = @ParentId AND IsDeleted = 0 AND MenuOrder >= @MenuOrder;

    INSERT dbo.MenuItems (ParentMenuItemId, MenuName, ControllerName, ActionName, AreaName,
                          IconClass, MenuOrder, IsDisabled, IsDeleted, CreatedBy, CreatedOn)
    VALUES (@ParentId, N'Cash Forecast', N'CashForecast', N'Index', NULL,
            N'bi-cash-coin', @MenuOrder, 0, 0, N'system', SYSUTCDATETIME());
    SET @MenuItemId = SCOPE_IDENTITY();

    ;WITH grantees AS
    (
        SELECT rm.RoleId FROM dbo.UserRoleMenu rm WHERE rm.MenuItemId = @OldPageId
        UNION
        SELECT r.RoleID FROM dbo.Roles r
        WHERE  UPPER(REPLACE(r.RoleName, N' ', N'')) IN (N'ADMIN', N'SUPERADMIN', N'LRNADMIN')
    )
    INSERT dbo.UserRoleMenu (RoleId, MenuItemId, CreatedBy)
    SELECT g.RoleId, m.MenuItemId, N'system'
    FROM   grantees g
    CROSS JOIN (VALUES (@ParentId), (@MenuItemId)) m (MenuItemId)
    WHERE  NOT EXISTS (SELECT 1 FROM dbo.UserRoleMenu x WHERE x.RoleId = g.RoleId AND x.MenuItemId = m.MenuItemId);

    COMMIT TRANSACTION;
    PRINT 'Cash Forecast added under Analytics (MenuItemId ' + CAST(@MenuItemId AS VARCHAR(12)) + ').';
END
GO

-- 2. Master Values > Cash Forecast Mapping (CashForecastConfig/Index), beside Fees Schedule Import.
--    The controller itself is Admin / Super Admin / LRN Admin only, whatever the role menu mapping says.
BEGIN TRANSACTION;
BEGIN TRY
    DECLARE @MapId INT, @MapParent INT, @MapOrder INT;

    SELECT TOP (1) @MapParent = MenuItemId FROM dbo.MenuItems
    WHERE MenuName = N'Master Values' AND ParentMenuItemId IS NULL AND IsDeleted = 0 ORDER BY MenuItemId;

    SELECT @MapOrder = ISNULL(MAX(MenuOrder), 0) + 1 FROM dbo.MenuItems
    WHERE IsDeleted = 0 AND ((@MapParent IS NULL AND ParentMenuItemId IS NULL) OR ParentMenuItemId = @MapParent);

    SELECT TOP (1) @MapId = MenuItemId FROM dbo.MenuItems
    WHERE ControllerName = 'CashForecastConfig' AND ActionName = 'Index' ORDER BY MenuItemId;

    IF @MapId IS NULL
    BEGIN
        INSERT INTO dbo.MenuItems (ParentMenuItemId, MenuName, ControllerName, ActionName, AreaName,
                                   IconClass, MenuOrder, IsDisabled, IsDeleted, CreatedBy, CreatedOn)
        VALUES (@MapParent, 'Cash Forecast Mapping', 'CashForecastConfig', 'Index', NULL,
                'bi-sliders', @MapOrder, 0, 0, 'system', SYSUTCDATETIME());
        PRINT 'Cash Forecast Mapping added under Master Values (MenuItemId ' + CAST(SCOPE_IDENTITY() AS VARCHAR(12)) + ').';
    END
    ELSE
    BEGIN
        UPDATE dbo.MenuItems
        SET MenuName = 'Cash Forecast Mapping', IconClass = 'bi-sliders', IsDeleted = 0, IsDisabled = 0,
            ModifiedBy = 'system', ModifiedOn = SYSUTCDATETIME()
        WHERE MenuItemId = @MapId;
        PRINT 'Cash Forecast Mapping is already in the menu (MenuItemId ' + CAST(@MapId AS VARCHAR(12)) + '); name and icon refreshed.';
    END
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    PRINT 'Cash Forecast Mapping menu rolled back: ' + ERROR_MESSAGE();
    THROW;
END CATCH
GO
-- Verify: the row, and the roles that can see it.
SELECT m.MenuItemId, p.MenuName AS Parent, m.MenuName, m.ControllerName, m.ActionName, m.IconClass, m.MenuOrder,
       m.IsDisabled, m.IsDeleted
FROM   dbo.MenuItems m
LEFT JOIN dbo.MenuItems p ON p.MenuItemId = m.ParentMenuItemId
WHERE  m.ControllerName IN (N'CashForecast', N'CashForecastConfig');

SELECT r.RoleName
FROM   dbo.MenuItems m
JOIN   dbo.UserRoleMenu rm ON rm.MenuItemId = m.MenuItemId
JOIN   dbo.Roles r         ON r.RoleID = rm.RoleId
WHERE  m.ControllerName = N'CashForecast' AND m.ActionName = N'Index'
ORDER  BY r.RoleName;
GO
