using System.Text.Json;
using LRN.CashForecast;
using LRN.CashForecast.Views;
using Xunit;
using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast.Tests;

/// <summary>Part 9: what the API endpoints return (ForecastQueries on a PreparedLab) reproduces the golden numbers.</summary>
[Collection("golden")]
public class ForecastQueriesTests(GoldenFixture g)
{
    private PreparedLab Lab() => PreparedLab.Create("Sample",
        CsvTable.ReadFile(Golden.Path("sample_claims.csv")), CsvTable.ReadFile(Golden.Path("sample_lines.csv")), g.Config);

    private static double D(JsonElement e, string name) => e.GetProperty(name).GetDouble();

    [Fact]
    public void Prepared_lab_matches_the_standardiser()
    {
        var lab = Lab();
        Assert.Equal(g.Std.Claims.Count, lab.Claims.Count);
        Assert.Equal(g.AsOf, lab.DefaultAsOf);
        Assert.False(lab.AsOfFromData);
        Assert.Equal(g.Std.Issues.GetValueOrDefault(Standardiser.IssuePaidNoDate), lab.ClaimIssues.GetValueOrDefault(Standardiser.IssuePaidNoDate));
        Assert.Equal(Dimensions, lab.Dimensions);
    }

    [Fact]
    public void Prepared_lab_without_as_of_uses_the_last_data_date()
    {
        var cfg = LabForecastConfig.Parse(g.Config.ToJson());
        cfg.AsOf = null;
        var lab = PreparedLab.Create("Sample", CsvTable.ReadFile(Golden.Path("sample_claims.csv")), [], cfg);
        Assert.True(lab.AsOfFromData);
        Assert.Equal(ForecastEngine.LastDataDate(lab.Claims), lab.DefaultAsOf);
        Assert.DoesNotContain("cpt", lab.Dimensions);
        Assert.False(lab.ClaimIssues.ContainsKey(Standardiser.IssueFutureDated));
    }

    /// <summary>PNC had 8 check dates in 2049: the blank as-of became 12/31/2049 and the whole forecast $0.</summary>
    [Fact]
    public void Dates_after_today_are_ignored_for_the_as_of()
    {
        var cfg = LabForecastConfig.Parse(g.Config.ToJson());
        cfg.AsOf = null;
        var rows = CsvTable.ReadFile(Golden.Path("sample_claims.csv"));
        var all = PreparedLab.Create("Sample", rows, [], cfg);
        var today = all.DefaultAsOf.AddDays(-30);               // "today" before the last dates in the data

        var lab = PreparedLab.Create("Sample", rows, [], cfg, today: today);
        var later = ForecastEngine.FutureDated(lab.Claims, today);
        Assert.True(later > 0);
        Assert.True(lab.DefaultAsOf <= today);
        Assert.Equal(lab.Claims.SelectMany(c => new[] { c.Dos, c.PaymentDate ?? DateOnly.MinValue }).Where(d => d <= today).Max(), lab.DefaultAsOf);
        Assert.Equal(later, lab.ClaimIssues[Standardiser.IssueFutureDated]);
        Assert.Equal(later, lab.FutureDatedClaims);

        // A configured as-of is used as it is, and no issue is listed.
        var fixedLab = PreparedLab.Create("Sample", rows, [], g.Config, today: today);
        Assert.Equal(g.AsOf, fixedLab.DefaultAsOf);
        Assert.False(fixedLab.ClaimIssues.ContainsKey(Standardiser.IssueFutureDated));
    }

    [Fact]
    public void Prepared_lab_refuses_an_invalid_config_or_no_claims()
    {
        var bad = LabForecastConfig.Parse("""{"status_map":{"Paid":"paid"}}""");
        Assert.Throws<InvalidOperationException>(() => PreparedLab.Create("x", CsvTable.ReadFile(Golden.Path("sample_claims.csv")), [], bad));
        Assert.Throws<InvalidOperationException>(() => PreparedLab.Create("x", [], [], g.Config));
    }

    [Fact]
    public void Dimensions_skip_columns_that_are_never_set()
    {
        var claims = new List<StdClaim>
        {
            new() { Id = "1", Payer = "Aetna", Type = "insurance", Dos = new(2026, 1, 1), Submitted = true, Status = "OPEN", ExpectedAmount = 1, InsPaid = 0,
                TestCategory = DefaultTestCategory, WorkStatus = "NONE", SalesRep = NotSet, Clinic = "C1", ReferringProvider = NotSet, Panel = NotSet },
        };
        Assert.Equal(["clinic", "payer"], PreparedLab.AvailableDimensions(claims, null));
    }

    [Fact]
    public void Forecast_view_cards_match_golden()
    {
        var lab = Lab();
        var R = ForecastEngine.Run(lab.Claims, lab.DefaultAsOf, lab.BaseParams);
        var v = ForecastQueries.Forecast(lab, R);
        var live = g.Expected.GetProperty("live");
        var weekly = live.GetProperty("weekly").EnumerateArray().ToList();
        var d = new Diffs();

        d.Near(v.Cards.Total, D(live.GetProperty("totals"), "total"), 0.006, "cards.total");
        d.Near(v.Cards.Total, 128201.63, 0.006, "cards.total (spec)");
        d.Near(v.Cards.Next4w, weekly.Take(4).Sum(w => D(w, "total")), 0.03, "cards.next4w");
        d.Near(v.Cards.FromBilledClaims, weekly.Sum(w => D(w, "open_claims") + D(w, "denials_working") + D(w, "paid_not_posted")), 0.1, "cards.fromBilled");
        d.Near(v.Cards.Total - v.Cards.FromBilledClaims, 14188.26 + 97398.87, 0.02, "cards: total less billed = streams B + C");
        d.Near(v.Cards.WeeklyAverage, v.Cards.Total / 13, 1e-9, "cards.weeklyAverage");
        d.Eq(v.Cards.Weeks, 13, "cards.weeks");
        d.Eq(v.Cards.Next4wTo, weekly[3].GetProperty("week_ending").GetString() is { } s ? DateOnly.Parse(s, System.Globalization.CultureInfo.InvariantCulture) : default, "cards.next4wTo");

        var classes = live.GetProperty("open_claim_classes").EnumerateArray().ToList();
        var excluded = classes.Where(c => c.GetProperty("forecast_class").GetString()!.StartsWith("Excluded", StringComparison.Ordinal)).ToList();
        d.Near(v.Cards.NoValueExpected, excluded.Sum(c => D(c, "expected")), 0.05, "cards.noValueExpected");
        d.Eq(v.Cards.NoValueClaims, excluded.Sum(c => c.GetProperty("claims").GetInt32()), "cards.noValueClaims");
        d.Eq(v.Cards.OpenClaims, classes.Sum(c => c.GetProperty("claims").GetInt32()), "cards.openClaims");

        // The last 13 weeks of actual deposits end on as-of, one week apart.
        d.Eq(v.ActualLast13Weeks.Count, 13, "actual.count");
        d.Eq(v.ActualLast13Weeks[^1].WeekEnding, lab.DefaultAsOf, "actual.last");
        d.Near(v.Cards.ActualWeeklyAverage, v.ActualLast13Weeks.Average(a => a.Total), 1e-6, "cards.actualAverage");
        d.AssertNone();
    }

    [Fact]
    public void By_payer_group_adds_up_to_the_forecast()
    {
        var lab = Lab();
        var R = ForecastEngine.Run(lab.Claims, lab.DefaultAsOf, lab.BaseParams);
        var groups = ForecastQueries.ByPayerGroup(R);
        // As in the reference, the group table has open claims, denials being worked and new billings;
        // recent DOS not yet billed (stream B) and paid-not-posted are not split by group.
        Assert.Equal(R.Totals.Total - R.Weekly.Sum(w => w.RecentNotBilled) - R.Weekly.Sum(w => w.PaidNotPosted), groups.Sum(x => x.Total), 4);
        Assert.Equal(114013.37, groups.Sum(x => x.Total), 2);
        Assert.Equal(R.Detail.Count(x => x.ForecastClass == Classes[ClassInForecast]), groups.Sum(x => x.OpenClaimsInForecast));
        Assert.True(groups.Zip(groups.Skip(1)).All(p => p.First.Total >= p.Second.Total));
        Assert.DoesNotContain(groups, x => x.Group == NonPayingGroup && x.Total == 0 && x.OpenClaimsInForecast == 0);
    }

    [Fact]
    public void Default_backtest_is_91_days_back_and_matches_golden()
    {
        var lab = Lab();
        var e = g.Expected.GetProperty("backtest");
        var past = lab.DefaultAsOf.AddDays(-91);
        Assert.Equal(e.GetProperty("as_of").GetString(), DateUtil.Iso(past));
        var v = ForecastQueries.Backtest(ForecastEngine.Backtest(lab.Claims, past, lab.BaseParams), lab.DefaultAsOf);
        Assert.Equal(110931.08, v.Result.ForecastTotal, 2);
        Assert.Equal(121765.33, v.Result.ActualTotal, 2);
        Assert.Equal(13, v.CompleteWeeks);

        // A back-test whose weeks run past the data date says how many weeks are complete.
        var late = ForecastQueries.Backtest(ForecastEngine.Backtest(lab.Claims, lab.DefaultAsOf.AddDays(-28), lab.BaseParams), lab.DefaultAsOf);
        Assert.Equal(4, late.CompleteWeeks);
    }

    public static TheoryData<string> Views => new() { "sales_rep|", "clinic|", "referring_provider|", "payer|", "panel|", "cpt|", "clinic|panel", "payer|cpt" };

    [Theory]
    [MemberData(nameof(Views))]
    public void Performance_view_returns_every_golden_row_and_the_totals(string view)
    {
        var lab = Lab();
        var parts = view.Split('|');
        var by = parts[1].Length == 0 ? null : parts[1];
        var R = ForecastEngine.Run(lab.Claims, lab.DefaultAsOf, lab.BaseParams);
        var q = new PerformanceQuery(parts[0], by, Limit: 100000);
        Assert.Null(ForecastQueries.Validate(lab, q));
        var v = ForecastQueries.Performance(PerformanceEngine.Performance(lab.Claims, R, parts[0], by, lab.Lines), R.Params, q);

        var exp = g.Expected.GetProperty("performance").GetProperty(view).EnumerateArray().ToList();
        Assert.Equal(exp.Count, v.MatchingRows);
        Assert.Equal(exp.Count, v.Summary.Rows);
        Assert.Equal(128201.63, v.Summary.Forecast13w, 2);
        Assert.Equal(exp.Sum(r => D(r, "forecast_13w")), v.Rows.Sum(r => r.Forecast13w), 3);
        Assert.Equal(exp.Count(r => r.GetProperty("rating").GetString() == Ratings.Below), v.Summary.BelowCount);
        Assert.Equal(exp.Count(r => r.GetProperty("rating").GetString() == Ratings.Above), v.Summary.AboveCount);
        double me = exp.Sum(r => D(r, "matured_expected")), mc = exp.Sum(r => D(r, "matured_collected"));
        Assert.Equal(mc / me, v.Summary.PaidPctOfExpected!.Value, 6);
        var below = exp.Where(r => r.GetProperty("rating").GetString() == Ratings.Below).ToList();
        Assert.Equal(below.Sum(r => D(r, "benchmark_collected")) - below.Sum(r => D(r, "matured_collected")), v.Summary.BelowShortOfMix, 2);

        // Default sort: expected amount, largest first; every golden row is there.
        Assert.True(v.Rows.Zip(v.Rows.Skip(1)).All(p => p.First.Expected >= p.Second.Expected));
        var keys = exp.Select(r => r.GetProperty("value").GetString() + "\u0001" + (r.GetProperty("by_value").ValueKind == JsonValueKind.Null ? "" : r.GetProperty("by_value").GetString()))
            .OrderBy(x => x, StringComparer.Ordinal);
        Assert.Equal(keys, v.Rows.Select(r => r.Value + "\u0001" + (r.ByValue ?? "")).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void Performance_filters_and_sorts_like_the_reference()
    {
        var lab = Lab();
        var R = ForecastEngine.Run(lab.Claims, lab.DefaultAsOf, lab.BaseParams);
        var cur = PerformanceEngine.Performance(lab.Claims, R, "clinic", null, lab.Lines);

        var below = ForecastQueries.Performance(cur, R.Params, new PerformanceQuery("clinic", Show: Ratings.Below));
        Assert.All(below.Rows, r => Assert.Equal(Ratings.Below, r.Rating));
        Assert.Contains(below.Rows, r => r.Value == "Lakeside Urgent Care");
        Assert.Equal(cur.Rows.Count, below.Summary.Rows);   // the cards ignore the filters

        var low = ForecastQueries.Filter(cur.Rows, new PerformanceQuery("clinic", Sort: "index_low"));
        var withIndex = low.TakeWhile(r => r.Index is not null).ToList();
        Assert.True(withIndex.Zip(withIndex.Skip(1)).All(p => p.First.Index <= p.Second.Index));
        Assert.All(low.Skip(withIndex.Count), r => Assert.Null(r.Index));   // no index last

        var high = ForecastQueries.Filter(cur.Rows, new PerformanceQuery("clinic", Sort: "index_high"));
        Assert.Equal(withIndex.Max(r => r.Index), high[0].Index);

        var search = ForecastQueries.Filter(cur.Rows, new PerformanceQuery("clinic", Search: "LAKESIDE"));
        Assert.Equal("Lakeside Urgent Care", Assert.Single(search).Value);

        var threshold = cur.Rows.Max(r => r.MaturedUnits);
        var minN = ForecastQueries.Filter(cur.Rows, new PerformanceQuery("clinic", MinMatured: threshold));
        Assert.All(minN, r => Assert.True(r.MaturedUnits >= threshold));
        Assert.NotEmpty(minN);
        Assert.True(minN.Count < cur.Rows.Count);

        var limited = ForecastQueries.Performance(cur, R.Params, new PerformanceQuery("clinic", Limit: 3));
        Assert.Equal(3, limited.Rows.Count);
        Assert.Equal(cur.Rows.Count, limited.MatchingRows);

        var crossed = PerformanceEngine.Performance(lab.Claims, R, "payer", "cpt", lab.Lines);
        var byCpt = ForecastQueries.Filter(crossed.Rows, new PerformanceQuery("payer", "cpt", Search: "medicare"));
        Assert.NotEmpty(byCpt);
        Assert.All(byCpt, r => Assert.Contains("medicare", (r.Value + " " + r.ByValue).ToLowerInvariant()));
    }

    [Theory]
    [InlineData("zip_code", null, "all", "expected")]
    [InlineData("clinic", "clinic", "all", "expected")]
    [InlineData("clinic", "zip_code", "all", "expected")]
    [InlineData("clinic", null, "Great", "expected")]
    [InlineData("clinic", null, "all", "name")]
    public void Performance_requests_are_validated(string dim, string? by, string show, string sort)
    {
        var lab = Lab();
        Assert.NotNull(ForecastQueries.Validate(lab, new PerformanceQuery(dim, by, show, 0, null, sort)));
    }

    [Theory]
    [InlineData("clinic", "Lakeside Urgent Care", "payer,panel,cpt")]
    [InlineData("payer", null, "panel,cpt,sales_rep")]
    [InlineData("referring_provider", "Dr. Harlan Voss", "payer,panel,cpt")]
    public void Drill_follows_the_reference_rules(string dim, string? value, string expectedParts)
    {
        var lab = Lab();
        var R = ForecastEngine.Run(lab.Claims, lab.DefaultAsOf, lab.BaseParams);
        PerformanceResult Perf(string d, string? b) => PerformanceEngine.Performance(lab.Claims, R, d, b, lab.Lines);
        value ??= Perf(dim, null).Rows[0].Value;

        var drill = ForecastQueries.Drill(lab, dim, value, Perf)!;
        Assert.Equal(value, drill.Row.Value);
        Assert.NotEmpty(drill.Row.Monthly);
        Assert.Equal(expectedParts, string.Join(",", drill.Breakdowns.Select(b => b.By)));
        foreach (var part in drill.Breakdowns)
        {
            Assert.InRange(part.Rows.Count, 1, ForecastQueries.DrillRows);
            Assert.All(part.Rows, r => Assert.Equal(value, r.Value));
            var full = Perf(dim, part.By).Rows.Where(r => r.Value == value).Take(ForecastQueries.DrillRows).Select(r => r.ByValue);
            Assert.Equal(full, part.Rows.Select(r => r.ByValue));
        }
        if (dim == "clinic") Assert.Equal(0.54, Math.Round(drill.Row.Index!.Value, 2));
        Assert.Null(ForecastQueries.Drill(lab, dim, "No such value", Perf));
    }

    /// <summary>Part 11's acceptance: every view the Performance tab offers (each dimension alone and every breakdown) adds up to the 13-week total.</summary>
    [Fact]
    public void Rows_of_every_view_add_up_to_the_13_week_total()
    {
        var lab = Lab();
        var R = ForecastEngine.Run(lab.Claims, lab.DefaultAsOf, lab.BaseParams);
        var misses = new List<string>();
        int views = 0;
        foreach (var dim in lab.Dimensions)
            foreach (var by in new string?[] { null }.Concat(lab.Dimensions.Where(d => d != dim)))
            {
                var q = new PerformanceQuery(dim, by, Limit: int.MaxValue);
                Assert.Null(ForecastQueries.Validate(lab, q));
                var v = ForecastQueries.Performance(PerformanceEngine.Performance(lab.Claims, R, dim, by, lab.Lines), R.Params, q);
                views++;
                var rows = v.Rows.Sum(r => r.Forecast13w);
                if (Math.Abs(rows - R.Totals.Total) > 1e-4 || Math.Abs(v.Summary.Forecast13w - R.Totals.Total) > 1e-4)
                    misses.Add($"{dim}×{by ?? "-"}: rows {rows:F4}, summary {v.Summary.Forecast13w:F4}");
            }
        Assert.Equal(7 * 7, views);
        Assert.True(misses.Count == 0, string.Join("\n", misses));
    }

    [Fact]
    public void Sales_rep_drill_skips_itself_and_stops_at_three()
    {
        var lab = Lab();
        var R = ForecastEngine.Run(lab.Claims, lab.DefaultAsOf, lab.BaseParams);
        var drill = ForecastQueries.Drill(lab, "sales_rep", "R. Patel", (d, b) => PerformanceEngine.Performance(lab.Claims, R, d, b, lab.Lines))!;
        Assert.Equal("payer,panel,cpt", string.Join(",", drill.Breakdowns.Select(b => b.By)));
        Assert.Equal(0.81, Math.Round(drill.Row.Index!.Value, 2));
    }
}
