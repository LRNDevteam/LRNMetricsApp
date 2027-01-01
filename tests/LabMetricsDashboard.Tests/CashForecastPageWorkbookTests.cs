using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClosedXML.Excel;
using LabMetricsDashboard.Services.CashForecast;
using LRN.CashForecast;
using LRN.CashForecast.Views;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static LRN.CashForecast.CashForecastConstants;

namespace LabMetricsDashboard.Tests;

/// <summary>
/// The page's one download, Excel for the entire page: every tab as a sheet, in tab order, with the page's checks; and the
/// optional AI key insights for each tab, which get aggregates only.
/// </summary>
public class CashForecastPageWorkbookTests
{
    private static readonly DateOnly A = new(2026, 12, 17);
    private int _n;

    private StdClaim C(string payer, int daysAgo, double expected, double paid = 0, bool nc = false, string ws = "NONE", string cat = "UTI") => new()
    {
        Id = $"CLM-{++_n:00000}", Payer = payer, Type = "insurance", Dos = A.AddDays(-daysAgo), Submitted = true, SubmittedDate = A.AddDays(-daysAgo + 3),
        Status = paid > 0 ? "PAID" : "OPEN", ExpectedAmount = expected, InsPaid = paid,
        PaymentDate = paid > 0 ? A.AddDays(-(daysAgo - 21)) : null,
        TestCategory = cat, WorkStatus = ws, SalesRep = NotSet, Clinic = NotSet, ReferringProvider = NotSet, Panel = cat, NotCredentialed = nc,
    };

    private List<StdClaim> Data()
    {
        var list = new List<StdClaim>();
        for (int d = 1; d <= 400; d += 2)
        {
            list.Add(C("Aetna", d, 100, d > 30 ? 90 : 0));
            list.Add(C("Cigna", d, 80, d > 45 ? 60 : 0, cat: d % 4 == 1 ? "Tox" : "UTI"));
            list.Add(C("Carelon", d, 120, d > 30 ? 110 : 0, nc: true));
            if (d % 10 == 1) list.Add(C("Aetna", d, 100, ws: "DENIAL_WORKING"));
        }
        return list;
    }

    private static ForecastParams Params() => new() { MinClaimsOwnPattern = 50, MinPaidForYield = 5, MinExposure = 5 };

    private (CashForecastWorkbookData Data, ForecastView View, ForecastSheetsView Sheets, List<BacktestView> Bts) Build(bool claims = false)
    {
        var all = Data();
        var lab = new PreparedLab
        {
            Lab = "T", Config = new LabForecastConfig { NotCredentialedPayers = ["carelon"] }, BaseParams = Params(), Claims = all,
            Lines = new Dictionary<string, List<StdLine>>(), ClaimIssues = new Dictionary<string, int>(), LineIssues = new Dictionary<string, int>(),
            Checks = [], DefaultAsOf = A, AsOfFromData = false, LastDataDate = A, FirstDos = all.Min(c => c.Dos), Dimensions = ["payer"],
        };
        var run = ForecastEngine.Run(all, A, Params());
        var view = ForecastQueries.Forecast(lab, run);
        var credentialed = ForecastSheets.AllCredentialed(all);
        var impact = ForecastSheets.Impact(lab, run, ForecastEngine.Run(credentialed, A, Params()),
            [ForecastEngine.Backtest(credentialed, A.AddDays(-91), Params())]);
        var sheets = ForecastSheets.Build(lab, run, impact);
        var bts = new List<BacktestView>
        {
            ForecastQueries.Backtest(ForecastEngine.Backtest(all, A.AddDays(-91), Params()), A),
            ForecastQueries.Backtest(ForecastEngine.Backtest(all, A.AddDays(-182), Params()), A),
        };
        var data = new CashForecastWorkbookData(view, 1, false, DateTime.UtcNow, DateTime.UtcNow, [], bts[0], null, null, null,
            claims ? run.Detail : null, bts[1], null, sheets);
        return (data, view, sheets, bts);
    }

    private static XLWorkbook Open(byte[] bytes) => new(new MemoryStream(bytes));

    [Fact]
    public void The_workbook_has_every_tab_of_the_page_in_tab_order()
    {
        using var wb = Open(CashForecastExport.Workbook(Build().Data));
        Assert.Equal(
            new[] { "Summary", "Weekly", "By insurer group", "Open claims", "Insurers that do not pay", "Payment patterns", "Back-test",
                "Not yet billed", "Weekly rates", "Payment chance", "Not credentialed", "Monthly trend", "Assumptions", "How it works" },
            wb.Worksheets.Select(w => w.Name).ToArray());
    }

    [Fact]
    public void Claim_detail_is_only_in_the_workbook_of_a_user_allowed_claim_level_data()
    {
        using var wb = Open(CashForecastExport.Workbook(Build(claims: true).Data));
        var names = wb.Worksheets.Select(w => w.Name).ToList();
        Assert.Equal(names.IndexOf("Payment chance") + 1, names.IndexOf("Claim detail"));
    }

    [Fact]
    public void Back_test_sheet_holds_both_dates()
    {
        var b = Build();
        using var wb = Open(CashForecastExport.Workbook(b.Data));
        var text = string.Join("|", wb.Worksheet("Back-test").CellsUsed().Select(c => c.GetString()));
        Assert.Contains("Forecast made on " + b.Bts[0].Result.AsOf.ToString("MM/dd/yyyy"), text);
        Assert.Contains("Forecast made on " + b.Bts[1].Result.AsOf.ToString("MM/dd/yyyy"), text);
    }

    [Fact]
    public void How_it_works_checks_all_match()
    {
        var b = Build();
        Assert.All(CashForecastExport.Checks(b.View, b.Sheets.NotYetBilled), c => Assert.Equal(c.Right, c.Left, 2));
        using var wb = Open(CashForecastExport.Workbook(b.Data));
        var results = wb.Worksheet("How it works").CellsUsed().Select(c => c.GetString()).Where(s => s is "Match" or "Different").ToList();
        Assert.Equal(4, results.Count);
        Assert.All(results, r => Assert.Equal("Match", r));
    }

    [Fact]
    public void Weekly_rates_sheet_has_a_row_per_group_and_the_all_payer_row()
    {
        var b = Build();
        using var wb = Open(CashForecastExport.Workbook(b.Data));
        var ws = wb.Worksheet("Weekly rates");
        Assert.Equal("Payer group", ws.Cell(4, 1).GetString());
        Assert.Equal(b.View.AgeBuckets.Count + 1, ws.Row(4).CellsUsed().Count());
        var groups = Enumerable.Range(5, b.View.PaymentPatterns.Count + 1).Select(r => ws.Cell(r, 1).GetString()).ToList();
        Assert.Equal(b.View.PaymentPatterns.Select(p => p.Group).Append("All payers (used when a group has too few unpaid weeks)"), groups);
        Assert.Equal(b.View.PaymentPatterns[0].WeeklyRateByAgeBucket[2], ws.Cell(5, 4).GetDouble(), 10);
    }

    [Fact]
    public void Summary_notes_use_full_dollar_amounts_and_name_the_not_credentialed_payer()
    {
        var b = Build();
        var notes = CashForecastExport.SummaryNotes(b.Data);
        Assert.Contains(notes, n => n.Contains("carelon", StringComparison.OrdinalIgnoreCase) && n.Contains("Not Credentialed"));
        Assert.All(notes, n => Assert.DoesNotMatch(@"\$\d+(\.\d+)?[KM]\b", n));
        Assert.Contains(notes, n => n.Contains(b.View.Cards.ActualWeeklyAverage.ToString("C0", System.Globalization.CultureInfo.GetCultureInfo("en-US"))));
    }

    [Fact]
    public void Weekly_sheet_shows_not_credentialed_deposits_apart()
    {
        using var wb = Open(CashForecastExport.Workbook(Build().Data));
        Assert.Contains(wb.Worksheet("Weekly").CellsUsed(), c => c.GetString() == "Not credentialed (not in the forecast)");
    }

    // ------------------------------------------------------------------ AI key insights

    [Theory]
    [InlineData("forecast", "back_tests")]
    [InlineData("nyb", "recent_weeks")]
    [InlineData("rates", "all_payers_weekly_rate_by_age")]
    [InlineData("claims", "by_forecast_class")]
    [InlineData("nc", "forecast_if_treated_as_normal_payers")]
    [InlineData("trend", "collected_share")]
    [InlineData("how", "checks")]
    public void Ai_tab_facts_are_aggregates_only_with_no_claim_ids(string tab, string expectedKey)
    {
        var b = Build();
        var json = CashForecastAi.TabFacts(tab, new CashForecastAiInput(b.View, b.Sheets, b.Bts, null)).ToJsonString();
        Assert.DoesNotContain("CLM-", json);
        Assert.Contains("\"forecast_total\":" + Math.Round(b.View.Cards.Total, 0).ToString(System.Globalization.CultureInfo.InvariantCulture), json);
        Assert.Contains("\"" + expectedKey + "\"", json);
    }

    [Fact]
    public void Ai_how_it_works_facts_show_every_check_matching()
    {
        var b = Build();
        var checks = CashForecastAi.TabFacts("how", new CashForecastAiInput(b.View, b.Sheets, b.Bts, null))["checks"]!.AsArray();
        Assert.Equal(4, checks.Count);
        Assert.All(checks, c => Assert.True(c!["match"]!.GetValue<bool>()));
    }

    [Fact]
    public void Ai_tab_names_are_checked_and_performance_needs_its_view()
    {
        Assert.Equal("nyb", CashForecastAi.TabKey(" NYB "));
        Assert.Throws<CashForecastRequestException>(() => CashForecastAi.TabKey("payroll"));
        var b = Build();
        Assert.Throws<CashForecastRequestException>(() => CashForecastAi.TabFacts("performance", new CashForecastAiInput(b.View, b.Sheets, b.Bts, null)));
    }

    [Fact]
    public void Ai_answer_is_parsed_blank_items_dropped_and_unknown_tones_made_info()
    {
        var s = CashForecastAi.Parse("rates", """
            { "headline": " Aetna pays fastest ", "insights": [
                { "title": "Fast payer", "detail": "Aetna pays 90% by week 13.", "tone": "GOOD" },
                { "title": " ", "detail": "", "tone": "info" },
                { "title": "Odd tone", "detail": "x", "tone": "celebrate" } ],
              "confidence": "none", "confidence_reason": "" }
            """, "gpt-5-mini");
        Assert.Equal("rates", s.Tab);
        Assert.Equal("Aetna pays fastest", s.Headline);
        Assert.Equal(2, s.Insights.Count);
        Assert.Equal("good", s.Insights[0].Tone);
        Assert.Equal("info", s.Insights[1].Tone);
        Assert.Equal("none", s.Confidence);
    }

    [Fact]
    public void Ai_summary_is_off_unless_switched_on_with_an_endpoint()
    {
        IConfiguration Cfg(params (string, string?)[] kv) => new ConfigurationBuilder()
            .AddInMemoryCollection(kv.Select(x => new KeyValuePair<string, string?>(x.Item1, x.Item2))).Build();
        var cache = new MemoryCache(new MemoryCacheOptions());
        Assert.False(new CashForecastAi(Cfg(), cache, NullLogger<CashForecastAi>.Instance).Enabled);
        Assert.False(new CashForecastAi(Cfg((CashForecastAi.EnabledKey, "true")), cache, NullLogger<CashForecastAi>.Instance).Enabled);
        Assert.True(new CashForecastAi(Cfg((CashForecastAi.EnabledKey, "true"), ("Foundry:AzureOpenAiEndpoint", "https://x.openai.azure.com")),
            cache, NullLogger<CashForecastAi>.Instance).Enabled);
    }
}
