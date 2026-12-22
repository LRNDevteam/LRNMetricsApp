namespace LabMetricsDashboard.Services;

/// <summary>
/// Describes the pre-aggregated output table schema used by
/// <see cref="SqlLabProductionSummaryRepository"/> for a specific lab.
/// Each lab that has its own SP-generated aggregate tables (06�11 scripts)
/// gets one of these records registered in DI.
/// </summary>
/// <param name="Prefix">
/// Table-name prefix, e.g. <c>"Cert_"</c>, <c>"Cove_"</c>, <c>"Elix_"</c>,
/// <c>"PCR_"</c>, <c>"BT_"</c>, <c>"RT_"</c>.
/// </param>
/// <param name="UnbilledAgingRowKey">
/// Column name for the row-group key in the UnbilledAging table.
/// <c>"PanelName"</c> for most labs; <c>"PayerName"</c> for Certus.
/// </param>
/// <param name="UnbilledAgingBucketCol">
/// Column name for the aging bucket in the UnbilledAging table.
/// Typically <c>"AgingBucket"</c>, <c>"AgingDOS"</c>, or <c>"Aging"</c>.
/// </param>
/// <param name="UnbilledAgingHasCharges">
/// <c>true</c> when a <c>TotalCharges</c> column exists in the UnbilledAging table.
/// </param>
/// <param name="HasCodingTables">
/// <c>true</c> when <c>{Prefix}CodingPanelSummary</c> and
/// <c>{Prefix}CodingCPTDetail</c> exist.
/// <c>false</c> for Certus (no coding SP).
/// </param>
public record LabSummaryTableConfig(
    string Prefix,
    string UnbilledAgingRowKey,
    string UnbilledAgingBucketCol,
    bool   UnbilledAgingHasCharges,
    bool   HasCodingTables)
{
    /// <summary>
    /// <c>true</c> when ALL of the lab's Production Summary read stored procedures
    /// (<c>usp_Get{Prefix}MonthlyBilledProductionSummary</c>,
    /// <c>usp_Get{Prefix}WeeklyBilledProductionSummary</c>,
    /// <c>usp_Get{Prefix}CodingBreakdown</c>,
    /// <c>usp_Get{Prefix}PayerBreakdown</c>,
    /// <c>usp_Get{Prefix}PayerByPanel</c>,
    /// <c>usp_Get{Prefix}UnbilledAging</c>,
    /// <c>usp_Get{Prefix}CPTBreakdown</c>) accept the standard filter parameter
    /// contract and aggregate live from <c>dbo.ClaimLevelData</c> /
    /// <c>dbo.LineLevelData</c> when filters are supplied. When <c>false</c>,
    /// <see cref="SqlLabProductionSummaryRepository"/> falls back to the legacy
    /// direct-<c>SELECT</c> against the snapshot tables (no filter support) and
    /// the controller routes the filtered Monthly/Weekly path through
    /// <see cref="IProductionReportRepository"/>.
    /// </summary>
    public bool SupportsFilteredMonthlyWeeklySp { get; init; }

    /// <summary>
    /// <c>true</c> when the Monthly/Weekly Production Summary panels and their
    /// top-3 payers are ordered by total charge amount instead of claim count.
    /// </summary>
    public bool SortByCharges { get; init; }

    /// <summary>
    /// <c>true</c> when the CPT Breakdown is totals only (no month/year columns):
    /// <c>usp_Get{Prefix}CPTBreakdownTotals</c> returns CPT rows in display order plus the
    /// Grand Total row (RowType, CPTCode, ClaimCount, TotalCharges, SortOrder).
    /// </summary>
    public bool CptTotalsOnly { get; init; }

    /// <summary>
    /// <c>true</c> when CPT Breakdown rows are ordered by Count of CPT (largest first)
    /// instead of CPT code. The web page and Download Excel both keep this row order.
    /// </summary>
    public bool CptSortByCount { get; init; }

    /// <summary>
    /// Payers shown under each panel in the Monthly / Weekly Production Summary.
    /// The lab's read SPs must return at least this many ranked payers per panel.
    /// </summary>
    public int TopPayerCount { get; init; } = 3;

    /// <summary>
    /// <c>true</c> when the Production filter dropdowns come from
    /// <c>usp_Get{Prefix}ProductionFilterOptions</c> (result set 1 = payers, 2 = panels)
    /// instead of reading the snapshot tables directly.
    /// </summary>
    public bool HasFilterOptionsSp { get; init; }

    // ?? Static per-lab configs ????????????????????????????????????????????

    /// <summary>Certus Labs � prefix <c>Cert_</c>. Row key = PayerName. Supports coding tables/read SPs.</summary>
    public static readonly LabSummaryTableConfig Certus =
        new("Cert_", "PayerName",  "Aging",       UnbilledAgingHasCharges: true,  HasCodingTables: true)
        { SupportsFilteredMonthlyWeeklySp = true };

    /// <summary>COVE Labs � prefix <c>Cove_</c>. Aging table stores TotalCharges (SUM ChargeAmount).</summary>
    public static readonly LabSummaryTableConfig Cove =
        new("Cove_", "PanelName",  "AgingDOS",    UnbilledAgingHasCharges: true,  HasCodingTables: true)
        { SupportsFilteredMonthlyWeeklySp = true };

    /// <summary>Elixir Labs � prefix <c>Elix_</c>.</summary>
    public static readonly LabSummaryTableConfig Elixir =
        new("Elix_", "PanelName",  "AgingBucket", UnbilledAgingHasCharges: true,  HasCodingTables: true)
        { SupportsFilteredMonthlyWeeklySp = true };

    /// <summary>
    /// VariantX Labs — prefix <c>VarX_</c>. Client sheet: billed = FirstBilledDate is a date,
    /// Monthly/Payer columns by FirstBilledDate (weekly = Thursday–Wednesday of FirstBilledDate,
    /// top 3 payers). CPT Breakdown is totals only: LineLevel SUM(Units) + SUM(ChargeAmount),
    /// no default filter, sorted by Claim Count.
    /// Coding / Unbilled Aging tabs are hidden (not on the sheet).
    /// </summary>
    public static readonly LabSummaryTableConfig VariantX =
        new("VarX_", "PanelName",  "AgingBucket", UnbilledAgingHasCharges: true,  HasCodingTables: true)
        { SupportsFilteredMonthlyWeeklySp = true, CptTotalsOnly = true };

    /// <summary>Analyze Pathology — prefix <c>AnP_</c> (VariantX clone; Production Summary per client sheet, Mon–Sun weeks).</summary>
    public static readonly LabSummaryTableConfig AnalyzePathology =
        new("AnP_",  "PanelName",  "AgingBucket", UnbilledAgingHasCharges: true,  HasCodingTables: true)
        { SupportsFilteredMonthlyWeeklySp = true, CptTotalsOnly = true };

    /// <summary>WellHealth — prefix <c>WH_</c> (Analyze Pathology clone; billed = First Billed Date not blank, Mon–Sun weeks).</summary>
    public static readonly LabSummaryTableConfig WellHealth =
        new("WH_",   "PanelName",  "AgingBucket", UnbilledAgingHasCharges: true,  HasCodingTables: true)
        { SupportsFilteredMonthlyWeeklySp = true, CptTotalsOnly = true };

    /// <summary>
    /// CoreBio — prefix <c>CB_</c>. Monthly / Payer Breakdown / Panel X Payer / Panel Breakdown =
    /// BilledStatus Billed or Billed - Self Pay, or FirstBilledDate is a date.
    /// Weekly is Wednesday–Tuesday where BilledWeek is filled.
    /// Unbilled = Unbilled or Unbilled - Self Pay, or FirstBilledDate blank; rows are payers.
    /// CPT is totals only (claim count, units, charges). No coding tables.
    /// </summary>
    public static readonly LabSummaryTableConfig CoreBio =
        new("CB_",   "PayerName",  "AgingBucket", UnbilledAgingHasCharges: true,  HasCodingTables: false)
        { SupportsFilteredMonthlyWeeklySp = true, CptTotalsOnly = true };

    /// <summary>
    /// Texas Diagnostic — prefix <c>TD_</c>. Billed = FirstBilledDate is a date; columns by
    /// ChargeEnteredDate. Weekly is Friday–Thursday where EntryWeek is filled. Top 5 payers per panel.
    /// Unbilled = ClaimStatus Unbilled, rows are payers. CPT by month, Count of ClaimID. No coding tables.
    /// </summary>
    public static readonly LabSummaryTableConfig TexasDiagnostic =
        new("TD_",   "PayerName",  "AgingBucket", UnbilledAgingHasCharges: true,  HasCodingTables: false)
        { SupportsFilteredMonthlyWeeklySp = true, CptSortByCount = true, TopPayerCount = 5 };

    /// <summary>
    /// PNC — prefix <c>PNC_</c>. Texas Diagnostic's sheet with Wednesday–Tuesday weeks: billed =
    /// FirstBilledDate is a date, columns by ChargeEnteredDate, weekly where EntryWeek (EnteredWeek) is
    /// filled, top 5 payers per panel, Unbilled = ClaimStatus Unbilled by payer, CPT by month with
    /// Count of ClaimID. No coding tables. Filter dropdowns from usp_GetPNC_ProductionFilterOptions.
    /// </summary>
    public static readonly LabSummaryTableConfig Pnc =
        new("PNC_",  "PayerName",  "AgingBucket", UnbilledAgingHasCharges: true,  HasCodingTables: false)
        { SupportsFilteredMonthlyWeeklySp = true, CptSortByCount = true, TopPayerCount = 5, HasFilterOptionsSp = true };

    /// <summary>PCR Labs of America � prefix <c>PCR_</c>. Monthly/Weekly read SPs accept filter parameters.</summary>
    public static readonly LabSummaryTableConfig PCRLabsofAmerica =
        new("PCR_",  "PanelName",  "AgingBucket", UnbilledAgingHasCharges: true,  HasCodingTables: true)
        { SupportsFilteredMonthlyWeeklySp = true };

    /// <summary>Beech Tree � prefix <c>BT_</c>.</summary>
    public static readonly LabSummaryTableConfig BeechTree =
        new("BT_",   "PanelName",  "AgingBucket", UnbilledAgingHasCharges: true,  HasCodingTables: true)
        { SupportsFilteredMonthlyWeeklySp = true };

    /// <summary>Rising Tides � prefix <c>RT_</c>.</summary>
    public static readonly LabSummaryTableConfig RisingTides =
        new("RT_",   "PanelName",  "AgingBucket", UnbilledAgingHasCharges: true,  HasCodingTables: true)
        { SupportsFilteredMonthlyWeeklySp = true, SortByCharges = true };

    /// <summary>Phi Life – prefix <c>Phi_</c>. Supports filtered monthly/weekly SPs.</summary>
    public static readonly LabSummaryTableConfig PhiLife =
        new("Phi_",  "PanelName",  "AgingBucket", UnbilledAgingHasCharges: true,  HasCodingTables: true)
        { SupportsFilteredMonthlyWeeklySp = true };

    /// <summary>InHealth DTR – prefix <c>InH_</c>. Supports filtered monthly/weekly SPs; CPT rows by Count of CPT.</summary>
    public static readonly LabSummaryTableConfig InHealthDTR =
        new("InH_",  "PanelName",  "Aging", UnbilledAgingHasCharges: true,  HasCodingTables: true)
        { SupportsFilteredMonthlyWeeklySp = true, CptSortByCount = true };
}
