using LRN.CashForecast;

namespace LabMetricsDashboard.Services.CashForecast;

/// <summary>Admin &gt; Forecasting Summary, Calculation settings: the part of a lab's config this tab edits.</summary>
/// <param name="Method">expected_amount_method (blank in the config = historical_mode).</param>
/// <param name="LookbackDate">lookback_date: dos, ingested or received (blank = dos).</param>
/// <param name="LookbackWeeks">lookback_weeks (blank = 15). payer_group_mode.</param>
/// <param name="MinPayments">min_payments (blank = 20). payer_group_mode.</param>
/// <param name="LookbackMonths">lookback_months (blank = 9). group_panel_mode.</param>
/// <param name="WriteOffStatuses">write_off_statuses: Status / Claim status / line Status values that mean written off. Every method.</param>
/// <param name="WriteOffByReason">write_off_by_reason: any WriteOffReason means written off. Every method.</param>
public sealed record CashForecastSettingsValues(
    string Method,
    string? LookbackDate,
    int? LookbackWeeks,
    int? MinPayments,
    int? LookbackMonths,
    IReadOnlyList<string> WriteOffStatuses,
    bool WriteOffByReason);

/// <summary>Body of CashForecastAdmin/SaveSettings.</summary>
public sealed class CashForecastSettingsRequest
{
    public string Lab { get; set; } = "";
    /// <summary>The config version the tab was loaded at; the save is refused when someone saved since.</summary>
    public int ExpectedVersion { get; set; }
    public string? Method { get; set; }
    public string? LookbackDate { get; set; }
    public int? LookbackWeeks { get; set; }
    public int? MinPayments { get; set; }
    public int? LookbackMonths { get; set; }
    public List<string>? WriteOffStatuses { get; set; }
    public bool WriteOffByReason { get; set; }
}

/// <summary>A status value found in the lab's data, for the write-off choice.</summary>
/// <param name="Field">Status, Claim status or Line status: the column the value is in (the forecast checks all three).</param>
/// <param name="Count">Claims (lines for Line status) with the value.</param>
/// <param name="WithReason">Of those claims, how many have a WriteOffReason.</param>
public sealed record CashForecastStatusValue(string Field, string Value, int Count, int WithReason);

public static class CashForecastSettings
{
    public static CashForecastSettingsValues From(LabForecastConfig config) => new(
        config.ExpectedAmountMethodOrDefault,
        string.IsNullOrWhiteSpace(config.LookbackDate) ? null : config.LookbackDateOrDefault,
        config.LookbackWeeks,
        config.MinPayments,
        config.LookbackMonths,
        (config.WriteOffStatuses ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList(),
        config.WriteOffByReason == true);

    /// <summary>
    /// A copy of <paramref name="config"/> with this tab's settings from <paramref name="request"/>; every other key
    /// (maps, parameters, rules) stays as it is. Blank numbers and dates mean the default and are left out of the
    /// JSON. Validation is the config's own, at save.
    /// </summary>
    public static LabForecastConfig Apply(LabForecastConfig config, CashForecastSettingsRequest request)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(request);
        var copy = LabForecastConfig.Parse(config.ToJson());

        var method = request.Method?.Trim().ToLowerInvariant();
        copy.ExpectedAmountMethod = string.IsNullOrEmpty(method) ? config.ExpectedAmountMethod : method;
        var date = request.LookbackDate?.Trim().ToLowerInvariant();
        copy.LookbackDate = string.IsNullOrEmpty(date) || date == LabForecastConfig.LookbackDos ? null : date;
        copy.LookbackWeeks = request.LookbackWeeks;
        copy.MinPayments = request.MinPayments;
        copy.LookbackMonths = request.LookbackMonths;
        var statuses = (request.WriteOffStatuses ?? [])
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        copy.WriteOffStatuses = statuses.Count == 0 ? null : statuses;
        copy.WriteOffByReason = request.WriteOffByReason ? true : null;
        return copy;
    }

    /// <summary>
    /// The Status, Claim status and line Status values in the lab's data with their counts, most frequent first:
    /// the values the forecast compares with write_off_statuses.
    /// </summary>
    public static IReadOnlyList<CashForecastStatusValue> StatusValues(CashForecastSourceData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var rows = new List<CashForecastStatusValue>();
        void Claims(string field, Func<LRN.CashForecast.Source.SourceClaim, string?> pick) =>
            rows.AddRange(data.Claims
                .Select(c => (Value: pick(c)?.Trim(), Reason: !string.IsNullOrWhiteSpace(c.WriteOffReason)))
                .Where(x => !string.IsNullOrEmpty(x.Value))
                .GroupBy(x => x.Value!, StringComparer.OrdinalIgnoreCase)
                .Select(g => new CashForecastStatusValue(field, g.Key, g.Count(), g.Count(x => x.Reason))));
        Claims("Status", c => c.Status);
        Claims("Claim status", c => c.ClaimStatus);
        rows.AddRange(data.Lines
            .Select(l => l.Status?.Trim()).Where(v => !string.IsNullOrEmpty(v))
            .GroupBy(v => v!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new CashForecastStatusValue("Line status", g.Key, g.Count(), 0)));
        return rows.OrderBy(r => r.Field switch { "Status" => 0, "Claim status" => 1, _ => 2 })
            .ThenByDescending(r => r.Count).ThenBy(r => r.Value, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
