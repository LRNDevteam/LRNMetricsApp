using System.Text.Json;
using LabMetricsDashboard.Services.CashForecast;

namespace LabMetricsDashboard.Models;

/// <summary>Master Values &gt; Cash Forecast Mapping (CashForecastConfig/Index).</summary>
public sealed class CashForecastConfigViewModel
{
    /// <summary>Labs with a database connection, the ones a forecast can be built for.</summary>
    public IReadOnlyList<string> Labs { get; init; } = [];
    public string? Lab { get; init; }

    /// <summary>The stored configuration, or null when the lab has none yet (the editor starts empty).</summary>
    public CashForecastConfigRecord? Stored { get; init; }

    /// <summary>The configuration the editor starts from, as JSON.</summary>
    public string ConfigJson { get; init; } = "{}";

    public IReadOnlyList<CashForecastConfigHistoryRow> History { get; init; } = [];

    /// <summary>Parameter name → (default value, description, kind: int / number / date).</summary>
    public IReadOnlyList<CashForecastParamInfo> Parameters { get; init; } = [];

    /// <summary>EnableCashForecast in the lab's JSON config file (the page switch, separate from the mapping).</summary>
    public bool LabFlagEnabled { get; init; }

    public string? SetupError { get; init; }

    /// <summary>Payers grouped automatically and not yet checked on Admin &gt; Forecasting Summary (0 when the groups are not installed).</summary>
    public int NewPayers { get; init; }
}

/// <summary>Admin &gt; Forecasting Summary (CashForecastAdmin/Index).</summary>
public sealed class CashForecastAdminViewModel
{
    public IReadOnlyList<string> Labs { get; init; } = [];
    public string? Lab { get; init; }

    /// <summary>The lab's stored config; null when it has none yet (set it up on the mapping screen first).</summary>
    public CashForecastConfigRecord? Stored { get; init; }
    public CashForecastSettingsValues? Settings { get; init; }

    /// <summary>settings or grouping.</summary>
    public string Tab { get; init; } = "settings";

    /// <summary>Open the grouping tab on the new payers (the notice's link).</summary>
    public bool ShowNew { get; init; }

    public string? ConfigError { get; init; }
    public string? GroupError { get; init; }
    public IReadOnlyList<PayerGroupSummary> Groups { get; init; } = [];
    public int NewPayers { get; init; }
    public int GroupedPayers { get; init; }
}

/// <summary>Body of CashForecastAdmin/StatusValues and GroupFromLab.</summary>
public sealed class CashForecastAdminLabRequest
{
    public string Lab { get; set; } = "";
    /// <summary>Re-read the lab database instead of using the rows read in the last 30 minutes.</summary>
    public bool Refresh { get; set; }
}

/// <summary>Body of CashForecastAdmin/Assign (with <see cref="GroupId"/>) and Confirm.</summary>
public sealed class CashForecastPayerAssignRequest
{
    public List<string>? PayerKeys { get; set; }
    public int GroupId { get; set; }
}

/// <summary>Body of CashForecastAdmin/AddGroup.</summary>
public sealed class CashForecastPayerGroupAddRequest
{
    public string? Name { get; set; }
    public string? Description { get; set; }
}

/// <param name="Kind">date, int, number or choice.</param>
/// <param name="Options">The allowed words of a choice parameter.</param>
public sealed record CashForecastParamInfo(string Name, object? Default, string Description, string Kind, IReadOnlyList<string>? Options = null);

/// <summary>Body of CashForecastConfig/Review.</summary>
public sealed class CashForecastReviewRequest
{
    public string Lab { get; set; } = "";
    /// <summary>Re-read the lab database instead of using the cached rows.</summary>
    public bool Refresh { get; set; }
    /// <summary>The configuration as being edited (not yet saved).</summary>
    public JsonElement Config { get; set; }
}

/// <summary>Body of CashForecastConfig/Save.</summary>
public sealed class CashForecastSaveRequest
{
    public string Lab { get; set; } = "";
    /// <summary>The version that was loaded; null when the lab had no configuration.</summary>
    public int? ExpectedVersion { get; set; }
    public bool IsEnabled { get; set; }
    public JsonElement Config { get; set; }
}
