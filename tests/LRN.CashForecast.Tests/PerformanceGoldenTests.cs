using System.Text.Json;
using LRN.CashForecast;
using Xunit;

namespace LRN.CashForecast.Tests;

/// <summary>Part 5: the 8 golden performance views (each dimension alone, clinic × panel, payer × CPT).</summary>
[Collection("golden")]
public class PerformanceGoldenTests(GoldenFixture g)
{
    private static readonly Dictionary<string, Func<PerformanceRow, object?>> Fields = new()
    {
        ["value"] = r => r.Value, ["by_value"] = r => r.ByValue, ["units"] = r => r.Units, ["expected"] = r => r.Expected,
        ["collected"] = r => r.Collected, ["matured_units"] = r => r.MaturedUnits, ["matured_expected"] = r => r.MaturedExpected,
        ["matured_collected"] = r => r.MaturedCollected, ["paid_pct_of_expected"] = r => r.PaidPctOfExpected,
        ["paid_units_pct"] = r => r.PaidUnitsPct, ["yield_when_paid"] = r => r.YieldWhenPaid,
        ["median_days_to_pay"] = r => r.MedianDaysToPay, ["closed_unpaid_pct"] = r => r.ClosedUnpaidPct,
        ["benchmark_collected"] = r => r.BenchmarkCollected, ["benchmark_pct"] = r => r.BenchmarkPct, ["index"] = r => r.Index,
        ["rating"] = r => r.Rating, ["open_units"] = r => r.OpenUnits, ["open_expected"] = r => r.OpenExpected,
        ["open_collectible"] = r => r.OpenCollectible, ["open_not_collectible"] = r => r.OpenNotCollectible,
        ["forecast_open_claims"] = r => r.ForecastOpenClaims, ["forecast_unbilled"] = r => r.ForecastUnbilled,
        ["forecast_13w"] = r => r.Forecast13w, ["forecast_share"] = r => r.ForecastShare,
    };

    public static TheoryData<string> Views => new() { "sales_rep|", "clinic|", "referring_provider|", "payer|", "panel|", "cpt|", "clinic|panel", "payer|cpt" };

    [Theory]
    [MemberData(nameof(Views))]
    public void View_matches_golden(string view)
    {
        var parts = view.Split('|');
        var by = parts[1].Length == 0 ? null : parts[1];
        var R = ForecastEngine.Run(g.Std.Claims, g.AsOf, g.Params);
        var got = PerformanceEngine.Performance(g.Std.Claims, R, parts[0], by, g.Lines.Lines).Rows;
        var exp = g.Expected.GetProperty("performance").GetProperty(view).EnumerateArray().ToList();
        Assert.Equal(exp.Count, got.Count);

        var d = new Diffs();
        for (int i = 0; i < exp.Count; i++)
            foreach (var prop in exp[i].EnumerateObject())
            {
                var path = $"{view}[{i}].{prop.Name}";
                if (!Fields.TryGetValue(prop.Name, out var get)) { d.Eq("missing field", "", path); continue; }
                var a = get(got[i]);
                var v = prop.Value;
                switch (v.ValueKind)
                {
                    case JsonValueKind.Null: d.Eq(a, null, path); break;
                    case JsonValueKind.String: d.Eq(a as string, v.GetString(), path); break;
                    case JsonValueKind.Number:
                        d.Six(a is null ? null : Convert.ToDouble(a, System.Globalization.CultureInfo.InvariantCulture), v, path);
                        break;
                    default: d.Eq("unexpected json kind", v.ValueKind.ToString(), path); break;
                }
            }
        d.AssertNone();
    }

    [Theory]
    [InlineData("clinic", null)]
    [InlineData("payer", "cpt")]
    [InlineData("sales_rep", "panel")]
    public void Rows_add_up_to_the_13_week_forecast(string dim, string? by)
    {
        var R = ForecastEngine.Run(g.Std.Claims, g.AsOf, g.Params);
        var rows = PerformanceEngine.Performance(g.Std.Claims, R, dim, by, g.Lines.Lines).Rows;
        Assert.Equal(R.Totals.Total, rows.Sum(r => r.Forecast13w), 4);
    }

    [Fact]
    public void Built_in_weak_performers_are_found()
    {
        var R = ForecastEngine.Run(g.Std.Claims, g.AsOf, g.Params);
        double Index(string dim, string value) =>
            PerformanceEngine.Performance(g.Std.Claims, R, dim, null, g.Lines.Lines).Rows.Single(r => r.Value == value).Index!.Value;

        Assert.Equal(0.54, Math.Round(Index("clinic", "Lakeside Urgent Care"), 2));   // spec values
        Assert.Equal(0.20, Math.Round(Index("referring_provider", "Dr. Harlan Voss"), 2));
        Assert.Equal(0.81, Math.Round(Index("sales_rep", "R. Patel"), 2));
        Assert.Equal(0.44, Math.Round(Index("panel", "Wound Panel"), 2));
    }

    [Fact]
    public void Commercial_Health_B_on_87798_is_its_weakest_cpt()
    {
        // Spec: "... and Commercial Health B on CPT 87798" is a built-in weak performer.
        var R = ForecastEngine.Run(g.Std.Claims, g.AsOf, g.Params);
        var rows = PerformanceEngine.Performance(g.Std.Claims, R, "payer", "cpt", g.Lines.Lines).Rows
            .Where(r => r.Value == "Commercial Health B" && r.Rating != Ratings.TooFew).ToList();
        var worst = rows.MinBy(r => r.Index!.Value)!;
        Assert.Equal("87798", worst.ByValue);
        Assert.Equal(Ratings.Below, worst.Rating);
        Assert.Equal(0.19, Math.Round(worst.Index!.Value, 2));
    }

    [Theory]
    [InlineData("test_category", null)]
    [InlineData("test_category", "payer")]
    [InlineData("cpt", "clinic")]
    public void Views_outside_the_golden_set_add_up_too(string dim, string? by)
    {
        // The spec lists test category as a view; the golden file has no test_category view, so check the invariant.
        var R = ForecastEngine.Run(g.Std.Claims, g.AsOf, g.Params);
        var rows = PerformanceEngine.Performance(g.Std.Claims, R, dim, by, g.Lines.Lines).Rows;
        Assert.NotEmpty(rows);
        Assert.Equal(R.Totals.Total, rows.Sum(r => r.Forecast13w), 4);
    }

    [Fact]
    public void Blank_as_of_falls_back_to_the_latest_dos_or_payment_date()
    {
        var latest = g.Std.Claims.SelectMany(c => c.PaymentDate is { } p ? new[] { c.Dos, p } : new[] { c.Dos }).Max();
        Assert.Equal(latest, ForecastEngine.LastDataDate(g.Std.Claims));
    }

    [Fact]
    public void Unknown_dimension_is_rejected()
    {
        var R = ForecastEngine.Run(g.Std.Claims, g.AsOf, g.Params);
        Assert.Throws<ArgumentException>(() => PerformanceEngine.Performance(g.Std.Claims, R, "region"));
    }
}
