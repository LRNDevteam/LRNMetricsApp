using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LabMetricsDashboard.Controllers;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Models.Menu;
using LabMetricsDashboard.Services.CashForecast;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace LabMetricsDashboard.Tests;

/// <summary>
/// Plan Part 14: Forecasting Summary is retired lab by lab — EnableForcast off while EnableCashForecast is on.
/// Every other lab must keep the page exactly as it was.
/// </summary>
public class ForecastingSummaryRetirementTests
{
    private static LabSettings Labs() => new()
    {
        Labs = new Dictionary<string, LabCsvConfig>
        {
            ["OldOnly"] = new() { EnableForcast = true },
            ["Both"]    = new() { EnableForcast = true, EnableCashForecast = true },
            ["Retired"] = new() { EnableCashForecast = true },
            ["Neither"] = new(),
        }
    };

    private static List<MenuItemVm> Menu() =>
    [
        new() { MenuItemId = 11, MenuName = "Analytics", Children =
        [
            new() { MenuItemId = 12, MenuName = "Prediction Analysis", ControllerName = "Prediction", ActionName = "Index" },
            new() { MenuItemId = 13, MenuName = "Forecasting Summary", ControllerName = "Prediction", ActionName = "ForecastingSummary" },
            new() { MenuItemId = 99, MenuName = "Cash Forecast", ControllerName = "CashForecast", ActionName = "Index" },
        ] },
    ];

    [Theory]
    [InlineData("OldOnly", "12,13")]
    [InlineData("Both", "12,13,99")]
    [InlineData("Retired", "12,99")]
    [InlineData("Neither", "12,13")]
    [InlineData(null, "12,13")]
    public void Menu_follows_the_lab(string? lab, string expected)
    {
        var menu = Menu();

        var shown = CashForecastMenu.ForLab(menu, Labs(), lab);

        Assert.Equal(expected, string.Join(",", shown.Single().Children.Select(c => c.MenuItemId)));
        Assert.Equal(3, menu.Single().Children.Count); // the cached tree is untouched
    }

    // The services are only used past the flag checks, so a retired or disabled lab never reaches them.
    private static PredictionController Controller() =>
        new(Labs(), null!, null!, null!, null!, null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

    [Fact]
    public async Task Old_page_and_export_open_Cash_Forecast_for_a_retired_lab()
    {
        var page = await Controller().ForecastingSummary("Retired", null, null, null, null);
        var export = await Controller().ExportForecastingExcel("Retired", null, null, null, null);

        foreach (var result in new[] { page, export })
        {
            var redirect = Assert.IsType<RedirectToActionResult>(result);
            Assert.Equal("CashForecast", redirect.ControllerName);
            Assert.Equal("Index", redirect.ActionName);
            Assert.Equal("Retired", redirect.RouteValues!["lab"]);
            Assert.False(redirect.Permanent); // reversible: browsers must not cache it
        }
    }

    [Fact]
    public async Task A_lab_with_neither_page_still_gets_the_not_enabled_message()
    {
        var result = await Controller().ForecastingSummary("Neither", null, null, null, null);

        var vm = Assert.IsType<ForecastingSummaryViewModel>(Assert.IsType<ViewResult>(result).Model);
        Assert.False(vm.PredictionAvailable);
    }

    // The real views. The harness prints no hrefs (no route table), so these check what the user reads.
    [Theory]
    [InlineData("OldOnly", true, false)]
    [InlineData("Both", true, false)]
    [InlineData("Neither", true, false)]
    [InlineData("Retired", false, true)]
    public async Task Prediction_Analysis_card_offers_the_page_the_lab_uses(string lab, bool old, bool cash)
    {
        var html = await ReportSnapshotViewRenderTests.RenderAsync("~/Views/Prediction/Index.cshtml",
            new PredictionAnalysisViewModel { SelectedLab = lab, AvailableLabs = [lab], PredictionAvailable = true, ResolvedFilePath = "sample.xlsx" },
            context: null, mainPage: false, controller: "Prediction", labs: Labs());

        Assert.Equal(old, html.Contains("Open Forecasting Summary"));
        Assert.Equal(cash, html.Contains("Open Cash Forecast"));
        Assert.DoesNotContain("ForecastingSummaryRetired", html); // the condition is code, not page text
    }

    [Theory]
    [InlineData("OldOnly", true, false)]
    [InlineData("Both", true, true)]
    [InlineData("Neither", true, false)] // greyed out, as before
    [InlineData("Retired", false, true)]
    public async Task Fallback_menu_follows_the_lab(string lab, bool old, bool cash)
    {
        var html = await ReportSnapshotViewRenderTests.RenderAsync("~/Views/Shared/_StaticMenuFallback.cshtml", new object(),
            context: null, setup: v => v["SelectedLab"] = lab, mainPage: false, controller: "Prediction", labs: Labs());

        Assert.Equal(old, html.Contains("Forecasting Summary"));
        Assert.Equal(cash, html.Contains("Cash Forecast"));
        Assert.DoesNotContain("greyed-out", html);
    }
}
