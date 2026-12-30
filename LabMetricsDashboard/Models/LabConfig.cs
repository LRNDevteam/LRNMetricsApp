namespace LabMetricsDashboard.Models;

/// <summary>
/// Configuration for a single lab, bound from its dedicated JSON config file.
/// </summary>
public sealed class LabCsvConfig
{
    /// <summary>
    /// Root folder containing the year/month/week sub-folder hierarchy for this lab's CSV files.
    /// </summary>  
    public string ProductionMasterCsvPath { get; init; } = string.Empty;

    /// <summary>
    /// Root folder containing the year/month/week sub-folder hierarchy for this lab's
    /// Payer Policy Validation Report Excel files.
    /// </summary>
    public string PayerPolicyValidationReportPath { get; init; } = string.Empty;

    /// <summary>
    /// When true the Prediction Analysis dashboard reads from the SQL
    /// PayerValidationReport table using <see cref="DbConnectionString"/>.
    /// When false (default) it falls back to parsing the Excel file.
    /// </summary>
    public bool DBEnabled { get; init; } = false;

    /// <summary>
    /// When true the Clinic Summary and Sales Rep Summary pages are available
    /// for this lab (reads from <c>dbo.ClaimLevelData</c>).
    /// Requires <see cref="DBEnabled"/> and <see cref="DbConnectionString"/> to also be set.
    /// </summary>
    public bool LineClaimEnable { get; init; } = false;

    /// <summary>
    /// Per-lab SQL Server connection string.
    /// Required when <see cref="DBEnabled"/> is true.
    /// </summary>
    public string? DbConnectionString { get; init; }

    /// <summary>
    /// Connection string for LRNMaster — used to look up
    /// <c>DenialMapperSuperMaster.DenialDescription</c> for the
    /// Predicted to Pay – Denied breakdown when the lab source data has blank descriptions.
    /// </summary>
    public string? MasterDbConnectionString { get; init; }

    /// <summary>
    /// The lab name as stored in the database's <c>PayerValidationReport.LabName</c> column.
    /// Use this when the PredictionAnalysisApp inserts data with a different lab name
    /// than the dashboard config key (e.g. DB has "PCRCO" but dashboard key is "PCR_Dx_CO").
    /// When null or empty, the dashboard config key is used.
    /// </summary>
    public string? DbLabName { get; init; }

    /// <summary>
    /// Folder that contains AI-generated prediction insight JSON files.
    /// The dashboard will pick the most-recent file whose name contains
    /// "prediction_insights" (case-insensitive).
    /// When null or empty the insight panel is not shown.
    /// </summary>
    public string? InsightPath { get; init; }

    /// <summary>
    /// When true the "Top 5 Insurance Total Payments" tab is disabled
    /// on the Collection Summary page for this lab.
    /// Defaults to false (tab is enabled).
    /// </summary>
    public bool DisableShowTop5TotalPayments { get; init; }

    /// <summary>
    /// Controls which Collection Report output format is used.
    /// When set to <c>"table1"</c>, encounter counts come from <c>LineLevelData</c>.
    /// When absent or empty, encounter counts come from <c>ClaimLevelData</c> (default).
    /// </summary>
    public string? CollectionOutput { get; init; }

    /// <summary>
    /// Output folder for the background-generated RCM summary JSON file.
    /// The file is named using the same base name as the Claim Level CSV
    /// but with "Claim Level" replaced by "RCM".
    /// When null or empty RCM JSON generation is skipped for this lab.
    /// </summary>
    public string? RCMJsonPath { get; init; }

    /// <summary>
    /// Output folder that contains the latest CodingValidated Excel reports
    /// (used to resolve the most-recent file for display on the home tile).
    /// Mirrors the <c>Output.Reports</c> path in the CaptureDataApp lab config.
    /// When null or empty the Coding Summary tile is not shown.
    /// </summary>
    public string? Reports { get; init; }

    /// <summary>
    /// Root folder for CodingMaster AvgsOutput (CptAverage / PanelAverage CSVs).
    /// When set, Coding Summary Download packages these files with the Excel export.
    /// Mirrors CaptureDataApp / CodingMaster <c>Output.Avgs</c>.
    /// </summary>
    public string? Avgs { get; init; }

    /// <summary>
    /// Enables the Coding Summary page under Analytics menu.
    /// Defaults to true for backward compatibility.
    /// </summary>
    public bool EnableCoding { get; init; } = true;

    /// <summary>
    /// Enables the Prediction Analysis page under Analytics menu.
    /// Only labs with this key set to true should show or access the page.
    /// </summary>
    public bool EnablePrediction { get; init; } = false;

    /// <summary>
    /// Enables the Forecasting Summary page under Analytics menu.
    /// Only labs with this key set to true should show or access the page.
    /// </summary>
    public bool EnableForcast { get; init; } = false;

    /// <summary>
    /// Enables the Cash Forecast &amp; Performance page (the 13-week insurance cash forecast that will
    /// replace Forecasting Summary). Its mapping lives in <c>LRNMaster.dbo.CashForecastLabConfig</c>.
    /// Defaults to false.
    /// </summary>
    public bool EnableCashForecast { get; init; } = false;

    /// <summary>
    /// True when Cash Forecast has replaced Forecasting Summary for this lab: <see cref="EnableForcast"/> switched off
    /// while <see cref="EnableCashForecast"/> is on. The old page then leaves the menu and its links open Cash Forecast.
    /// Switching EnableForcast back on restores the old page.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ForecastingSummaryRetired => EnableCashForecast && !EnableForcast;

    /// <summary>
    /// Enables the Clinic Summary page under Analytics menu.
    /// Defaults to true for backward compatibility.
    /// </summary>
    public bool EnableClinicsummary { get; init; } = true;

    /// <summary>
    /// Enables the Sales Rep Summary page under Analytics menu.
    /// Defaults to true for backward compatibility.
    /// </summary>
    public bool EnableSalesRepsummary { get; init; } = true;

    /// <summary>
    /// Enables the Production Report page under Standard Reports menu.
    /// Defaults to true for backward compatibility.
    /// </summary>
    public bool EnableProductionReport { get; init; } = true;

    /// <summary>
    /// Enables the Production Summary Report page (SP-backed aggregate view).
    /// Only meaningful for NorthWest. Defaults to false.
    /// When true and the lab is NorthWest, a "Production Summary Report" page
    /// reads from pre-aggregated NW_* tables instead of querying ClaimLevelData directly.
    /// Filtered queries still hit the live tables.
    /// </summary>
    public bool EnableProductionSummaryReport { get; init; } = false;

    /// <summary>
    /// Enables the Collection Summary page under Standard Reports menu.
    /// Defaults to true for backward compatibility.
    /// </summary>
    public bool EnableCollectionReport { get; init; } = true;

    /// <summary>
    /// When <c>true</c>, the Collection Summary page loads the 13 tabs from the
    /// pre-aggregated <c>{prefix}_CS_*</c> snapshot tables (populated by the
    /// <c>usp_Refresh{prefix}_CS_*</c> stored procedures) instead of querying
    /// <c>ClaimLevelData</c> / <c>LineLevelData</c> directly.
    /// Live queries are used automatically whenever any filter is active.
    /// Resetting the filters restores the snapshot view.
    /// Defaults to false.
    /// </summary>
    public bool EnableCollectionSummaryReport { get; init; } = false;

    /// <summary>
    /// Folder that contains the pre-generated Collection Summary Excel file for this lab.
    /// When set and a <c>.xlsx</c> file exists in the folder, the "All Labs Collection Summary"
    /// download uses that pre-built file instead of querying the database.
    /// The most-recently modified <c>.xlsx</c> in the folder is selected automatically.
    /// When null or empty the All Labs export falls back to a live query for this lab.
    /// </summary>
    public string? CollectionSummaryExcelPath { get; init; }

    /// <summary>
    /// Optional per-lab Production Summary settings (rule selection, etc.).
    /// When null or when <see cref="ProductionSummaryConfig.Rule"/> is empty,
    /// the legacy default behavior is used (columns by FirstBilledDate).
    /// </summary>
    public ProductionSummaryConfig? ProductionSummary { get; init; }

    /// <summary>
    /// Optional per-lab Collection Summary settings.
    /// When null or when <see cref="CollectionSummaryConfig.Rule"/> is empty,
    /// the legacy default behavior is used.
    /// </summary>
    public CollectionSummaryConfig? CollectionSummary { get; init; }

    /// <summary>
    /// When <c>true</c>, the Revenue Dashboard loads KPIs and charts from
    /// pre-aggregated snapshot tables (populated by <c>dbo.usp_RefreshDashboard</c>)
    /// instead of querying <c>ClaimLevelData</c> / <c>LineLevelData</c> directly.
    /// Live queries are used automatically whenever any filter is active.
    /// Resetting filters restores the snapshot view.
    /// </summary>
    public bool UseDBDashboard { get; init; } = false;
}

/// <summary>
/// Per-lab settings that control how the Collection Summary Monthly Claim Volume
/// table is computed.
/// </summary>
public sealed class CollectionSummaryConfig
{
    /// <summary>
    /// Rule name (e.g. <c>Northwestlabs Rule</c>). Case-insensitive.
    /// When set to <c>Northwestlabs Rule</c>, the Monthly Claim Volume query:
    /// - groups columns by <c>CheckDate</c> Year/Month (existing behavior)
    /// - filters out rows with blank/invalid <c>PostedDate</c>
    /// - uses <c>PayerName_Raw</c> for payer drill-down grouping.
    /// </summary>
    public string? Rule { get; init; }

    /// <summary>
    /// Optional rule applied independently to the Weekly Claim Volume tab.
    /// When set to <c>Northwestlabs Rule</c> (case-insensitive), the Weekly
    /// Claim Volume query:
    /// - keeps the legacy source (ClaimLevelData by <c>CheckDate</c>) and
    ///   the legacy filter (<c>InsurancePayment &gt; 0</c>, paid statuses, last 4 Mon-Sun weeks),
    /// - groups payer drill-down rows by <c>PayerName_Raw</c> instead of the cleaned <c>PayerName</c>,
    /// - shows the Top 3 payers per panel ranked by <c>COUNT(DISTINCT ClaimID)</c>,
    /// - sorts panels by Grand Total encounters descending.
    /// When unset or empty the legacy weekly behavior (group by <c>PayerName</c>) is used.
    /// </summary>
    public string? Week { get; init; }
}

/// <summary>
/// Per-lab settings that control how the Monthly Claim Volume table
/// in the Production Report is computed. The <see cref="Rule"/> value
/// selects between alternative grouping/filter strategies.
/// </summary>
/// <remarks>
/// Supported rules:
/// <list type="bullet">
///   <item><c>Rule1</c> � Columns grouped by Year/Month of <c>ChargeEnteredDate</c>;
///   filter retains <c>FirstBilledDate IS NOT NULL</c> and <c>PayerName &lt;&gt; ''</c>;
///   rows ranked by <c>COUNT(DISTINCT ClaimID)</c> with Top 3 payer drill-down.
///   Used by PCRLabsofAmerica, Beech Tree, Phi Life, Rising Tides, InHealth, PCR CO, PCR AL.</item>
///   <item><c>Rule2</c> � Same as Rule1 (ChargeEnteredDate columns, Top 3 payer drill-down,
///   sort by Grand Total) but the row filter excludes any row whose <c>PayerName_Raw</c>
///   contains <c>None</c>, <c>Accu Labs</c>, <c>Client Bill</c>, <c>Client</c>, <c>Patient</c>,
///   or <c>Patient Pay</c>. <c>FirstBilledDate IS NOT NULL</c> is still required.
///   Used by Certus Laboratories.</item>
///   <item><c>Rule3</c> � Same as Rule1 (ChargeEnteredDate columns, Top 3 payer drill-down,
///   sort by Grand Total) with explicit filters <c>PayerName &lt;&gt; ''</c>,
///   <c>ChargeEnteredDate IS NOT NULL</c> and <c>FirstBilledDate IS NOT NULL</c>.
///   Row source is <c>PanelName</c> today; will switch to <c>PanelNameNew</c> when that
///   column is added. Used by Augustus Laboratories.</item>
///   <item><c>Rule4</c> � Currently identical to <c>Rule3</c> (same filters, ChargeEnteredDate
///   columns, <c>PanelName</c> fallback). Used by NorthWest. Exists as a distinct rule so it
///   can diverge from Rule3 later.</item>
///   <item><c>Rule5</c> � Identical to the legacy default: columns grouped by
///   <c>YEAR/MONTH(FirstBilledDate)</c>, filter <c>PayerName &lt;&gt; ''</c> and
///   <c>FirstBilledDate IS NOT NULL</c>, with Top 3 payer drill-down by
///   <c>COUNT(DISTINCT ClaimID)</c> sorted by Grand Total. Used by Cove and Elixir.</item>
/// </list>
/// When unset or empty the dashboard falls back to the legacy behavior
/// (columns grouped by <c>FirstBilledDate</c>).
/// </remarks>
public sealed class ProductionSummaryConfig
{
    /// <summary>Rule name (e.g. <c>Rule1</c>). Case-insensitive.</summary>
    public string? Rule { get; init; }

    /// <summary>
    /// Optional rule applied independently to the Weekly Claim Volume tab
    /// (e.g. <c>Rule2</c>, <c>Rule3</c>, <c>Rule4</c>, <c>Rule5</c>).
    /// Same semantics as <see cref="Rule"/>: selects the column date source
    /// (<c>FirstBilledDate</c> vs <c>ChargeEnteredDate</c>) and the row filter
    /// for the last-4-weeks pivot.
    /// When unset or empty the weekly tab falls back to <see cref="Rule"/>.
    /// Configured via the <c>"weekrule"</c> JSON key (case-insensitive binding).
    /// </summary>
    public string? WeekRule { get; init; }

    /// <summary>
    /// Optional week boundary used by the Weekly Claim Volume table.
    /// Accepted values (case-insensitive): <c>Mon to Sun</c> (default), <c>Tue to Mon</c>,
    /// <c>Wed to Tue</c>, <c>Thu to Wed</c>, <c>Fri to Thu</c>.
    /// When unset or unrecognized the dashboard uses Monday-to-Sunday weeks.
    /// </summary>
    public string? WeekRange { get; init; }
}