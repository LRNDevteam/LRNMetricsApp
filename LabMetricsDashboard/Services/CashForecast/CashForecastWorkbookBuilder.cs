using System.Text.Json;
using LRN.CashForecast;
using LRN.CashForecast.Views;

namespace LabMetricsDashboard.Services.CashForecast;

/// <summary>What the workbook was built from, for the caller's own records (the weekly index row, logs).</summary>
public sealed record CashForecastWorkbookResult(byte[] Bytes, CashForecastRunContext Run, BacktestView? Backtest, string? BacktestError);

/// <summary>
/// Builds the Cash Forecast workbook: the page's Download &gt; Excel (Part 12) and LRN.SnapshotGenerator's weekly
/// workbook (Part 13) run this same code, so the two can never differ in what they hold.
/// </summary>
public static class CashForecastWorkbookBuilder
{
    /// <param name="labEnabled">The lab's EnableCashForecast flag: off, or the mapping not ready, marks the workbook a preview.</param>
    /// <param name="refresh">Re-read the lab's database first (the weekly build always does).</param>
    /// <param name="performance">The Performance sheet's view for the prepared lab; null = the default dimension, every row up to the sheet's cap.</param>
    /// <param name="includeClaimDetail">The Claim detail sheet (PHI): only for users allowed claim-level data, never in the weekly workbook.</param>
    /// <param name="backtestAsOf">The first back-test date; null = 91 days before the as-of.</param>
    /// <param name="backtestAsOf2">The second back-test date, as the page shows two; null = 182 days before the as-of.</param>
    /// <exception cref="CashForecastRequestException">A bad as-of, parameter or performance view.</exception>
    public static async Task<CashForecastWorkbookResult> BuildAsync(
        ICashForecastService service, string lab, bool labEnabled, DateOnly? asOf,
        IReadOnlyDictionary<string, JsonElement>? overrides, DateOnly? backtestAsOf, Func<PreparedLab, PerformanceQuery>? performance,
        bool includeClaimDetail, bool refresh, CancellationToken ct, DateOnly? backtestAsOf2 = null)
    {
        var run = await service.RunAsync(lab, asOf, overrides, refresh, ct);
        var prepared = run.Lab.Prepared;
        var view = ForecastQueries.Forecast(prepared, run.Run);

        BacktestView? backtest = null;
        string? backtestError = null;
        try { backtest = await service.BacktestAsync(lab, backtestAsOf, run.Run.AsOf, overrides, ct); }
        catch (CashForecastRequestException ex) { backtestError = "The back-test was not run: " + ex.Message; }

        BacktestView? backtest2 = null;
        string? backtest2Error = null;
        try { backtest2 = await service.BacktestAsync(lab, backtestAsOf2 ?? run.Run.AsOf.AddDays(-182), run.Run.AsOf, overrides, ct); }
        catch (CashForecastRequestException ex) { backtest2Error = "The second back-test was not run: " + ex.Message; }

        // The page's other tabs (Not yet billed, rates, payment chance, not credentialed, trend, assumptions).
        ForecastSheetsView? sheets = null;
        try { sheets = service.Sheets(run); }
        catch (CashForecastRequestException) { sheets = null; }

        PerformanceView? perfView = null;
        PerformanceQuery? pq = null;
        if (prepared.Dimensions.Count > 0)
        {
            pq = performance?.Invoke(prepared)
                 ?? PerformanceQueryFor(prepared, null, null, null, 0, null, null, CashForecastExport.PerformanceSheetRows);
            perfView = ForecastQueries.Performance(service.Performance(run, pq.Dim, pq.By), run.Run.Params, pq);
        }

        var bytes = CashForecastExport.Workbook(new CashForecastWorkbookData(
            view, run.Lab.ConfigVersion, !(labEnabled && run.Lab.MappingReady), run.Lab.DataReadAtUtc, DateTime.UtcNow,
            (overrides?.Keys ?? Enumerable.Empty<string>()).Order(StringComparer.Ordinal).ToList(),
            backtest, backtestError, perfView, pq, includeClaimDetail ? run.Run.Detail : null, backtest2, backtest2Error, sheets));
        return new CashForecastWorkbookResult(bytes, run, backtest, backtestError);
    }

    /// <summary>The Performance tab's default dimension: clinic when the lab maps it, else its first.</summary>
    public static string DefaultDimension(PreparedLab lab) =>
        lab.Dimensions.Contains("clinic") ? "clinic" : lab.Dimensions.FirstOrDefault() ?? "payer";

    /// <summary>A performance view with the page's defaults filled in, checked against the lab.</summary>
    /// <exception cref="CashForecastRequestException">An unknown dimension, breakdown, filter or sort.</exception>
    public static PerformanceQuery PerformanceQueryFor(PreparedLab prepared, string? dim, string? by, string? show, int minMatured,
        string? search, string? sort, int limit)
    {
        var q = new PerformanceQuery(
            string.IsNullOrWhiteSpace(dim) ? DefaultDimension(prepared) : dim.Trim(),
            string.IsNullOrWhiteSpace(by) ? null : by.Trim(),
            string.IsNullOrWhiteSpace(show) ? "all" : show.Trim(),
            minMatured, string.IsNullOrWhiteSpace(search) ? null : search,
            string.IsNullOrWhiteSpace(sort) ? "expected" : sort.Trim(),
            limit);
        if (ForecastQueries.Validate(prepared, q) is { } error) throw new CashForecastRequestException(error);
        return q;
    }
}
