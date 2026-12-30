using System.Security.Claims;
using LabMetricsDashboard.Filters;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Models.Menu;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace LabMetricsDashboard.Services.CashForecast;

/// <summary>
/// Plan Part 12: the Cash Forecast menu item shows only while the active lab has <c>EnableCashForecast</c>.
/// The role menu (MenuService) is not lab-aware, so the navbar asks here. The active lab is resolved as the
/// static navbar does: the page's ViewData["SelectedLab"], then <c>?lab=</c>, then the shared lab cookie,
/// then the user's first lab — each only when the user can see that lab.
/// </summary>
public static class CashForecastMenu
{
    private const string CookieName = "lmd_selected_lab";

    public static bool IsForecastPage(MenuItemVm item) =>
        string.Equals(item.ControllerName, "CashForecast", StringComparison.OrdinalIgnoreCase)
        && string.Equals(item.ActionName, "Index", StringComparison.OrdinalIgnoreCase);

    /// <summary>The lab whose feature flags the navbar follows for this request, or null when the user has none.</summary>
    public static string? ActiveLab(HttpContext http, ViewDataDictionary viewData, ClaimsPrincipal user,
        LabSettings labSettings, LabConfigOptions labConfig)
    {
        var claimed = user.Claims.Where(c => c.Type == "LabName").Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labs = labConfig.VisibleLabs(labSettings.Labs.Keys.OrderBy(x => x).ToList(), claimed, MenuAccessFilter.IsFullAdmin(user));
        string? Pick(string? s) => string.IsNullOrWhiteSpace(s) ? null : labs.FirstOrDefault(l => l.Equals(s.Trim(), StringComparison.OrdinalIgnoreCase));

        return Pick(viewData["SelectedLab"] as string)
            ?? Pick(http.Request.Query["lab"].ToString())
            ?? Pick(http.Request.Cookies.TryGetValue(CookieName, out var cookie) ? cookie : null)
            ?? labs.FirstOrDefault();
    }

    /// <summary>True when the menu should offer the forecast page for <paramref name="activeLab"/>.</summary>
    public static bool Enabled(LabSettings labSettings, string? activeLab) =>
        activeLab is not null && labSettings.Labs.TryGetValue(activeLab, out var cfg) && cfg.EnableCashForecast;

    /// <summary>The old Forecasting Summary page, which Cash Forecast replaces lab by lab (plan Part 14).</summary>
    public static bool IsOldForecastPage(MenuItemVm item) =>
        string.Equals(item.ControllerName, "Prediction", StringComparison.OrdinalIgnoreCase)
        && string.Equals(item.ActionName, "ForecastingSummary", StringComparison.OrdinalIgnoreCase);

    /// <summary>The menu for the active lab: Cash Forecast only when it is on, the old page only while it is not retired.</summary>
    public static List<MenuItemVm> ForLab(List<MenuItemVm> menu, LabSettings labSettings, string? activeLab)
    {
        var retired = activeLab is not null && labSettings.Labs.TryGetValue(activeLab, out var cfg) && cfg.ForecastingSummaryRetired;
        return Filter(menu, Enabled(labSettings, activeLab), retired);
    }

    /// <summary>
    /// The menu without the forecast page when it is off for the active lab, and without the old Forecasting
    /// Summary when that is retired there. Returns copies: the menu tree is cached and shared between requests,
    /// so it is never changed in place. A group left with no children and no link of its own is dropped.
    /// </summary>
    public static List<MenuItemVm> Filter(List<MenuItemVm> menu, bool forecastEnabled, bool oldPageRetired = false)
    {
        bool Hidden(MenuItemVm m) => (!forecastEnabled && IsForecastPage(m)) || (oldPageRetired && IsOldForecastPage(m));
        if (!menu.Any(m => Hidden(m) || m.Children.Any(Hidden))) return menu;
        var result = new List<MenuItemVm>(menu.Count);
        foreach (var m in menu)
        {
            if (Hidden(m)) continue;
            if (!m.Children.Any(Hidden)) { result.Add(m); continue; }
            var children = m.Children.Where(c => !Hidden(c)).ToList();
            if (children.Count == 0 && !m.HasLink) continue;
            result.Add(Copy(m, children));
        }
        return result;
    }

    private static MenuItemVm Copy(MenuItemVm m, List<MenuItemVm> children) => new()
    {
        MenuItemId = m.MenuItemId, ParentMenuItemId = m.ParentMenuItemId, MenuName = m.MenuName,
        ControllerName = m.ControllerName, ActionName = m.ActionName, AreaName = m.AreaName,
        IconClass = m.IconClass, IconImagePath = m.IconImagePath, MenuOrder = m.MenuOrder,
        IsDisabled = m.IsDisabled, Children = children,
    };
}
