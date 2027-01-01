using System.Text.Json;

namespace LabMetricsDashboard.Models;

/// <summary>The Cash Forecast page shell; the data comes from the JSON endpoints.</summary>
public sealed class CashForecastPageViewModel
{
    /// <summary>Labs this user can open: their own labs (admins: every lab but unassigned demo labs) with a database and the page switched on (EnableCashForecast); full admins also see labs not switched on.</summary>
    public IReadOnlyList<string> Labs { get; init; } = [];
    public string? Lab { get; init; }
    /// <summary>Full admin: may preview labs not yet switched on and re-read the lab database.</summary>
    public bool IsAdmin { get; init; }
    public bool LabEnabled { get; init; }
    /// <summary>May download claim-level detail (full admins and the roles in <c>CashForecast:ClaimExportRoles</c>).</summary>
    public bool CanExportClaims { get; init; }
    public IReadOnlyList<CashForecastParamInfo> Parameters { get; init; } = [];
    /// <summary>The lab picked in the lab menu at the top when Cash Forecast is not switched on for it (then <see cref="Lab"/> is null).</summary>
    public string? NotEnabledLab { get; init; }
    /// <summary>The AI summary card is shown (CashForecast:Ai:Enabled and the Foundry endpoint set).</summary>
    public bool AiEnabled { get; init; }
}

/// <summary>
/// The downloads (GET, query string): the run is named the way the page names it, with the what-ifs as a JSON
/// object in <c>params</c>. The performance fields describe the Performance tab's current view.
/// </summary>
public sealed class CashForecastExportQuery
{
    public const int MaxParamsLength = 4000;

    public string? Lab { get; set; }
    public string? AsOf { get; set; }
    /// <summary>JSON object of parameter overrides, e.g. {"volume_factor":0.9}.</summary>
    public string? Params { get; set; }
    /// <summary>Back-test date for the workbook's Back-test sheet; blank = 91 days before as-of.</summary>
    public string? BacktestAsOf { get; set; }
    /// <summary>Second back-test date (the page shows two); blank = 182 days before as-of.</summary>
    public string? BacktestAsOf2 { get; set; }
    public string? Dim { get; set; }
    public string? By { get; set; }
    public string? Show { get; set; }
    public int MinMatured { get; set; }
    public string? Search { get; set; }
    public string? Sort { get; set; }

    /// <summary>The same request the JSON endpoints take. Throws <see cref="ArgumentException"/> on bad <see cref="Params"/>.</summary>
    public CashForecastRequest ToRequest()
    {
        Dictionary<string, JsonElement>? overrides = null;
        if (!string.IsNullOrWhiteSpace(Params))
        {
            if (Params.Length > MaxParamsLength) throw new ArgumentException("params is too long.");
            try { overrides = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Params); }
            catch (JsonException) { throw new ArgumentException("params must be a JSON object of parameter values."); }
        }
        return new CashForecastRequest { Lab = Lab, AsOf = AsOf, Params = overrides };
    }
}

/// <summary>Common to every Cash Forecast request: the lab, the as-of date and the what-if parameters.</summary>
public class CashForecastRequest
{
    public string? Lab { get; set; }
    /// <summary>yyyy-MM-dd; blank = the lab's as-of (configured, else the latest date in the data).</summary>
    public string? AsOf { get; set; }
    /// <summary>Parameter overrides by snake_case name, on top of the lab's configuration.</summary>
    public Dictionary<string, JsonElement>? Params { get; set; }
}

public sealed class CashForecastRunRequest : CashForecastRequest
{
    /// <summary>Re-read the lab's data instead of using the 30-minute copy.</summary>
    public bool Refresh { get; set; }
}

public sealed class CashForecastBacktestRequest : CashForecastRequest
{
    /// <summary>The past date to forecast from; blank = 91 days before the live as-of.</summary>
    public string? BacktestAsOf { get; set; }
}

public sealed class CashForecastPerformanceRequest : CashForecastRequest
{
    public string? Dim { get; set; }
    public string? By { get; set; }
    public string? Show { get; set; }
    public int MinMatured { get; set; }
    public string? Search { get; set; }
    public string? Sort { get; set; }
    public int? Limit { get; set; }
}

/// <summary>AI key insights for one tab of the run shown.</summary>
public sealed class CashForecastAiRequest : CashForecastRequest
{
    /// <summary>forecast, nyb, rates, claims, nc, trend, how or performance.</summary>
    public string? Tab { get; set; }
    /// <summary>Forecast tab: its two back-test dates.</summary>
    public List<string>? BacktestAsOf { get; set; }
    /// <summary>Performance tab: the view shown.</summary>
    public string? Dim { get; set; }
    public string? By { get; set; }
}

/// <summary>One page of the Claim Detail tab (claim-level: needs the claim export right).</summary>
public sealed class CashForecastClaimRowsRequest : CashForecastRequest
{
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 100;
    public string? Search { get; set; }
    /// <summary>A forecast class, exactly.</summary>
    public string? Class { get; set; }
    /// <summary>A payer group, exactly.</summary>
    public string? Group { get; set; }
    /// <summary>cash (default), expected, age or dos.</summary>
    public string? Sort { get; set; }
}

public sealed class CashForecastDrillRequest : CashForecastRequest
{
    public string? Dim { get; set; }
    public string? Value { get; set; }
}
