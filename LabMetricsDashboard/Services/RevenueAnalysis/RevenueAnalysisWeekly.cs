using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LabMetricsDashboard.Services.RevenueAnalysis;

/// <summary>
/// The weekly Revenue Analysis build, as LRN.SnapshotGenerator stores it in a week's snapshot run:
/// <c>&lt;container&gt;/&lt;Lab&gt;/&lt;RunId&gt;_&lt;Week&gt;_REVENUEANALYSIS.html.gz</c>, indexed in
/// LRNMaster.dbo.ReportSnapshotFile with <see cref="ReportCode"/> / <see cref="PageResultSet"/> and this
/// class as the row's SchemaJson. Shared by the writer (the weekly job) and the reader (the web app),
/// so the two cannot drift apart.
/// </summary>
public sealed class RevenueAnalysisWeeklyInfo
{
    /// <summary>dbo.ReportSnapshotFile.ReportCode of the built page.</summary>
    public const string ReportCode = "REVENUEANALYSIS";

    /// <summary>dbo.ReportSnapshotFile.ResultSetName of the built page (gzip-compressed HTML).</summary>
    public const string PageResultSet = "Page";

    /// <summary>File name after the run prefix: <c>{RunId}_{Week}_REVENUEANALYSIS.html.gz</c>.</summary>
    public const string PageFileSuffix = ReportCode + ".html.gz";

    /// <summary>
    /// dbo.ReportSnapshotFile.ReportCode of the week's AI Key Insights files (admins and audit only; the page
    /// carries the insights users see).
    /// </summary>
    public const string InsightsReportCode = "REVENUEINSIGHTS";

    /// <summary>ResultSetName of <c>{RunId}_{Week}_REVENUEINSIGHTS.json</c>: the insights with their run manifest.</summary>
    public const string InsightsResultSet = "Insights";

    /// <summary>ResultSetName of <c>{RunId}_{Week}_REVENUESNAPSHOT.json.gz</c>: the page figures sent to the model.</summary>
    public const string SnapshotResultSet = "Snapshot";

    public const string InsightsFileSuffix = InsightsReportCode + ".json";
    public const string SnapshotFileSuffix = "REVENUESNAPSHOT.json.gz";

    /// <summary>dbo.ReportSnapshotFile.SchemaVersion of rows written in this format.</summary>
    public const int CurrentFormatVersion = 1;

    public int FormatVersion { get; set; } = CurrentFormatVersion;
    public string LabKey { get; set; } = "";
    public string LabDisplayName { get; set; } = "";
    public string RunId { get; set; } = "";
    public string WeekFolder { get; set; } = "";

    /// <summary>The page's as-of date: the snapshot run's SnapshotDate (the week's end).</summary>
    public DateOnly SnapshotDate { get; set; }

    public int Claims { get; set; }
    public int Lines { get; set; }
    public int DuplicateClaimsSkipped { get; set; }
    public int UnmatchedLinesSkipped { get; set; }
    public DateOnly? DataDosMin { get; set; }
    public DateOnly? DataDosMax { get; set; }
    public long UncompressedBytes { get; set; }
    public List<string> Warnings { get; set; } = [];

    public DateTime BuiltOnUtc { get; set; }
    public double Seconds { get; set; }

    /// <summary>The LabMetricsDashboard build that wrote the page (its logic is in the page).</summary>
    public string AppVersion { get; set; } = "";

    /// <summary>
    /// AI Key Insights embedded in the page: <c>none</c> (not generated - the page shows its rule-based
    /// insights), <c>ok</c>, or <c>partial</c> (some pages fell back to rule-based).
    /// </summary>
    public string AiInsights { get; set; } = "none";

    /// <summary>
    /// Why <see cref="AiInsights"/> is not <c>ok</c>, in kinds only (e.g. "not enabled for this lab",
    /// "trends: fallback (figures)"), and on a rebuild that kept the stored insights, when they were generated; null
    /// when ok otherwise. Never holds figures or model text.
    /// </summary>
    public string? AiInsightsNote { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>The index row's SchemaJson back as this class; null when it is not one.</summary>
    public static RevenueAnalysisWeeklyInfo? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<RevenueAnalysisWeeklyInfo>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The weekly page's label on the dashboard, e.g. "Weekly snapshot — week 12.04.2026 - 12.10.2026 (as of 12/10/2026)".</summary>
    public static string SourceLabel(string weekFolder, DateOnly snapshotDate) =>
        $"Weekly snapshot — week {weekFolder.Trim()} (as of {snapshotDate:MM/dd/yyyy})";

    public static string SourceShort(DateOnly snapshotDate) => $"Snapshot {snapshotDate:MM/dd/yyyy}";

    public static string CurrentAppVersion()
    {
        var asm = typeof(RevenueAnalysisWeeklyInfo).Assembly;
        return asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
               ?? asm.GetName().Version?.ToString()
               ?? "";
    }
}
