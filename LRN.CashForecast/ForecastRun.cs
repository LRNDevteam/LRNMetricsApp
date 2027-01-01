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
    /// <summary>What was already billed in each recent DOS week, per run-rate row (Not Yet Billed sheet).</summary>
    public IReadOnlyList<RecentBilledRow> RecentBilled { get; init; } = [];
    /// <summary>Weekly payment rate by age bucket per payer group (missing group: <see cref="PooledRate"/>).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<double>> GroupRates { get; init; } = new Dictionary<string, IReadOnlyList<double>>();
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

/// <param name="Weekly">The shortfall's cash by forecast week (before include_unbilled × volume_factor).</param>
public sealed record RecentShortfallRow(DateOnly DosWeekEnding, string Group, string TestCategory, double MissingExpected, double Cash,
    IReadOnlyList<double>? Weekly = null);

/// <summary>Expected amount already billed in one recent DOS week (j = 1 latest) for a group and test category with a run-rate.</summary>
public sealed record RecentBilledRow(int WeeksBack, DateOnly DosWeekEnding, string Group, string TestCategory, double Billed);

public sealed record ForecastClassTotal(string ForecastClass, int Claims, double Expected);

/// <summary>Forecast of one open billed claim. <see cref="Weekly"/> is before the class share.</summary>
public sealed record ClaimForecast(
    string ClaimId, string Payer, string Group, string TestCategory, DateOnly Dos, int AgeDays, string WorkStatus,
    double ExpectedAmount, double Yield, double ExpectedIfPaid, string ForecastClass, double ChancePaid,
    IReadOnlyList<double> Weekly);

/// <summary>Actual dated insurance payments in one week (Saturday after as-of .. Friday when as-of is a Friday).</summary>
/// <param name="Total">Payments of the payers the forecast covers: not-credentialed payers (forecast at $0) are left out,
/// as the PNC reporting team does, so actuals and back-tests compare like with like.</param>
/// <param name="NotCredentialed">Payments of not-credentialed payers that week (not in <paramref name="Total"/>).</param>
public sealed record ActualWeek(DateOnly WeekEnding, double FromClaimsBilledByAsOf, double FromLaterClaims, double Total,
    double NotCredentialed = 0);

public sealed record BacktestWeek(DateOnly WeekEnding, double Forecast, double Actual);

public sealed record BacktestResult(
    DateOnly AsOf, IReadOnlyList<BacktestWeek> Weekly, double ForecastTotal, double ActualTotal,
    double? DifferencePct, double? MeanAbsWeeklyMiss);
