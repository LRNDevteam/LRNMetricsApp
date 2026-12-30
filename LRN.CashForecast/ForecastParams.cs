using System.Globalization;
using System.Text.Json;

namespace LRN.CashForecast;

/// <summary>
/// Model parameters (DEFAULT_PARAMS in cf_engine.py). Defaults are the spec's; a lab's configuration
/// <c>params</c> and the dashboard's what-if controls override them by their snake_case names.
/// Week, month and horizon counts are whole numbers; thresholds and shares are doubles, as in the reference.
/// </summary>
public sealed record ForecastParams
{
    public int HorizonWeeks { get; init; } = 13;
    /// <summary>First DOS used to learn payment timing (null = 15 months before as-of).</summary>
    public DateOnly? HistoryStart { get; init; }
    public int YieldMonths { get; init; } = 9;
    public double MinClaimsOwnPattern { get; init; } = 200;
    public double MinExposure { get; init; } = 30;
    public double MinPaidForYield { get; init; } = 20;
    public double NonpayMinClaims { get; init; } = 25;
    public double NonpayMinAgeDays { get; init; } = 60;
    public double NonpayMaxPaidRate { get; init; } = 0.05;
    public double NonpayMaxYield { get; init; } = 0.02;
    public double TimelyFilingDays { get; init; } = 365;
    public int RunRateWeeks { get; init; } = 8;
    public int RunRateGapWeeks { get; init; } = 3;
    public double DenialWorkingShare { get; init; } = 0.5;
    public double PaidNotPostedShare { get; init; } = 0.0;
    public double IncludeUnbilled { get; init; } = 1;
    public double VolumeFactor { get; init; } = 1.0;
    public double MaturityDays { get; init; } = 90;
    public double RatingMinClaims { get; init; } = 30;
    public double IndexGood { get; init; } = 1.05;
    public double IndexPoor { get; init; } = 0.90;

    /// <summary>
    /// LRN addition (Forecasting Model Clarifications, 2026-12-24): the date a claim's age and its time to
    /// payment are counted from. <see cref="AgingDos"/> (the reference engine) or <see cref="AgingBilled"/>:
    /// the first billed date, so the weekly paid rates are learned from the billed date too. A claim with no
    /// billed date falls back to its DOS (counted in <see cref="ForecastRun.AgedFromDosFallback"/>).
    /// Timely filing, the history and yield windows, the run-rate weeks and the performance months stay on DOS.
    /// </summary>
    public string AgingBasis { get; init; } = AgingDos;

    public const string AgingDos = "dos";
    public const string AgingBilled = "billed";

    /// <summary>
    /// LRN addition (PNC reporting team): which history claims count toward a payer's own pattern
    /// (min_claims_own_pattern). <see cref="GroupCountExpected"/> (the reference engine): only claims with an
    /// expected amount above 0. <see cref="GroupCountHistory"/>: every history claim, counted before the
    /// expected-amount test (the expected amount itself depends on the group under group_panel_mode).
    /// </summary>
    public string GroupCount { get; init; } = GroupCountExpected;

    public const string GroupCountExpected = "expected";
    public const string GroupCountHistory = "history";

    /// <summary>True when ages and payment times count from the billed date.</summary>
    public bool AgeFromBilled => AgingBasis == AgingBilled;

    /// <summary>The date <paramref name="c"/>'s age and time to payment count from under <see cref="AgingBasis"/>.</summary>
    public DateOnly AgeFrom(StdClaim c) => AgeFromBilled && c.SubmittedDate is { } s ? s : c.Dos;

    /// <summary>The snake_case names accepted by <see cref="With(IReadOnlyDictionary{string, JsonElement}?)"/>.</summary>
    public static readonly IReadOnlyList<string> Names =
    [
        "horizon_weeks", "history_start", "yield_months", "min_claims_own_pattern", "min_exposure", "min_paid_for_yield",
        "nonpay_min_claims", "nonpay_min_age_days", "nonpay_max_paid_rate", "nonpay_max_yield", "timely_filing_days",
        "run_rate_weeks", "run_rate_gap_weeks", "denial_working_share", "paid_not_posted_share", "include_unbilled",
        "volume_factor", "maturity_days", "rating_min_claims", "index_good", "index_poor", "aging_basis",
        "group_count",
    ];

    /// <summary>Parameters that take one of a fixed list of words (name → allowed values, lower case).</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> ChoiceNames =
        new Dictionary<string, IReadOnlyList<string>>
        {
            ["aging_basis"] = [AgingDos, AgingBilled],
            ["group_count"] = [GroupCountExpected, GroupCountHistory],
        };

    /// <summary>What each parameter controls (the spec's parameter table), for screens that edit them.</summary>
    public static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>
    {
        ["horizon_weeks"] = "Number of forecast weeks",
        ["history_start"] = "Earliest DOS used to learn payment timing and yield (blank = 15 months before as-of)",
        ["yield_months"] = "Months of paid claims (by DOS) used for the yield",
        ["min_claims_own_pattern"] = "Claims in history a payer needs for its own pattern",
        ["min_exposure"] = "Claim-weeks a bucket needs before a payer's own rate is used",
        ["min_paid_for_yield"] = "Paid claims needed for a payer or payer × test yield",
        ["nonpay_min_claims"] = "Non-paying rule: minimum claims aged nonpay_min_age_days",
        ["nonpay_min_age_days"] = "Non-paying rule: minimum claim age",
        ["nonpay_max_paid_rate"] = "Non-paying rule: share of claims paid must be below this",
        ["nonpay_max_yield"] = "Non-paying rule: paid ÷ expected must be below this",
        ["timely_filing_days"] = "Open claims older than this get zero",
        ["run_rate_weeks"] = "DOS weeks averaged for the new-billing run-rate",
        ["run_rate_gap_weeks"] = "Most recent DOS weeks skipped for the run-rate and refilled by stream B",
        ["denial_working_share"] = "Share of normal value counted for denials being worked",
        ["paid_not_posted_share"] = "Share counted for paid-not-posted claims (upside only)",
        ["include_unbilled"] = "1 = include streams B and C, 0 = billed claims only",
        ["volume_factor"] = "Scales streams B and C, e.g. 1.1 for 10% growth",
        ["maturity_days"] = "Performance: days since DOS (or the billed date, per aging_basis) before a claim counts toward the index and rating",
        ["rating_min_claims"] = "Performance: fewer matured claims (or lines) than this = \"Too few claims\"",
        ["index_good"] = "Performance: index at or above this = \"Above expected\"",
        ["index_poor"] = "Performance: index at or below this = \"Below expected\"",
        ["aging_basis"] = "Count claim age and time to payment from \"dos\" (date of service) or \"billed\" (first billed date; no billed date = DOS)",
        ["group_count"] = "Claims that count toward a payer's own pattern: \"expected\" (history claims with an expected amount) or \"history\" (all history claims)",
    };

    /// <summary>Parameters that must be whole numbers; history_start is a date; the rest are numbers.</summary>
    public static readonly IReadOnlySet<string> IntegerNames =
        new HashSet<string> { "horizon_weeks", "yield_months", "run_rate_weeks", "run_rate_gap_weeks" };

    /// <summary>Returns a copy with the given overrides applied. Unknown names are ignored; a JSON null
    /// for history_start means "default". Throws <see cref="FormatException"/> on a value of the wrong type.</summary>
    public ForecastParams With(IReadOnlyDictionary<string, JsonElement>? overrides)
    {
        var p = this;
        if (overrides is null) return p;
        foreach (var (key, v) in overrides)
        {
            p = key switch
            {
                "horizon_weeks" => p with { HorizonWeeks = Int(v, key) },
                "history_start" => p with { HistoryStart = Date(v, key) },
                "yield_months" => p with { YieldMonths = Int(v, key) },
                "min_claims_own_pattern" => p with { MinClaimsOwnPattern = Num(v, key) },
                "min_exposure" => p with { MinExposure = Num(v, key) },
                "min_paid_for_yield" => p with { MinPaidForYield = Num(v, key) },
                "nonpay_min_claims" => p with { NonpayMinClaims = Num(v, key) },
                "nonpay_min_age_days" => p with { NonpayMinAgeDays = Num(v, key) },
                "nonpay_max_paid_rate" => p with { NonpayMaxPaidRate = Num(v, key) },
                "nonpay_max_yield" => p with { NonpayMaxYield = Num(v, key) },
                "timely_filing_days" => p with { TimelyFilingDays = Num(v, key) },
                "run_rate_weeks" => p with { RunRateWeeks = Int(v, key) },
                "run_rate_gap_weeks" => p with { RunRateGapWeeks = Int(v, key) },
                "denial_working_share" => p with { DenialWorkingShare = Num(v, key) },
                "paid_not_posted_share" => p with { PaidNotPostedShare = Num(v, key) },
                "include_unbilled" => p with { IncludeUnbilled = Num(v, key) },
                "volume_factor" => p with { VolumeFactor = Num(v, key) },
                "maturity_days" => p with { MaturityDays = Num(v, key) },
                "rating_min_claims" => p with { RatingMinClaims = Num(v, key) },
                "index_good" => p with { IndexGood = Num(v, key) },
                "index_poor" => p with { IndexPoor = Num(v, key) },
                "aging_basis" => p with { AgingBasis = Choice(v, key) },
                "group_count" => p with { GroupCount = Choice(v, key) },
                _ => p,
            };
        }
        return p;
    }

    /// <summary>The parameters as snake_case name → value (dates as yyyy-MM-dd, null when unset).</summary>
    public IReadOnlyDictionary<string, object?> ToDictionary() => new Dictionary<string, object?>
    {
        ["horizon_weeks"] = HorizonWeeks,
        ["history_start"] = HistoryStart?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ["yield_months"] = YieldMonths,
        ["min_claims_own_pattern"] = MinClaimsOwnPattern,
        ["min_exposure"] = MinExposure,
        ["min_paid_for_yield"] = MinPaidForYield,
        ["nonpay_min_claims"] = NonpayMinClaims,
        ["nonpay_min_age_days"] = NonpayMinAgeDays,
        ["nonpay_max_paid_rate"] = NonpayMaxPaidRate,
        ["nonpay_max_yield"] = NonpayMaxYield,
        ["timely_filing_days"] = TimelyFilingDays,
        ["run_rate_weeks"] = RunRateWeeks,
        ["run_rate_gap_weeks"] = RunRateGapWeeks,
        ["denial_working_share"] = DenialWorkingShare,
        ["paid_not_posted_share"] = PaidNotPostedShare,
        ["include_unbilled"] = IncludeUnbilled,
        ["volume_factor"] = VolumeFactor,
        ["maturity_days"] = MaturityDays,
        ["rating_min_claims"] = RatingMinClaims,
        ["index_good"] = IndexGood,
        ["index_poor"] = IndexPoor,
        ["aging_basis"] = AgingBasis,
        ["group_count"] = GroupCount,
    };

    /// <summary>One of the parameter's allowed words, ignoring case and spaces; null or blank = the default.</summary>
    private static string Choice(JsonElement v, string key)
    {
        var allowed = ChoiceNames[key];
        if (v.ValueKind == JsonValueKind.Null) return allowed[0];
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = (v.GetString() ?? "").Trim().ToLowerInvariant();
            if (s.Length == 0) return allowed[0];
            if (allowed.Contains(s)) return s;
        }
        throw new FormatException($"Parameter {key} must be one of {string.Join(", ", allowed)}.");
    }

    private static double Num(JsonElement v, string key) => v.ValueKind switch
    {
        JsonValueKind.Number => v.GetDouble(),
        JsonValueKind.True => 1,
        JsonValueKind.False => 0,
        JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => throw new FormatException($"Parameter {key} must be a number."),
    };

    private static int Int(JsonElement v, string key)
    {
        var d = Num(v, key);
        if (d != Math.Floor(d)) throw new FormatException($"Parameter {key} must be a whole number.");
        return (int)d;
    }

    private static DateOnly? Date(JsonElement v, string key)
    {
        if (v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind == JsonValueKind.String)
        {
            var s = v.GetString();
            if (string.IsNullOrWhiteSpace(s)) return null;
            if (DateUtil.TryParse(s, out var d)) return d;
        }
        throw new FormatException($"Parameter {key} must be a date (yyyy-MM-dd) or null.");
    }
}
