namespace LabMetricsDashboard.Services;

/// <summary>
/// Maps a lab key (as it appears in <c>appsettings</c>'s <c>Labs</c> section) to the
/// 2-4 letter table prefix used by the Collection Summary aggregate tables
/// (e.g. <c>NW_CS_Top5ReimbursementPct</c>, <c>Aug_CS_PanelAverages</c>).
///
/// The same prefixes are used by <c>ClaimLineDbService.BuildCollectionSummarySpList</c>
/// and by every <c>13_{Lab}_CollectionSummary.sql</c> / <c>11_NorthWest_CollectionSummary.sql</c> deployment file.
/// Keep all three in sync when adding a new lab.
/// </summary>
public static class LabCollectionPrefix
{
    private static readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase)
    {
        // Keys mirror the lab names in appsettings.json -> LabConfig.Labs / LabsID.Name.
        // Both with-underscore and no-underscore variants are accepted to be tolerant
        // of legacy configs and the LabSelectionHelper.Resolve normalisation.
        ["NorthWest"]          = "NW",
        ["NW"]                 = "NW",   // alias: lab config key may be "NW" not "NorthWest"
        ["North_West"]         = "NW",
        ["Augustus"]           = "Aug",
        ["Augustus_Labs"]      = "Aug",
        ["AugustusLabs"]       = "Aug",
        ["BeechTree"]          = "BT",
        ["Beech_Tree"]         = "BT",
        // Certus: UI/config key is usually "Certus"; some DBs/scripts use CERT / Cert.
        ["Certus"]             = "Cert",
        ["Certus_LRN"]         = "Cert",
        ["CertusLabs"]         = "Cert",
        ["Certus_Labs"]        = "Cert",
        ["CERT"]               = "Cert",
        ["Cert"]               = "Cert",
        ["Cove"]               = "Cove",
        ["COVELRN"]            = "Cove",
        ["Elixir"]             = "Elix",
        ["Elix"]               = "Elix", // alias when callers pass the table prefix
        // VariantX is an Elixir clone; weekly Collection / Denial weeks are Thu–Wed. Prefix VarX_*.
        ["VariantX"]           = "VarX",
        ["VariantX_LRN"]       = "VarX",
        ["VarX"]               = "VarX", // alias when callers pass the table prefix
        // Analyze Pathology: VariantX clone; Production Summary follows the client sheet. Prefix AnP_*.
        ["AnalyzePathology"]   = "AnP",
        ["Analyze_Pathology"]  = "AnP",
        ["AnP"]                = "AnP",
        // WellHealth: Analyze Pathology SP-only Collection Summary pattern. Prefix WH_*.
        ["WellHealth"]         = "WH",
        ["Well_Health"]        = "WH",
        // CoreBio: WellHealth SP-only pattern with the CoreBio Collection sheet. Prefix CB_CS_*.
        ["CoreBio"]            = "CB",
        ["Core_Bio"]           = "CB",
        // TexasDiagnostic: CoreBio SP-only pattern with the Texas Collection sheet. Prefix TD_CS_*.
        ["TexasDiagnostic"]    = "TD",
        ["Texas_Diagnostic"]   = "TD",
        // PNC: Texas Diagnostic SP-only pattern with Wednesday–Tuesday weeks. Prefix PNC_CS_*.
        // Collection Summary only for now - PNC is in none of the Denial / Executive / Clinic lists.
        ["PNC"]                = "PNC",
        ["PhiLife"]            = "Phi",
        ["Phi_Life"]           = "Phi",
        ["PCRLabsofAmerica"]   = "PCR",
        ["PCR_Labs_of_America"]= "PCR",
        // Demo lab: a clone of PCR, so its database carries PCR's own PCR_CS_* aggregate
        // tables. Without this entry GetPrefix returns null and the Collection Summary
        // tabs silently fall back to live queries on a lab whose config says otherwise.
        ["LRNLabDemo"]         = "PCR",
        ["RisingTides"]        = "RT",
        ["Rising_Tides"]       = "RT",
        ["InHealthDTR"]        = "IHD",
        ["Inhealth_DTR"]       = "IHD",
        ["InHealthDTRLRN"]     = "IHD",
        ["InHealth_DTR"]       = "IHD",
    };

    /// <summary>
    /// Returns the table prefix for the given lab name, or <c>null</c> when the lab
    /// has no Collection Summary aggregate tables deployed.
    /// Matching is case-insensitive and tolerant of underscores / spaces, so
    /// <c>"Beech_Tree"</c>, <c>"BeechTree"</c> and <c>"beech tree"</c> all resolve to <c>"BT"</c>.
    /// </summary>
    public static string? GetPrefix(string? labName)
    {
        if (string.IsNullOrWhiteSpace(labName)) return null;
        if (_map.TryGetValue(labName, out var p)) return p;

        // Fallback: strip underscores/spaces and re-try (handles "Beech Tree" → "BeechTree").
        var normalized = labName.Replace("_", string.Empty).Replace(" ", string.Empty);
        return _map.TryGetValue(normalized, out var p2) ? p2 : null;
    }

    /// <summary>
    /// Prefixes to try when resolving Collection Summary SPs/tables.
    /// For Certus, both <c>Cert</c> and <c>CERT</c> are tried (some deployments use either).
    /// </summary>
    public static IReadOnlyList<string> GetPrefixCandidates(string? labName)
    {
        var primary = GetPrefix(labName);
        if (string.IsNullOrWhiteSpace(primary))
            return Array.Empty<string>();

        if (primary.Equals("Cert", StringComparison.OrdinalIgnoreCase))
            return ["Cert", "CERT"];

        return [primary];
    }

    /// <summary>
    /// Labs whose Average Payments SPs own a rolling DateOfService window anchored to the
    /// latest billed week-range end. Every other lab gets a CheckDate window computed by
    /// the caller, so a lab listed here must have the DateOfService version of its SPs deployed.
    /// </summary>
    public static bool UsesDateOfServiceAvgPayments(string? labName) =>
        GetPrefix(labName) is "Elix" or "VarX" or "AnP" or "Cove";

    /// <summary>
    /// Labs with the client "Genetics vs ID Avg" summary. Requires
    /// <c>usp_Get{prefix}_CS_GeneticsVsIdAvg</c> on the lab database.
    /// </summary>
    public static bool ShowsGeneticsVsIdAvg(string? labName) =>
        GetPrefix(labName) is "RT" or "BT" or "IHD";

    /// <summary>
    /// Labs whose Average Payments show two 6-month tabs (DateOfService and CheckDate) from
    /// <c>usp_Get{prefix}_CS_AvgPayments_ClientLogic</c>, with "Last 3 Months" hidden.
    /// </summary>
    public static bool UsesAvgPaymentsByDateBasis(string? labName) =>
        GetPrefix(labName) is "RT" or "BT" or "IHD" or "WH" or "NW" or "Aug" or "CB" or "TD" or "PNC";

    /// <summary>
    /// Labs whose two date-basis Average Payments tabs / sheets are titled
    /// "Panel Averages - by DOS" and "Panel Averages - by Check Date".
    /// </summary>
    public static bool UsesPanelAveragesTitles(string? labName) =>
        GetPrefix(labName) is "WH" or "NW" or "Aug" or "CB" or "TD" or "PNC";

    /// <summary>
    /// Augustus client-logic Collection Summary (34_Augustus_CollectionSummary_ClientLogic.sql):
    /// every tab reads its usp_GetAug_CS_*_v3 SP live, so the page never reads the Aug_CS_* snapshots.
    /// </summary>
    public static bool ReadsCollectionSpsLive(string? labName) => IsAugustus(labName);

    public static bool IsAugustus(string? labName) =>
        GetPrefix(labName) is "Aug";

    /// <summary>
    /// Labs with the Collection Summary "Avg Payments Last 3 Months" tab and Excel sheet
    /// (VariantX titles it "Panel Averages Last 3 Months"; last 3 calendar months ending at max DOS month).
    /// Hidden for date-basis labs (<see cref="UsesAvgPaymentsByDateBasis"/>) and Analyze Pathology.
    /// </summary>
    public static bool ShowsAvgPaymentsLast3Months(string? labName) =>
        !UsesAvgPaymentsByDateBasis(labName) && GetPrefix(labName) is not "AnP";

    /// <summary>Excel / UI sheet name for the Last 3 Months averages tab.</summary>
    public static string AvgPaymentsLast3MonthsSheetName(string? labName) =>
        IsVariantX(labName) ? "Panel Averages Last 3 Months" : "Avg payments_Last 3 Months";

    /// <summary>
    /// InHealth DTR: Collection Summary payment-percent tabs show Average of PaymentPercent
    /// and Insurance Vs Payments shows payer totals (no CheckDate month columns).
    /// </summary>
    public static bool IsInHealthDtr(string? labName) =>
        GetPrefix(labName) is "IHD";

    /// <summary>
    /// Labs whose Collection Summary calculations, rankings, totals and row order all come
    /// from <c>usp_Get{prefix}_CS_*</c> (snapshot when unfiltered, live when filtered). The page
    /// and Excel never read the <c>{prefix}_CS_*</c> tables directly and keep the SP row order.
    /// </summary>
    public static bool UsesSpCollectionLogic(string? labName) =>
        GetPrefix(labName) is "AnP" or "WH" or "CB" or "TD" or "PNC";

    /// <summary>
    /// Labs whose Collection filter dropdowns come from <c>usp_Get{prefix}_CS_FilterOptions</c>
    /// instead of a DISTINCT over <c>ClaimLevelData</c>.
    /// </summary>
    public static bool HasCollectionFilterOptionsSp(string? labName) =>
        GetPrefix(labName) is "PNC";

    /// <summary>
    /// Labs with the Collection Summary "Panel Average" tab and Excel sheet.
    /// None at present (Analyze Pathology, the only lab with the SP, has it hidden).
    /// </summary>
    public static bool ShowsPanelAverage(string? labName) => false;

    /// <summary>
    /// WellHealth: SP-only Collection Summary with its own filters (InsurancePayment &gt; 0 on the
    /// Top 5 / Insurance vs Payment % / Total Insurance Payment / Panel Vs Payment summaries,
    /// TotalPayments as the measure for Top 5 Payments / Total Insurance Payment / Panel Vs Payment,
    /// line-level CPT).
    /// </summary>
    public static bool IsWellHealth(string? labName) =>
        GetPrefix(labName) is "WH";

    /// <summary>Analyze Pathology (prefix AnP).</summary>
    public static bool IsAnalyzePathology(string? labName) =>
        GetPrefix(labName) is "AnP";

    /// <summary>
    /// CoreBio client sheet: PaymentPostedDate months / Wednesday–Tuesday weeks, No Response Vs Aging,
    /// paid Panel Vs Payment, line-level CPT units and average PaymentPercent.
    /// </summary>
    public static bool IsCoreBio(string? labName) =>
        GetPrefix(labName) is "CB";

    /// <summary>
    /// Texas Diagnostic client sheet: CoreBio's Collection layout with top 5 payers, Friday–Thursday
    /// weeks, billed = FirstBilledDate is a date and no excluded payers.
    /// </summary>
    public static bool IsTexasDiagnostic(string? labName) =>
        GetPrefix(labName) is "TD";

    /// <summary>
    /// PNC client sheet: Texas Diagnostic's Collection layout with Wednesday–Tuesday weeks and
    /// CheckDate from 2024 to the claim file's week-range end.
    /// </summary>
    public static bool IsPnc(string? labName) =>
        GetPrefix(labName) is "PNC";

    /// <summary>
    /// Labs on the Texas Diagnostic Collection sheet: top 5 payers, payer x CheckDate month
    /// Insurance Vs Payment, claim-count sorts.
    /// </summary>
    public static bool UsesTexasCollectionLayout(string? labName) =>
        GetPrefix(labName) is "TD" or "PNC";

    /// <summary>
    /// Labs on the CoreBio Collection layout: CheckDate months, No Response Vs Aging, Panel Vs Payment
    /// by ChargeEnteredDate, line-level CPT units and insurance payment.
    /// </summary>
    public static bool UsesCoreBioCollectionLayout(string? labName) =>
        GetPrefix(labName) is "CB" or "TD" or "PNC";

    /// <summary>
    /// Status Summary, Provider and Rep Vs Payment tabs / sheets. The CoreBio and Texas sheets do not include them.
    /// </summary>
    public static bool ShowsStatusProviderSummaries(string? labName) => !UsesCoreBioCollectionLayout(labName);

    /// <summary>
    /// NorthWest client-logic Collection Summary: payment-percent tabs show Average of PaymentPercent,
    /// Status Summary / Provider show Sum of ChargeAmount, insurance pivots sort by claim count,
    /// "Payer vs Payment" replaces Insurance Vs Payment, plus the Women's Health Panel breakdown
    /// (<c>usp_GetNW_CS_WomensHealthBreakdown</c>).
    /// </summary>
    public static bool IsNorthWest(string? labName) =>
        GetPrefix(labName) is "NW";

    /// <summary>
    /// Labs whose Panel Vs Payment shows Billed Claim Count, Total Billed Charges, Paid Claim Count and
    /// Insurance Payment per billed month (usp_Get{prefix}_CS_PanelVsPayment returns BilledClaims /
    /// BilledCharges). NorthWest: PanelType x ChargeEnteredDate; Cove: Panelname x FirstBilledDate.
    /// </summary>
    public static bool UsesBilledPaidPanelPayment(string? labName) =>
        GetPrefix(labName) is "NW" or "Cove" or "Aug" or "CB" or "TD" or "PNC";

    /// <summary>
    /// Claim / line column behind the Collection Summary "Posted Date" and its Check Date filter.
    /// Analyze Pathology and WellHealth use PaymentPostedDate (claim file "Posted Date"); other labs use CheckDate.
    /// </summary>
    public static string CollectionPostedDateColumn(string? labName) =>
        GetPrefix(labName) is "AnP" or "WH" or "CB" ? "PaymentPostedDate" : "CheckDate";

    /// <summary>Label for the Collection Summary Check Date filter and Posted Date notes.</summary>
    public static string CollectionPostedDateLabel(string? labName) =>
        GetPrefix(labName) is "AnP" or "WH" or "CB" ? "Posted Date" : "Check Date";

    /// <summary>
    /// Labs with the Denial Summary page: <c>usp_Get{prefix}_Denial*</c> read SPs over the
    /// <c>{prefix}_Denial*</c> aggregate tables refreshed at claim-file ingest.
    /// </summary>
    public static bool IsVariantX(string? labName) =>
        GetPrefix(labName) is "VarX";

    public static bool HasDenialSummary(string? labName) =>
        GetPrefix(labName) is "AnP" or "WH" or "NW" or "Aug" or "CB" or "TD" or "PNC" or "VarX";

    /// <summary>
    /// Denial List tab and sheet. VariantX's client sheet is Monthly / Weekly only.
    /// </summary>
    public static bool HasDenialLists(string? labName) =>
        HasDenialSummary(labName) && !IsVariantX(labName);

    /// <summary>
    /// Denial List - Plan Type tab and sheet (<c>usp_Get{prefix}_DenialPlanType</c>).
    /// The CoreBio, Texas Diagnostic and PNC Denial Summary sheets have no Plan Type.
    /// </summary>
    public static bool HasDenialPlanType(string? labName) =>
        HasDenialLists(labName) && !IsCoreBio(labName) && !IsTexasDiagnostic(labName) && !IsPnc(labName);

    /// <summary>
    /// Labs whose Executive Summary values open the "rows behind this value" popup, read from
    /// <c>usp_Get{prefix}_ExecutiveSummaryCellRows</c> (same rules as the Executive Summary SPs).
    /// </summary>
    public static bool HasEsCellRows(string? labName) =>
        GetPrefix(labName) is "WH" or "CB" or "TD" or "PNC" or "Elix" or "IHD" or "RT" or "BT" or "NW" or "AnP" or "Cove" or "VarX";

    /// <summary>
    /// Labs whose Executive Summary Year Total / Grand Total cells also open the value popup instead
    /// of the LisDrill page. CoreBio's LIS Billed / Unbilled rules (BillCategory OR BillingStatus)
    /// and its Adjustments formula cannot be expressed as dbo.LisDrillRowDef conditions; Texas
    /// Diagnostic and PNC have no dbo.LisDrillRowDef rows; NorthWest's rows (BilledUnbilled, Claim Type,
    /// Aria windows) are defined by fn_NW_ES_LisRowCodes / fn_NW_ES_ClaimRowCodes, not LisDrillRowDef;
    /// Analyze Pathology's rows (usp_AnP_ES_Compute) changed after its LisDrillRowDef rows were written;
    /// Cove's grid has two rule sets (snapshot vs filtered) that one LisDrillRowDef row cannot express.
    /// </summary>
    public static bool EsTotalsUseCellRows(string? labName) =>
        GetPrefix(labName) is "CB" or "TD" or "PNC" or "NW" or "AnP" or "Cove" or "VarX";

    /// <summary>
    /// What the Denial Summary Monthly / Weekly SPs rank insurances by (shown in the grid caption).
    /// Texas Diagnostic ranks Monthly by balance and Weekly by claim count.
    /// </summary>
    public static string DenialSummaryRankBasis(string? labName, bool weekly = false) =>
        GetPrefix(labName) switch
        {
            "WH" => "Total Insurance Balance",
            "PNC" => "Total Insurance Balance",
            "TD" when !weekly => "Total Insurance Balance",
            _ => "claim count"
        };

    /// <summary>
    /// NorthWest Denial Summary adds Payor vs Payer, Facility wise Denial Breakdown, and
    /// Denial vs Facility % tabs (usp_GetNW_DenialPayorVsPayer / ByFacility / FacilityPct).
    /// </summary>
    public static bool HasDenialFacilityTabs(string? labName) => IsNorthWest(labName);

    /// <summary>
    /// Labs whose Clinic Panel Status, Clinic $ Analysis and Count by DOS Month pivots only
    /// include claims with <c>BilledUnbilled = 'Billed'</c>.
    /// </summary>
    public static bool ClinicPivotsBilledOnly(string? labName) =>
        GetPrefix(labName) is "RT" or "BT";

    /// <summary>
    /// WellHealth Clinic $ Analysis: only <c>BilledStatus = 'Billed'</c> claims, one row per clinic
    /// (no Claim Status drill-down), plus a Sum of TotalInsuranceBalance column.
    /// </summary>
    public static bool ClinicDollarAnalysisBilledStatusOnly(string? labName) =>
        GetPrefix(labName) is "WH";

    /// <summary>
    /// Labs whose Clinic Panel Status columns are ordered by total claim count (largest first),
    /// as in the client pivot, instead of alphabetically.
    /// </summary>
    public static bool ClinicPanelStatusOrderByCount(string? labName) =>
        GetPrefix(labName) is "RT" or "BT";

    /// <summary>
    /// Labs with the Clinic Summary "Clinic vs Payment vs Billed" tab and Excel sheet:
    /// ClinicName x DOS Year/Month with Count of ClaimID, Sum of ChargeAmount, Sum of InsurancePayment.
    /// </summary>
    public static bool HasClinicPaymentBilledTab(string? labName) =>
        GetPrefix(labName) is "IHD";

    /// <summary>
    /// Labs with the Clinic Summary "By Facility" (Clinic &gt; Payer &gt; Referring Provider) and
    /// "Facility vs Payment (%)" tabs and Excel sheets, read from usp_Get{prefix}_CLS_* SPs.
    /// </summary>
    public static bool HasClinicFacilityTabs(string? labName) => IsNorthWest(labName);

    /// <summary>
    /// Labs with the Clinic Summary "Facility Production" (ClinicName x ChargeEnteredDate month) and
    /// "Facility Collection" (ClinicName &gt; Panelname x PostedDate month) tabs and Excel sheets, read from
    /// usp_Get{prefix}_CLS_FacilityProduction / _FacilityCollection.
    /// </summary>
    public static bool HasClinicFacilityProductionTabs(string? labName) => IsTexasDiagnostic(labName);

    /// <summary>
    /// Returns the correct <c>ClaimLevelData</c> column to use for the Panel filter dropdown.
    /// <list type="bullet">
    ///   <item>NorthWest ? <c>PanelType</c> (NW field-mappings write to PanelType)</item>
    ///   <item>All other labs ? <c>PanelName</c> (confirmed by SSMS results and aggregate SP schemas)</item>
    /// </list>
    /// NOTE: Augustus was originally thought to use PanelNew, but its CollectionSummary SPs
    /// and actual ClaimLevelData rows both use PanelName � confirmed by live SSMS query.
    /// </summary>
    public static string GetPanelColumn(string? labName)
    {
        if (string.IsNullOrWhiteSpace(labName)) return "PanelName";

        if (GetPrefix(labName) is "Aug") return "PanelCategory";

        var normalized = labName.Replace("_", string.Empty).Replace(" ", string.Empty);

        return normalized.Equals("NorthWest", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("NW", StringComparison.OrdinalIgnoreCase)
            ? "PanelType"
            : "PanelName";
    }
}
