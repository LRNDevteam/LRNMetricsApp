using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast.Views;

// ---------------------------------------------------------------------- forecast tab

/// <summary>The forecast tab's headline cards (reference mount().render()).</summary>
/// <param name="Next4w">Forecast for the first four weeks.</param>
/// <param name="ActualWeeklyAverage">Average actual weekly insurance deposits over the 13 weeks up to as-of.</param>
/// <param name="FromBilledClaims">Open claims + denials being worked + paid not posted (stream A).</param>
/// <param name="NoValueExpected">Expected amount of open claims in an "Excluded" class.</param>
public sealed record ForecastCards(
    double Next4w, DateOnly Next4wFrom, DateOnly Next4wTo, int Weeks, double Total, double WeeklyAverage, double ActualWeeklyAverage,
    double FromBilledClaims, double FromBilledShare, double NoValueExpected, int NoValueClaims, double OpenExpected, int OpenClaims);

/// <summary>One row of "Where the forecast cash comes from" (by payer group).</summary>
public sealed record PayerGroupForecast(
    string Group, int OpenClaimsInForecast, double TheirExpected, double FromOpenClaims, double DenialsWorking, double NewBillings, double Total);

/// <summary>Everything the forecast tab shows for one run. Claim detail is left out (it is an export).</summary>
public sealed record ForecastView(
    string Lab, string? Client, DateOnly AsOf, bool AsOfIsDefault, DateOnly LastDataDate, IReadOnlyDictionary<string, object?> Params,
    ForecastCards Cards, IReadOnlyList<WeeklyForecast> Weekly, ForecastTotals Totals, IReadOnlyList<ActualWeek> ActualLast13Weeks,
    IReadOnlyList<PayerGroupForecast> ByPayerGroup, IReadOnlyList<ForecastClassTotal> OpenClaimClasses,
    IReadOnlyList<NonPayingPayer> NonPayingPayers, IReadOnlyList<PayerGroupPattern> PaymentPatterns, IReadOnlyList<string> AgeBuckets,
    IReadOnlyList<double> PooledRate, double YieldOverall, int YieldPaidClaims, bool YieldTooFewPaid, int ClaimsInHistory, int ClaimsBilled,
    IReadOnlyDictionary<string, int> ClaimIssues, IReadOnlyDictionary<string, int> LineIssues, IReadOnlyList<string> Dimensions,
    string AgingBasis = ForecastParams.AgingDos, int AgedFromDosFallback = 0, string ExpectedAmountMethod = LabForecastConfig.ExpectedHistoricalMode);

/// <param name="CompleteWeeks">Weeks that ended on or before the data date: fewer than all = the actual total is incomplete.</param>
public sealed record BacktestView(BacktestResult Result, DateOnly DataAsOf, int CompleteWeeks, int Weeks);

// ---------------------------------------------------------------------- performance tab

/// <summary>Filters of the performance table, as in the reference panel.</summary>
/// <param name="Show">"all" or a rating.</param>
/// <param name="Sort">expected, forecast, index_low, index_high or paid.</param>
/// <param name="Limit">Rows returned after filtering (the reference shows 300).</param>
public sealed record PerformanceQuery(string Dim, string? By = null, string Show = "all", int MinMatured = 0, string? Search = null,
    string Sort = "expected", int Limit = 300);

/// <summary>The KPI cards; computed over every row of the view, before filters (as the reference).</summary>
public sealed record PerformanceSummary(
    double? PaidPctOfExpected, int Rows, int AboveCount, double AboveExpected, int BelowCount, double BelowExpected,
    double BelowShortOfMix, double Forecast13w);

public sealed record PerformanceView(
    string Dimension, string? By, string Unit, double MaturityDays, double IndexGood, double IndexPoor, PerformanceSummary Summary,
    int MatchingRows, IReadOnlyList<PerformanceRow> Rows);

public sealed record DrillBreakdown(string By, IReadOnlyList<PerformanceRow> Rows);

/// <summary>One value's detail: its row (with the monthly trend) and up to three breakdowns.</summary>
public sealed record DrillView(string Dimension, string Value, PerformanceRow Row, IReadOnlyList<DrillBreakdown> Breakdowns);

/// <summary>
/// Turns engine results into what the forecast and performance tabs show: the reference UI's cards,
/// tables, filters and drill-down, computed server-side so the browser only renders.
/// </summary>
public static class ForecastQueries
{
    public const int DrillRows = 10, DrillParts = 3;
    public static readonly IReadOnlyList<string> Sorts = ["expected", "forecast", "index_low", "index_high", "paid"];
    public static readonly IReadOnlyList<string> Shows = ["all", Ratings.Above, Ratings.AsExpected, Ratings.Below, Ratings.TooFew, Ratings.NoBenchmark];
    private static readonly string[] DrillOrder = ["payer", "panel", "cpt", "sales_rep", "clinic", "referring_provider"];

    public static ForecastView Forecast(PreparedLab lab, ForecastRun R)
    {
        var wk = R.Weekly;
        double total = ForecastEngine.Sum(wk.Select(w => w.Total));
        double billed = ForecastEngine.Sum(wk.Select(w => w.OpenClaims)) + ForecastEngine.Sum(wk.Select(w => w.DenialsWorking))
            + ForecastEngine.Sum(wk.Select(w => w.PaidNotPosted));
        var hist = ForecastEngine.ActualWeekly(lab.Claims, R.AsOf, weeks: 0, back: 13);
        var exc = R.OpenClaimClasses.Where(x => IsExcluded(x.ForecastClass)).ToList();
        int nw = wk.Count;
        var cards = new ForecastCards(
            ForecastEngine.Sum(wk.Take(4).Select(w => w.Total)), wk.Count > 0 ? wk[0].WeekEnding : R.AsOf,
            wk.Count > 0 ? wk[Math.Min(3, nw - 1)].WeekEnding : R.AsOf, nw, total, nw > 0 ? total / nw : 0,
            hist.Count > 0 ? ForecastEngine.Sum(hist.Select(h => h.Total)) / hist.Count : 0,
            billed, total != 0 ? billed / total : 0,
            ForecastEngine.Sum(exc.Select(x => x.Expected)), exc.Sum(x => x.Claims),
            ForecastEngine.Sum(R.OpenClaimClasses.Select(x => x.Expected)), R.OpenClaimClasses.Sum(x => x.Claims));

        return new ForecastView(lab.Lab, lab.Config.Client, R.AsOf, R.AsOf == lab.DefaultAsOf, lab.LastDataDate, R.Params.ToDictionary(),
            cards, wk, R.Totals, hist, ByPayerGroup(R), R.OpenClaimClasses, R.NonpayingPayers, R.Groups, R.AgeBuckets, R.PooledRate,
            R.YieldOverall, R.YieldPaidClaims, R.YieldTooFewPaid, R.ClaimsInHistory, R.ClaimsBilled, lab.ClaimIssues, lab.LineIssues, lab.Dimensions,
            R.Params.AgingBasis, R.AgedFromDosFallback, lab.Config.ExpectedAmountMethodOrDefault);
    }

    /// <summary>Reference byG: open claims in forecast, denials being worked at their share, new billings at include_unbilled × volume_factor.</summary>
    public static IReadOnlyList<PayerGroupForecast> ByPayerGroup(ForecastRun R)
    {
        var P = R.Params;
        var order = new List<string>();
        var acc = new Dictionary<string, (int N, double Ea, double Open, double Den, double Nw)>(StringComparer.Ordinal);
        void Touch(string g) { if (!acc.ContainsKey(g)) { acc[g] = default; order.Add(g); } }

        foreach (var d in R.Detail)
        {
            Touch(d.Group);
            var a = acc[d.Group];
            if (d.ForecastClass == Classes[ClassInForecast]) { a.N++; a.Ea += d.ExpectedAmount; a.Open += ForecastEngine.Sum(d.Weekly); }
            if (d.ForecastClass == Classes[ClassDenialWorking]) a.Den += ForecastEngine.Sum(d.Weekly) * P.DenialWorkingShare;
            acc[d.Group] = a;
        }
        foreach (var r in R.RunRate)
        {
            Touch(r.Group);
            var a = acc[r.Group];
            a.Nw += ForecastEngine.Sum(r.Weekly) * P.IncludeUnbilled * P.VolumeFactor;
            acc[r.Group] = a;
        }
        return order
            .Select(g => { var a = acc[g]; return new PayerGroupForecast(g, a.N, a.Ea, a.Open, a.Den, a.Nw, a.Open + a.Den + a.Nw); })
            .Where(g => g.Total > 0 || g.OpenClaimsInForecast > 0)
            .OrderByDescending(g => g.Total)   // stable, as the reference sort
            .ToList();
    }

    public static BacktestView Backtest(BacktestResult B, DateOnly dataAsOf) =>
        new(B, dataAsOf, B.Weekly.Count(w => w.WeekEnding <= dataAsOf), B.Weekly.Count);

    /// <summary>Checks a performance request against the lab's dimensions; returns an error message or null.</summary>
    public static string? Validate(PreparedLab lab, PerformanceQuery q)
    {
        if (!lab.Dimensions.Contains(q.Dim)) return $"'{q.Dim}' is not a dimension of this lab's data. Use one of: {string.Join(", ", lab.Dimensions)}.";
        if (q.By is not null && (!lab.Dimensions.Contains(q.By) || q.By == q.Dim)) return $"'{q.By}' cannot break down '{q.Dim}'.";
        if (!Shows.Contains(q.Show)) return $"Show must be one of: {string.Join(", ", Shows)}.";
        if (!Sorts.Contains(q.Sort)) return $"Sort must be one of: {string.Join(", ", Sorts)}.";
        if (q.MinMatured < 0 || q.Limit < 1) return "MinMatured must be 0 or more and Limit 1 or more.";
        return null;
    }

    public static PerformanceView Performance(PerformanceResult cur, ForecastParams P, PerformanceQuery q)
    {
        var all = cur.Rows;
        var above = all.Where(r => r.Rating == Ratings.Above).ToList();
        var below = all.Where(r => r.Rating == Ratings.Below).ToList();
        double te = all.Sum(r => r.MaturedExpected), tm = all.Sum(r => r.MaturedCollected);
        var summary = new PerformanceSummary(
            te != 0 ? tm / te : null, all.Count, above.Count, above.Sum(r => r.Expected), below.Count, below.Sum(r => r.Expected),
            below.Sum(r => r.BenchmarkCollected) - below.Sum(r => r.MaturedCollected), all.Sum(r => r.Forecast13w));

        var rows = Filter(all, q);
        return new PerformanceView(cur.Dimension, cur.By, cur.Unit, P.MaturityDays, P.IndexGood, P.IndexPoor, summary, rows.Count,
            rows.Take(q.Limit).Select(WithoutMonthly).ToList());
    }

    /// <summary>The monthly trend is shown only for the drilled row; tables leave it out to keep responses small.</summary>
    private static PerformanceRow WithoutMonthly(PerformanceRow r) => r.Monthly.Count == 0 ? r : r with { Monthly = [] };

    /// <summary>Reference filtered(): rating, minimum matured units, search on value + breakdown value, then sort.</summary>
    public static List<PerformanceRow> Filter(IReadOnlyList<PerformanceRow> all, PerformanceQuery q)
    {
        var search = string.IsNullOrEmpty(q.Search) ? null : q.Search.ToLowerInvariant();
        var rows = all.Where(r =>
            (q.Show == "all" || r.Rating == q.Show)
            && r.MaturedUnits >= q.MinMatured
            && (search is null || (r.Value + " " + (r.ByValue ?? "")).ToLowerInvariant().Contains(search, StringComparison.Ordinal)));

        // LINQ ordering is stable, like the reference Array.sort; nulls go last (index_low) or count as -1.
        return (q.Sort switch
        {
            "index_low" => rows.OrderBy(r => r.Index ?? 9e9),
            "index_high" => rows.OrderByDescending(r => r.Index ?? -1),
            "forecast" => rows.OrderByDescending(r => r.Forecast13w),
            "paid" => rows.OrderByDescending(r => r.PaidPctOfExpected ?? -1),
            _ => rows.OrderByDescending(r => r.Expected),
        }).ToList();
    }

    /// <summary>
    /// Reference drill(v): the value's row and up to three breakdowns (payer, panel, CPT, sales rep, clinic,
    /// referring provider, in that order; not by itself; no sales rep under a clinic or provider), ten rows each.
    /// <paramref name="performance"/> returns the (dim, by) view, so the caller can serve it from a cache.
    /// </summary>
    public static DrillView? Drill(PreparedLab lab, string dim, string value, Func<string, string?, PerformanceResult> performance)
    {
        var row = performance(dim, null).Rows.FirstOrDefault(r => r.Value == value);
        if (row is null) return null;
        var parts = new List<DrillBreakdown>();
        foreach (var b in DrillOrder)
        {
            if (b == dim || !lab.Dimensions.Contains(b) || parts.Count >= DrillParts) continue;
            if ((dim == "clinic" || dim == "referring_provider") && b == "sales_rep") continue;
            var rs = performance(dim, b).Rows.Where(r => r.Value == value).Take(DrillRows).Select(WithoutMonthly).ToList();
            if (rs.Count > 0) parts.Add(new DrillBreakdown(b, rs));
        }
        return new DrillView(dim, value, row, parts);
    }
}
