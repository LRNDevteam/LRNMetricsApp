using System.Reflection;
using System.Text.Json;

namespace LabMetricsDashboard.Services.CashForecast;

/// <summary>
/// The weekly Cash Forecast workbook LRN.SnapshotGenerator stores in a week's snapshot run (plan Part 13):
/// <c>&lt;Lab&gt;/&lt;RunId&gt;_&lt;Week&gt;_CASHFORECAST.xlsx</c>, indexed in dbo.ReportSnapshotFile with
/// ReportCode <see cref="ReportCode"/> / ResultSetName <see cref="ResultSet"/> and this record as its SchemaJson.
/// Aggregates only: the stored workbook never has the Claim detail sheet.
/// </summary>
public sealed record CashForecastWeeklyInfo
{
    public const string ReportCode = "CASHFORECAST";
    public const string ResultSet = "Workbook";
    public const string FileSuffix = "_CASHFORECAST.xlsx";
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; init; } = CurrentFormatVersion;
    public string LabKey { get; init; } = "";
    public string RunId { get; init; } = "";
    public string WeekFolder { get; init; } = "";

    /// <summary>The forecast's as-of: the lab's default (its last data date, snapped to the week).</summary>
    public DateOnly AsOf { get; init; }
    public int ConfigVersion { get; init; }
    public int HorizonWeeks { get; init; }

    /// <summary>Claims in the forecast (open billed claims plus the unbilled estimate's claims).</summary>
    public int Claims { get; init; }
    public decimal ExpectedTotal { get; init; }

    /// <summary>The back-test (91 days before the as-of): forecast vs actual over the weeks that have passed; null when it was not run.</summary>
    public DateOnly? BacktestAsOf { get; init; }
    public decimal? BacktestForecast { get; init; }
    public decimal? BacktestActual { get; init; }
    public string? BacktestNote { get; init; }

    public DateTime DataReadAtUtc { get; init; }
    public DateTime BuiltOnUtc { get; init; }
    public double Seconds { get; init; }
    public string AppVersion { get; init; } = "";

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Null when the entry is not one of these (or cannot be read).</summary>
    public static CashForecastWeeklyInfo? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<CashForecastWeeklyInfo>(json, Json); }
        catch (JsonException) { return null; }
    }

    public static string CurrentAppVersion() =>
        typeof(CashForecastWeeklyInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? typeof(CashForecastWeeklyInfo).Assembly.GetName().Version?.ToString() ?? "";

    /// <summary>File name offered on download, e.g. PCRLabsofAmerica_cash_forecast_weekly_2026-12-10.xlsx.</summary>
    public static string DownloadFileName(string lab, DateOnly asOf) =>
        CashForecastExport.FileName(lab, "cash_forecast_weekly", asOf, "xlsx");
}
