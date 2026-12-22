namespace LabMetricsDashboard.Models;

using LabMetricsDashboard.Services;

/// <summary>
/// View model for the Collection Summary page.
/// Contains the lab selector, filter state, and tab-specific result data.
/// Tabs: Monthly Claim Volume, Weekly Claim Volume,
///       Top 5 Insurance Reimbursement %, Top 5 Insurance Total Payments,
///       Panel Averages, Insurance vs Aging, Panel vs Payment,
///       Rep vs Payments, Insurance vs Payment %, CPT vs Payment %.
/// Some tabs may be unavailable for certain labs (placeholder for future gating).
/// </summary>
public sealed class CollectionSummaryViewModel
{
    public List<string> AvailableLabs { get; set; } = [];
    public string SelectedLab { get; set; } = string.Empty;

    /// <summary>Billed week / RunId / inserted-date banner (from LineClaimFileLogs).</summary>
    public AnalysisRangeInfo AnalysisRange { get; set; } = AnalysisRangeInfo.Empty;

    /// <summary>
    /// Active per-lab Collection Summary rule applied to the Monthly Claim Volume tab
    /// (e.g. <c>"Northwestlabs Rule"</c>). Null/empty when the lab uses the legacy default behavior.
    /// </summary>
    public string? CollectionSummaryRule { get; set; }

    // Filters (same dimensions as Production Report)
    public List<string> FilterPayerNames { get; set; } = [];
    public List<string> FilterPanelNames { get; set; } = [];
    public string? FilterFirstBillFrom { get; set; }
    public string? FilterFirstBillTo { get; set; }
    public string? FilterDosFrom { get; set; }
    public string? FilterDosTo { get; set; }
    public string? FilterCheckDateFrom { get; set; }
    public string? FilterCheckDateTo { get; set; }

    // Filter option lists
    public List<string> PayerNames { get; set; } = [];
    public List<string> PanelNames { get; set; } = [];

    public bool HasFilters => FilterPayerNames.Count > 0
        || FilterPanelNames.Count > 0
        || !string.IsNullOrWhiteSpace(FilterFirstBillFrom)
        || !string.IsNullOrWhiteSpace(FilterFirstBillTo)
        || !string.IsNullOrWhiteSpace(FilterDosFrom)
        || !string.IsNullOrWhiteSpace(FilterDosTo)
        || !string.IsNullOrWhiteSpace(FilterCheckDateFrom)
        || !string.IsNullOrWhiteSpace(FilterCheckDateTo);

    // ?? Monthly Claim Volume ?????????????????????????????????????
    public CollectionMonthlyVolumePivot MonthlyClaimVolume { get; set; } = CollectionMonthlyVolumePivot.Empty;

    /// <summary>Whether encounter counts are sourced from LineLevelData for this lab.</summary>
    public bool UsesLineEncounters { get; set; }

    // ?? Weekly Claim Volume ??????????????????????????????????????
    public CollectionWeeklyVolumePivot WeeklyClaimVolume { get; set; } = CollectionWeeklyVolumePivot.Empty;

    // ?? Top 5 Insurance Reimbursement % ?????????????????????????
    public List<InsuranceReimbursementRow> Top5Reimbursement { get; set; } = [];

    // ?? Top 5 Insurance Total Payments ??????????????????????????
    public List<InsuranceTotalPaymentRow> Top5TotalPayments { get; set; } = [];

    /// <summary>Whether the Top 5 Total Payments tab is available for the selected lab.</summary>
    public bool ShowTop5TotalPayments { get; set; } = true;

    // ?? Insurance vs Aging ??????????????????????????????????????
    public List<InsuranceAgingRow> InsuranceAging { get; set; } = [];

    // ?? Panel vs Payment ????????????????????????????????????????
    public List<PanelPaymentRow> PanelPayments { get; set; } = [];

    // ?? Insurance vs Payment % ??????????????????????????????????
    public List<InsurancePaymentPctRow> InsurancePaymentPct { get; set; } = [];

    // ?? Insurance vs Payment (snapshot pivot from {prefix}_CS_InsuranceVsPayment) ?????????????
    public List<InsuranceVsPaymentRow> InsuranceVsPayment { get; set; } = [];

    /// <summary>
    /// Whether the "Insurance Vs Payment" snapshot tab is available for the selected lab.
    /// Northwest already shows month-pivoted data inside the "Insurance vs Payment %" tab,
    /// so this secondary tab is hidden for that lab.
    /// </summary>
    public bool ShowInsuranceVsPayment { get; set; }

    /// <summary>Augustus Collection Report ranks insurance pivots by Count of ClaimID, not SUM(InsurancePayment).</summary>
    public bool IsAugustusLab =>
        SelectedLab.Equals("Augustus_Labs", StringComparison.OrdinalIgnoreCase)
        || SelectedLab.Equals("Augustus", StringComparison.OrdinalIgnoreCase);

    /// <summary>Cove Collection Insurance Vs Payments is payer-flat (no CheckDate month columns).</summary>
    public bool IsCoveLab =>
        SelectedLab.Equals("Cove", StringComparison.OrdinalIgnoreCase)
        || SelectedLab.Contains("Cove", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// InHealth DTR: Insurance Vs Payments is payer totals only; Insurance vs Payment %,
    /// CPT vs Payment % and Genetics vs ID Avg show Average of PaymentPercent.
    /// </summary>
    public bool IsInHealthDtrLab => LabCollectionPrefix.IsInHealthDtr(SelectedLab);

    /// <summary>
    /// Analyze Pathology: rows arrive ranked and sorted (claim count) from the SPs, and
    /// averages / percentages come from the SPs, so views must not re-sort or recompute them.
    /// </summary>
    public bool UsesSpCollectionLogic => LabCollectionPrefix.UsesSpCollectionLogic(SelectedLab);

    /// <summary>WellHealth: SP-only logic with its own filters, sorts and labels.</summary>
    public bool IsWellHealthLab => LabCollectionPrefix.IsWellHealth(SelectedLab);

    /// <summary>Analyze Pathology: CPT vs Payment % on Line Level Data (Sum of Units, Average Payment %).</summary>
    public bool IsAnalyzePathologyLab => LabCollectionPrefix.IsAnalyzePathology(SelectedLab);

    /// <summary>CoreBio: SP-only logic with the CoreBio sheet's filters and labels.</summary>
    public bool IsCoreBioLab => LabCollectionPrefix.IsCoreBio(SelectedLab);

    /// <summary>Texas Diagnostic: CoreBio Collection layout with the Texas sheet's filters and labels.</summary>
    public bool IsTexasDiagnosticLab => LabCollectionPrefix.IsTexasDiagnostic(SelectedLab);

    /// <summary>PNC: Texas Diagnostic's Collection layout with Wednesday–Tuesday weeks and CheckDate from 2024.</summary>
    public bool IsPncLab => LabCollectionPrefix.IsPnc(SelectedLab);

    public bool IsVariantXLab => LabCollectionPrefix.IsVariantX(SelectedLab);

    /// <summary>Texas Diagnostic or PNC: top 5 payers, payer x CheckDate month Insurance Vs Payment, claim-count sorts.</summary>
    public bool UsesTexasCollectionLayout => LabCollectionPrefix.UsesTexasCollectionLayout(SelectedLab);

    /// <summary>CoreBio or Texas Diagnostic: CheckDate months, No Response Vs Aging, line-level CPT units.</summary>
    public bool UsesCoreBioCollectionLayout => LabCollectionPrefix.UsesCoreBioCollectionLayout(SelectedLab);

    /// <summary>Status Summary, Provider and Rep Vs Payment tabs / sheets.</summary>
    public bool ShowStatusProviderSummaries => LabCollectionPrefix.ShowsStatusProviderSummaries(SelectedLab);

    /// <summary>NorthWest: client-logic labels, claim-count sorts and the Women's Health Panel breakdown.</summary>
    public bool IsNorthWestLab => LabCollectionPrefix.IsNorthWest(SelectedLab);

    /// <summary>Panel Vs Payment with Billed / Paid claim counts and amounts per billed month (NorthWest, Cove).</summary>
    public bool UsesBilledPaidPanelPayment => LabCollectionPrefix.UsesBilledPaidPanelPayment(SelectedLab);

    /// <summary>Date-basis Avg Payments tabs are titled "Panel Averages - by DOS / by Check Date".</summary>
    public bool UsesPanelAveragesTitles => LabCollectionPrefix.UsesPanelAveragesTitles(SelectedLab);

    /// <summary>Insurance pivots (Insurance / Payer Vs Payment, Panel Vs Payment) sorted by claim count.</summary>
    public bool SortsPaymentPivotsByClaims => IsAugustusLab || IsNorthWestLab || UsesTexasCollectionLayout;

    /// <summary>Women's Health Panel breakdown (NorthWest).</summary>
    public WomensHealthBreakdownResult WomensHealthBreakdown { get; set; } = WomensHealthBreakdownResult.Empty;

    /// <summary>Panel Average tab (see <see cref="LabCollectionPrefix.ShowsPanelAverage"/>).</summary>
    public bool ShowPanelAverage => LabCollectionPrefix.ShowsPanelAverage(SelectedLab);

    /// <summary>"Posted Date" (PaymentPostedDate) or "Check Date".</summary>
    public string PostedDateLabel => LabCollectionPrefix.CollectionPostedDateLabel(SelectedLab);

    /// <summary>Base filter of the Monthly Claim Volume tab (its footer), shown when the tab has no rows.</summary>
    public string MonthlyClaimVolumeFilterText =>
        IsPncLab ? "InsurancePayment > 0 \u00B7 CheckDate from 2024 to the week-range end date"
        : IsCoreBioLab ? "InsurancePayment > 0 \u00B7 PaymentPostedDate is a valid date"
        : UsesCoreBioCollectionLayout ? $"InsurancePayment > 0 \u00B7 CheckDate in {DateTime.Today.Year - 1} or {DateTime.Today.Year}"
        : IsWellHealthLab ? "InsurancePayment > 0 \u00B7 PaymentPostedDate is a valid date"
        : UsesSpCollectionLogic ? "InsurancePayment \u2260 0 \u00B7 PaymentPostedDate is a valid date"
        : IsNorthWestLab ? "InsurancePayment > 0 \u00B7 NWLCollectionPostedDate is a valid date"
        : "InsurancePayment > 0 \u00B7 CheckDate is a valid date";

    /// <summary>Base filter of the Weekly Claim Volume tab (its footer), shown when the tab has no rows.</summary>
    public string WeeklyClaimVolumeFilterText =>
        IsNorthWestLab ? "InsurancePayment > 0 \u00B7 PostedWeek, else Check Date, in the last 4 Thursday\u2013Wednesday weeks"
        : IsAugustusLab ? "InsurancePayment > 0 \u00B7 PostedWeek not blank"
        : IsPncLab ? "InsurancePayment > 0 \u00B7 DepositWeek not blank \u00B7 last 4 Wednesday\u2013Tuesday weeks of Check Date"
        : IsCoreBioLab ? "InsurancePayment > 0 \u00B7 last 4 Wednesday\u2013Tuesday weeks of PaymentPostedDate"
        : UsesCoreBioCollectionLayout ? "InsurancePayment > 0 \u00B7 DepositWeek not blank"
        : IsWellHealthLab ? "InsurancePayment > 0 \u00B7 PaymentPostedDate in the last 4 completed Monday\u2013Sunday weeks"
        : UsesSpCollectionLogic ? "InsurancePayment \u2260 0 \u00B7 PaymentPostedDate in the last 4 completed Monday\u2013Sunday weeks"
        : "InsurancePayment > 0 \u00B7 ClaimStatus IN (Fully Paid, Partially Paid, Paid-Client) \u00B7 PostingDate in the last 4 weeks";

    // ?? CPT vs Payment % ???????????????????????????????????????
    public List<CptPaymentPctRow> CptPaymentPct { get; set; } = [];

    // ?? Panel Averages ????????????????????????????????????????????
    public List<PanelAveragesRow> PanelAverages { get; set; } = [];
    public PanelAveragesMetrics? PanelAveragesGrandTotal { get; set; }

    // ?? Average Payments (Per Panel | Last 6 Months | Posted Date) ???
    public PanelAveragesResult AvgPayments { get; set; } = new PanelAveragesResult([]);

    /// <summary>Same Avg Payments metrics restricted to the latest 3 posted months.</summary>
    public PanelAveragesResult AvgPaymentsLast3Months { get; set; } = new PanelAveragesResult([]);

    /// <summary>
    /// Client-logic 6-month Avg Payments windowed on DateOfService. Used with
    /// <see cref="ShowAvgPaymentsByDateBasis"/>, where <see cref="AvgPayments"/> holds the CheckDate version.
    /// </summary>
    public PanelAveragesResult AvgPaymentsDos { get; set; } = new PanelAveragesResult([]);

    /// <summary>
    /// Avg Payments split into DOS and CheckDate tabs / sheets, with "Last 3 Months" hidden (Rising Tides).
    /// </summary>
    public bool ShowAvgPaymentsByDateBasis { get; set; }

    /// <summary>"Avg Payments Last 3 Months" tab / sheet (hidden for date-basis labs and Analyze Pathology).</summary>
    public bool ShowAvgPaymentsLast3Months =>
        !ShowAvgPaymentsByDateBasis && LabCollectionPrefix.ShowsAvgPaymentsLast3Months(SelectedLab);

    public RepPaymentResult RepPayments { get; set; } = new([]);

    // ?? Status Summary ????????????????????????????????????????????
    public StatusSummaryResult StatusSummary { get; set; } = StatusSummaryResult.Empty;

    public ProviderSummaryResult ProviderSummary { get; set; } = ProviderSummaryResult.Empty;

    // Genetics vs ID Avg (Rising Tides)
    public GeneticsVsIdAvgResult GeneticsVsIdAvg { get; set; } = GeneticsVsIdAvgResult.Empty;

    /// <summary>Whether the "Genetics vs ID Avg" tab / sheet is available for the selected lab.</summary>
    public bool ShowGeneticsVsIdAvg { get; set; }

    /// <summary>
    /// True when the page was rendered from the pre-aggregated <c>{prefix}_CS_*</c> snapshot
    /// tables (fast path, no filters active). False when the data was queried live from
    /// <c>ClaimLevelData</c> / <c>LineLevelData</c>.
    /// </summary>
    public bool IsAggregateMode { get; set; }

    /// <summary>
    /// True when the selected lab has <c>EnableCollectionSummaryReport</c> set to true and a
    /// known table prefix. Indicates that aggregate snapshots are available for fast loads.
    /// </summary>
    public bool SupportsAggregateMode { get; set; }

    /// <summary>
    /// Most recent <c>RefreshedAt</c> timestamp across the aggregate snapshot tables consulted
    /// for this page render. Null when the page was rendered live.
    /// </summary>
    public DateTime? AggregateRefreshedAt { get; set; }

    /// <summary>Error message when the DB query fails or is unavailable.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// When true, tab panes that were not pre-loaded will fetch their content lazily via AJAX
    /// the first time the tab is activated. This is set when the page is rendered in live mode
    /// (not from aggregates) to avoid blocking the initial page load on heavy ClaimLevel/LineLevel queries.
    /// </summary>
    public bool LazyLoadTabs { get; set; }
}

// ?? Status Summary types ??????????????????????????????????????????????????????

/// <summary>Level-3 leaf: one PayerName_Raw within a ClaimStatus?CPT branch.</summary>
public sealed record StatusSummaryPayerRow(
    string  PayerName,
    int     NoClaims,
    decimal InsurancePayments,
    decimal InsuranceBalance,
    decimal PatientBalance,
    decimal ChargeAmount = 0m);

/// <summary>Level-3 leaf: one CPTCodeXUnitsXModifier within a ClaimStatus → Panel branch.</summary>
public sealed class StatusSummaryCptRow
{
    public required string CptCode           { get; set; }
    public int     NoClaims                  { get; set; }
    public decimal ChargeAmount              { get; set; }
    public decimal InsurancePayments         { get; set; }
    public decimal InsuranceBalance          { get; set; }
    public decimal PatientBalance            { get; set; }
    public List<StatusSummaryPayerRow> Payers { get; set; } = [];
}

/// <summary>Level-2: one PanelName within a ClaimStatus group, with CPT drill-down.</summary>
public sealed class StatusSummaryPanelRow
{
    public required string PanelName         { get; set; }
    public int     NoClaims                  { get; set; }
    public decimal ChargeAmount              { get; set; }
    public decimal InsurancePayments         { get; set; }
    public decimal InsuranceBalance          { get; set; }
    public decimal PatientBalance            { get; set; }
    public List<StatusSummaryCptRow> CptRows { get; set; } = [];
}

/// <summary>Level-1: one ClaimStatus group, aggregated with nested Panel → CPT drill-down.</summary>
public sealed class StatusSummaryClaimRow
{
    public required string ClaimStatus          { get; set; }
    public int     NoClaims                     { get; set; }
    public decimal ChargeAmount                 { get; set; }
    public decimal InsurancePayments            { get; set; }
    public decimal InsuranceBalance             { get; set; }
    public decimal PatientBalance               { get; set; }
    public List<StatusSummaryPanelRow> PanelRows { get; set; } = [];
}

/// <summary>
/// Full Status Summary result: 3-level hierarchy (ClaimStatus?CPT?Payer) + Grand Total.
/// Sorted by NoClaims descending at every level.
/// </summary>
public sealed class StatusSummaryResult
{
    public static readonly StatusSummaryResult Empty = new();
    public List<StatusSummaryClaimRow> Rows  { get; set; } = [];
    public int     GrandNoClaims             { get; set; }
    public decimal GrandChargeAmount         { get; set; }
    public decimal GrandInsurancePayments    { get; set; }
    public decimal GrandInsuranceBalance     { get; set; }
    public decimal GrandPatientBalance       { get; set; }
    public bool    HasData                   => Rows.Count > 0;

    /// <summary>
    /// The SP returns ChargeAmount (NorthWest): a Sum of ChargeAmount column is shown
    /// before Sum of InsurancePayment.
    /// </summary>
    public bool    HasChargeAmount           { get; set; }

    /// <summary>False when the SP returns no PanelName (ClaimStatus → CPT → Payer).</summary>
    public bool    HasPanelLevel             => Rows.Any(r => r.PanelRows.Any(p => !string.IsNullOrWhiteSpace(p.PanelName)));
}

/// <summary>One ClaimStatus row of the Women's Health Panel breakdown (NorthWest).</summary>
public sealed record WomensHealthBreakdownRow(
    string  ClaimStatus,
    int     NoOfClaims,
    decimal ChargeAmount,
    decimal InsurancePayment,
    decimal InsuranceBalance);

/// <summary>Women's Health Panel breakdown: PanelType = Women's Health, rows by ClaimStatus.</summary>
public sealed class WomensHealthBreakdownResult
{
    public static readonly WomensHealthBreakdownResult Empty = new();
    public List<WomensHealthBreakdownRow> Rows { get; set; } = [];
    public bool HasData => Rows.Count > 0;
}

// Genetics vs ID Avg types

/// <summary>
/// One Panelname row: Count of ClaimID, Sum of InsurancePayment, Sum / Count.
/// <see cref="AvgPaymentPct"/> (Average of PaymentPercent, in points) is set only for labs
/// whose SP returns it (InHealth DTR).
/// </summary>
public sealed record GeneticsVsIdAvgRow(string PanelName, int ClaimCount, decimal CarrierPayment, decimal? AvgPaymentPct = null)
{
    public decimal AveragePayment => ClaimCount == 0 ? 0m : CarrierPayment / ClaimCount;
}

/// <summary>One ClaimStatus-filtered pivot, rows sorted by CarrierPayment descending.</summary>
public sealed class GeneticsVsIdAvgBlock
{
    public List<GeneticsVsIdAvgRow> Rows { get; set; } = [];
    public int     TotalClaims  => Rows.Sum(r => r.ClaimCount);
    public decimal TotalPayment => Rows.Sum(r => r.CarrierPayment);
    public decimal TotalAverage => TotalClaims == 0 ? 0m : TotalPayment / TotalClaims;
    public bool    HasPaymentPct => Rows.Any(r => r.AvgPaymentPct.HasValue);
    /// <summary>Claim-weighted Average of PaymentPercent (every claim carries a PaymentPercent).</summary>
    public decimal TotalAvgPaymentPct => TotalClaims == 0 ? 0m
        : Rows.Sum(r => (r.AvgPaymentPct ?? 0m) * r.ClaimCount) / TotalClaims;
}

/// <summary>
/// "Genetics vs ID Avg": the same Panelname pivot filtered to ClaimStatus = Fully Paid,
/// and to ClaimStatus &lt;&gt; No Response.
/// </summary>
public sealed class GeneticsVsIdAvgResult
{
    public static readonly GeneticsVsIdAvgResult Empty = new();
    public GeneticsVsIdAvgBlock FullyPaid           { get; set; } = new();
    public GeneticsVsIdAvgBlock ExcludingNoResponse { get; set; } = new();
    public bool HasData => FullyPaid.Rows.Count > 0 || ExcludingNoResponse.Rows.Count > 0;
}

/// <summary>
/// One row in the "Top 5 Insurance Reimbursement %" table.
/// Ranked by unique visit (AccessionNumber) count descending.
/// </summary>
public sealed record InsuranceReimbursementRow(
    int Rank,
    string PayerName,
    decimal SumInsurancePayment,
    decimal SumChargeAmount,
    int UniqueVisitCount,
    decimal? PaymentPctFromSp = null,
    decimal? TotalPaymentPctFromSp = null)
{
    /// <summary>Reimbursement % = SUM(InsurancePayment) / SUM(ChargeAmount) × 100.</summary>
    public decimal ReimbursementPct => PaymentPctFromSp ?? (SumChargeAmount == 0
        ? 0m
        : Math.Round(SumInsurancePayment / SumChargeAmount * 100m, 2));
}

/// <summary>
/// One row in the "Top 5 Insurance Total Payments" table.
/// Ranked by unique visit (VisitNumber) count descending.
/// </summary>
public sealed record InsuranceTotalPaymentRow(
    int Rank,
    string PayerName,
    decimal TotalPayments,
    int UniqueVisitCount);

/// <summary>
/// One row in the "Insurance vs Aging" pivot table.
/// Aging buckets are derived from DaysToDOS:
///   Current (&lt;30), 30+, 60+, 90+, 120+.
/// Source: ClaimLevelData where ClaimStatus = 'No Response'.
/// </summary>
public sealed record InsuranceAgingRow(
    string PayerName,
    int ClaimsCurrent,
    decimal BalanceCurrent,
    int Claims30,
    decimal Balance30,
    int Claims60,
    decimal Balance60,
    int Claims90,
    decimal Balance90,
    int Claims120,
    decimal Balance120,
    int ClaimsTotal,
    decimal BalanceTotal,
    // Billing source (Augustus: ClaimLevelData.Source, e.g. "IRCM").
    // Empty for labs whose Insurance vs Aging SP does not return a Source column.
    string Source = "");

/// <summary>
/// One row in the "Panel vs Payment" table.
/// Source: ClaimLevelData where InsurancePayment &gt; 0.
/// Grouped by PanelName, sorted by SUM(InsurancePayment) descending.
/// NorthWest: month = ChargeEnteredDate; NoOfClaims / InsurancePayments are the paid
/// (InsurancePayment &gt; 0) values and BilledClaims / BilledCharges the BilledUnbilled = Billed values.
/// </summary>
public sealed record PanelPaymentRow(
string PanelName,
int NoOfClaims,
decimal InsurancePayments,
int BillYear = 0,
int BillMonth = 0,
int BilledClaims = 0,
decimal BilledCharges = 0m);

/// <summary>
/// One row in the "Insurance vs Payment %" table.
/// Source: ClaimLevelData where InsurancePayment &gt; 0.
/// Payment % is SUM(InsurancePayment)/SUM(ChargeAmount) only for
/// ClaimStatus IN ('Fully Paid','Partially Paid').
/// Sorted by SUM(InsurancePayment) descending.
/// </summary>
public sealed record InsurancePaymentPctRow(
    int? SummaryId,
    string PayerName,
    int TotalClaims,
    decimal InsurancePayments,
    decimal PaidInsurancePayment,
    decimal PaidChargeAmount,
    int? PanelGroupCount = null,
    int? NoOfPaidClaims = null,
    DateTime? RefreshedAt = null,
    int? BillYear = null,
    int? BillMonth = null,
    decimal? SnapshotPaymentPct = null,
    bool SnapshotPctIsPoints = false,
    decimal? TotalPaymentPctFromSp = null)
{
    /// <summary>Payment % = SUM(InsurancePayment) / SUM(ChargeAmount) × 100 (same as Reimbursement Rate). Ignores file PaymentPercent when charges are present.</summary>
    public decimal PaymentPct
    {
        get
        {
            if (PaidChargeAmount != 0m)
                return Math.Round(PaidInsurancePayment / PaidChargeAmount * 100m, 2);
            if (SnapshotPctIsPoints)
                return SnapshotPaymentPct ?? 0m;
            var snap = SnapshotPaymentPct ?? 0m;
            if (snap == 0m) return 0m;
            return snap is > 0m and <= 1m ? Math.Round(snap * 100m, 2) : snap;
        }
    }
}

/// <summary>
/// One row in the "Insurance Vs Payment" snapshot pivot.
/// Source: <c>{prefix}_CS_InsuranceVsPayment</c> aggregate table (e.g. <c>Cove_CS_InsuranceVsPayment</c>).
/// One row per Payer + BillYear + BillMonth combination.
/// </summary>
public sealed record InsuranceVsPaymentRow(
    string PayerName,
    int BillYear,
    int BillMonth,
    int NoOfPaidClaims,
    decimal InsurancePayment,
    decimal PaymentPct,
    decimal? TotalPaymentPctFromSp = null);

/// <summary>
/// One row in the "CPT vs Payment %" table.
/// Source: LineLevelData (all rows).
/// Payment % is SUM(InsurancePayment)/SUM(ChargeAmount) only for
/// ClaimStatus IN ('Fully Paid','Partially Paid').
/// Sorted by SUM(Units) descending.
/// </summary>
public sealed record CptPaymentPctRow(
    string CptCode,
    decimal SumServiceUnits,
    decimal PaidInsurancePayment,
    decimal PaidChargeAmount,
    decimal? SnapshotPaymentPct = null,
    // Analyze Pathology Panel -> CPT hierarchy: IsPanelRow marks the panel subtotal row,
    // CPT rows carry their panel in PanelName. SumServiceUnits holds the claim count there.
    string? PanelName = null,
    bool IsPanelRow = false,
    bool SnapshotPctIsPoints = false,
    decimal? TotalPaymentPctFromSp = null,
    // Panel -> CPT hierarchy: the SP returns Sum of InsurancePayment (held in PaidInsurancePayment).
    bool HasInsurancePayment = false,
    // Panel -> CPT hierarchy: the SP returns Sum of Units and Sum of ChargeAmount (held in
    // PaidChargeAmount) and no Payment %.
    bool HasChargeAmount = false)
{
    /// <summary>
    /// Payment % = SUM(InsurancePayment) / SUM(ChargeAmount) × 100.
    /// Prefer the paid-amount ratio when those columns are populated. Otherwise
    /// use the snapshot percent (0–100 points, or 0–1 ratio).
    /// </summary>
    public decimal PaymentPct
    {
        get
        {
            if (PaidChargeAmount != 0m)
                return Math.Round(PaidInsurancePayment / PaidChargeAmount * 100m, 2);
            if (SnapshotPctIsPoints)
                return SnapshotPaymentPct ?? 0m;
            var snap = SnapshotPaymentPct ?? 0m;
            if (snap == 0m) return 0m;
            return snap is > 0m and <= 1m ? Math.Round(snap * 100m, 2) : snap;
        }
    }
}

// ?? Monthly Claim Volume pivot types ???????????????????????????

/// <summary>
/// Represents a Year + Month column group in the Collection Monthly Volume pivot.
/// </summary>
public sealed record CollectionMonthlyPeriod(int Year, int Month)
{
    public string Key => $"{Year:D4}-{Month:D2}";
    public string MonthLabel => new DateTime(Year, Month, 1).ToString("MMM");
}

/// <summary>
/// A single cell: encounter count + insurance paid amount
/// for one Panel (or Payer drill-down) in one Year/Month.
/// </summary>
public sealed record CollectionMonthlyCell(int EncounterCount, decimal InsurancePaidAmount)
{
    public decimal AveragePaidAmount => EncounterCount == 0 ? 0m : InsurancePaidAmount / EncounterCount;
}

/// <summary>Year-level subtotal across all months in that year.</summary>
public sealed record CollectionYearTotal(int EncounterCount, decimal InsurancePaidAmount)
{
    public decimal AveragePaidAmount => EncounterCount == 0 ? 0m : InsurancePaidAmount / EncounterCount;
}

/// <summary>
/// Top-payer drill-down sub-row under a panel row.
/// </summary>
public sealed class CollectionPayerDrillDown
{
    public required string PayerName { get; set; }
    /// <summary>1-based rank of this payer within the panel (DB-computed or position-based for live queries).</summary>
    public byte PayerRank { get; set; }
    public Dictionary<string, CollectionMonthlyCell> ByMonth { get; set; } = [];
    public Dictionary<int, CollectionYearTotal> ByYear { get; set; } = [];
    public int TotalEncounters { get; set; }
    public decimal TotalInsurancePaid { get; set; }
    public decimal TotalAveragePaidAmount => TotalEncounters == 0 ? 0m : TotalInsurancePaid / TotalEncounters;
}

/// <summary>
/// One panel row in the Collection Monthly Claim Volume pivot table.
/// </summary>
public sealed class CollectionPanelRow
{
    public required string PanelName { get; set; }
    public Dictionary<string, CollectionMonthlyCell> ByMonth { get; set; } = [];
    public Dictionary<int, CollectionYearTotal> ByYear { get; set; } = [];
    public int TotalEncounters { get; set; }
    public decimal TotalInsurancePaid { get; set; }
    public decimal TotalAveragePaidAmount => TotalEncounters == 0 ? 0m : TotalInsurancePaid / TotalEncounters;
    public List<CollectionPayerDrillDown> TopPayers { get; set; } = [];
}

/// <summary>
/// Fully assembled pivot for the "Monthly Claim Volume" tab on the Collection Summary page.
/// </summary>
public sealed class CollectionMonthlyVolumePivot
{
    public static readonly CollectionMonthlyVolumePivot Empty = new();
    public List<CollectionMonthlyPeriod> Periods { get; set; } = [];
    public List<int> Years { get; set; } = [];
    public List<CollectionPanelRow> PanelRows { get; set; } = [];
    public Dictionary<string, CollectionMonthlyCell> GrandTotalByMonth { get; set; } = [];
    public Dictionary<int, CollectionYearTotal> GrandTotalByYear { get; set; } = [];
    public int GrandTotalEncounters { get; set; }
    public decimal GrandTotalInsurancePaid { get; set; }
    public decimal GrandTotalAveragePaidAmount => GrandTotalEncounters == 0 ? 0m : GrandTotalInsurancePaid / GrandTotalEncounters;
    public bool HasData => PanelRows.Count > 0;
}

// ?? Weekly Claim Volume pivot types ??????????????????????????????

/// <summary>
/// Fully assembled pivot for the "Weekly Claim Volume" tab on the Collection Summary page.
/// Columns are the last 4 posting-date weeks + Grand Total.
/// </summary>
public sealed class CollectionWeeklyVolumePivot
{
    public static readonly CollectionWeeklyVolumePivot Empty = new();
    public List<CollectionWeekBucket> Weeks { get; set; } = [];
    public List<CollectionWeeklyPanelRow> PanelRows { get; set; } = [];
    public Dictionary<string, CollectionMonthlyCell> GrandTotalByWeek { get; set; } = [];
    public int GrandTotalEncounters { get; set; }
    public decimal GrandTotalInsurancePaid { get; set; }
    public decimal GrandTotalAveragePaidAmount => GrandTotalEncounters == 0 ? 0m : GrandTotalInsurancePaid / GrandTotalEncounters;
    public bool HasData => PanelRows.Count > 0;
}

// ?? Rep vs Payments pivot types ?????????????????????????????????

