namespace LRN.CashForecast;

public enum RunMode
{
    /// <summary>Uses current status and work status.</summary>
    Live,
    /// <summary>Only what was knowable on as-of: later payments unpaid, undated payments dropped, status ignored.</summary>
    Backtest,
}

/// <summary>Everything one model run returns (the dict returned by cf_engine.run). Money is before display rounding.</summary>
public sealed class ForecastRun
{
    public required DateOnly AsOf { get; init; }
    public required RunMode Mode { get; init; }
    public required ForecastParams Params { get; init; }
    /// <summary>One row per forecast week, class shares and include_unbilled × volume_factor already applied.</summary>
    public required IReadOnlyList<WeeklyForecast> Weekly { get; init; }
    public required ForecastTotals Totals { get; init; }
    /// <summary>Sorted by expected amount, largest first.</summary>
    public required IReadOnlyList<NonPayingPayer> NonpayingPayers { get; init; }
    /// <summary>Sorted by claims in history, most first.</summary>
    public required IReadOnlyList<PayerGroupPattern> Groups { get; init; }
    public required IReadOnlyList<double> PooledRate { get; init; }
    public IReadOnlyList<string> AgeBuckets => CashForecastConstants.BucketLabels;
    public required double YieldOverall { get; init; }
    /// <summary>Paid claims behind <see cref="YieldOverall"/> (all insurers, test dates in the last yield_months).</summary>
    public required int YieldPaidClaims { get; init; }
    /// <summary>
    /// Build guide step 5.3: fewer than min_paid_for_yield paid claims across all insurers, so the overall yield is 0
    /// and any group without a yield of its own forecasts no cash. The forecast should not be used; show a warning.
    /// </summary>
    public bool YieldTooFewPaid => YieldPaidClaims < Params.MinPaidForYield;
    public required IReadOnlyList<RunRateRow> RunRate { get; init; }
    public required IReadOnlyList<RecentShortfallRow> RecentShortfall { get; init; }
    public required IReadOnlyList<ForecastClassTotal> OpenClaimClasses { get; init; }
    /// <summary>One row per open billed claim.</summary>
    public required IReadOnlyList<ClaimForecast> Detail { get; init; }
    public required int ClaimsInHistory { get; init; }
    public required int ClaimsBilled { get; init; }
    /// <summary>Under aging_basis = billed: billed claims with no billed date, aged from their DOS instead. 0 under dos.</summary>
    public int AgedFromDosFallback { get; init; }
}

public sealed record WeeklyForecast(
    int Week, DateOnly WeekEnding, double OpenClaims, double DenialsWorking, double PaidNotPosted,
    double RecentNotBilled, double NewBillings, double Total);

public sealed record ForecastTotals(
    double OpenClaims, double DenialsWorkingUnadjusted, double PaidNotPostedUnadjusted,
    double RecentNotBilledUnadjusted, double NewBillingsUnadjusted, double Total);

public sealed record NonPayingPayer(string Payer, int Claims, double Expected, int PaidClaims, double Paid);

public sealed record PayerGroupPattern(
    string Group, int Claims, int PaidClaims, double? MedianDaysToPay,
    double PaidByWeek4, double PaidByWeek8, double PaidByWeek13, double PaidByWeek26, double PaidByWeek52,
    double YieldAll, IReadOnlyList<double> WeeklyRateByAgeBucket);

public sealed record RunRateRow(string Group, string TestCategory, double ExpectedPerWeek, double Yield, IReadOnlyList<double> Weekly);

public sealed record RecentShortfallRow(DateOnly DosWeekEnding, string Group, string TestCategory, double MissingExpected, double Cash);

public sealed record ForecastClassTotal(string ForecastClass, int Claims, double Expected);

/// <summary>Forecast of one open billed claim. <see cref="Weekly"/> is before the class share.</summary>
public sealed record ClaimForecast(
    string ClaimId, string Payer, string Group, string TestCategory, DateOnly Dos, int AgeDays, string WorkStatus,
    double ExpectedAmount, double Yield, double ExpectedIfPaid, string ForecastClass, double ChancePaid,
    IReadOnlyList<double> Weekly);

/// <summary>Actual dated insurance payments in one week (Saturday after as-of .. Friday when as-of is a Friday).</summary>
public sealed record ActualWeek(DateOnly WeekEnding, double FromClaimsBilledByAsOf, double FromLaterClaims, double Total);

public sealed record BacktestWeek(DateOnly WeekEnding, double Forecast, double Actual);

public sealed record BacktestResult(
    DateOnly AsOf, IReadOnlyList<BacktestWeek> Weekly, double ForecastTotal, double ActualTotal,
    double? DifferencePct, double? MeanAbsWeeklyMiss);
