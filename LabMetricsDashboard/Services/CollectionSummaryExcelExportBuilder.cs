using ClosedXML.Excel;
using LabMetricsDashboard.Models;

namespace LabMetricsDashboard.Services;

/// <summary>
/// Builds a formatted Excel workbook for the Collection Summary export.
/// Palette matches the Cove client Collection Report: dark green headers,
/// mint month bands on volume sheets, white parent / gray child rows,
/// gold / peach / orange tabs, Calibri 10.
/// </summary>
public static partial class CollectionSummaryExcelExportBuilder
{
    private static readonly XLColor ColHeader = ExcelTheme.Collection.HeaderBg;
    private static readonly XLColor ColMonth = ExcelTheme.Collection.MonthHeaderBg;
    private static readonly XLColor ColMetric = ExcelTheme.Collection.MetricHeaderBg;
    private static readonly XLColor ColChild = ExcelTheme.Collection.ChildRowBg;
    private static readonly XLColor ColTotal = ExcelTheme.Collection.TotalRowBg;
    /// <summary>
    /// Raw-data row limit. When ClaimLevelData or LineLevelData exceeds this count the
    /// corresponding raw-data sheets are omitted from the workbook and a notice is written
    /// instead to prevent out-of-memory on large labs.
    /// </summary>
    public const int RawDataRowLimit = 200_000;

    /// <summary>Creates the workbook with all report output sheets and raw data sheets.</summary>
    /// <param name="claimRowsOmitted">
    /// When non-null, raw ClaimLevelData was skipped because its count exceeded the limit.
    /// The value is the actual row count; a notice sheet is written instead.
    /// </param>
    /// <param name="lineRowsOmitted">
    /// When non-null, raw LineLevelData was skipped because its count exceeded the limit.
    /// </param>
    public static XLWorkbook CreateWorkbook(
        CollectionSummaryViewModel vm,
        List<Dictionary<string, object?>> claimRows,
        List<Dictionary<string, object?>> lineRows,
        string labName,
        IReadOnlyList<(string Label, string? Value)>? activeFilters = null,
        int? claimRowsOmitted = null,
        int? lineRowsOmitted  = null)
    {
        var wb = new XLWorkbook();

        var insightsWs = BuildMonthlyClaimVolumeSheet(wb, vm, labName);
        BuildWeeklyClaimVolumeSheet(wb, vm, labName, insightsWs);
        if (vm.ShowAvgPaymentsLast3Months)
            BuildAvgPaymentsSheet(wb, vm.AvgPaymentsLast3Months, lastMonths: 3,
                sheetName: LabCollectionPrefix.AvgPaymentsLast3MonthsSheetName(labName),
                basisLabel: "Date of Service");
        BuildTop5ReimbursementSheet(wb, vm.Top5Reimbursement, labName);
        if (vm.ShowTop5TotalPayments)
            BuildTop5TotalPaymentsSheet(wb, vm.Top5TotalPayments, labName);
        if (vm.PanelAverages.Count > 0)
            BuildPanelAveragesSheet(wb, vm.PanelAverages, vm.PanelAveragesGrandTotal, labName);
        BuildInsuranceAgingSheet(wb, vm.InsuranceAging, labName);
        BuildPanelPaymentSheet(wb, vm.PanelPayments, labName);
        BuildInsurancePaymentPctSheet(wb, vm.InsurancePaymentPct, labName);
        BuildInsuranceVsPaymentSheet(wb, vm.InsuranceVsPayment, labName);
        BuildCptPaymentPctSheet(wb, vm.CptPaymentPct, labName);
        if (vm.ShowAvgPaymentsByDateBasis)
        {
            BuildAvgPaymentsSheet(wb, vm.AvgPaymentsDos, lastMonths: 6,
                sheetName: vm.IsNorthWestLab || vm.IsAugustusLab || vm.UsesCoreBioCollectionLayout ? PanelAveragesDosSheetName : AvgPaymentsDosSheetName,
                basisLabel: "Date of Service");
            BuildAvgPaymentsSheet(wb, vm.AvgPayments, lastMonths: 6,
                sheetName: vm.IsCoreBioLab ? PanelAveragesPostedDateSheetName : vm.IsNorthWestLab || vm.IsAugustusLab || vm.UsesCoreBioCollectionLayout ? PanelAveragesCheckDateSheetName : AvgPaymentsCheckDateSheetName,
                basisLabel: vm.IsCoreBioLab ? "Posted Date" : "Check Date");
        }
        else
        {
            BuildAvgPaymentsSheet(wb, vm.AvgPayments, lastMonths: 6,
                sheetName: LabCollectionPrefix.IsVariantX(labName) ? PanelAveragesDosSheetName : null,
                basisLabel: "Date of Service");
        }
        if (vm.ShowStatusProviderSummaries)
            BuildStatusSummarySheet(wb, vm.StatusSummary, labName);
        if (vm.ShowGeneticsVsIdAvg)
            BuildGeneticsVsIdAvgSheet(wb, vm.GeneticsVsIdAvg, labName);
        if (vm.ShowStatusProviderSummaries)
        {
            BuildRepVsPaymentSheet(wb, vm.RepPayments, labName);
            BuildProviderSummarySheet(wb, vm.ProviderSummary, labName);
        }
        if (vm.IsNorthWestLab)
            BuildWomensHealthBreakdownSheet(wb, vm.WomensHealthBreakdown);

        if (claimRowsOmitted.HasValue)
            BuildRawDataOmittedNoticeSheet(wb, "ClaimLevelData", claimRowsOmitted.Value, ExcelTheme.Collection.TabGold);
        else
            BuildSplitRawDataSheets(wb, "ClaimLevelData", claimRows, labName, ExcelTheme.Collection.TabGold);

        if (lineRowsOmitted.HasValue)
            BuildRawDataOmittedNoticeSheet(wb, "LineLevelData", lineRowsOmitted.Value, ExcelTheme.Collection.TabGold);
        else
            BuildSplitRawDataSheets(wb, "LineLevelData", lineRows, labName, ExcelTheme.Collection.TabGold);

        if (activeFilters is { Count: > 0 })
        {
            var ws = wb.Worksheets.First();
            int lastRow = ws.LastRowUsed()?.RowNumber() ?? 1;
            int colCount = ws.LastColumnUsed()?.ColumnNumber() ?? 1;
            WriteFilterFooter(ws, lastRow + 2, colCount, activeFilters);
        }

        ApplySheetOrder(wb);
        return wb;
    }

    /// <summary>
    /// Collection Highlights section of the Executive Summary download: Monthly &amp; Weekly,
    /// the Top 5 Insurances grids and the lab's Average Payments tabs (Panel Averages by
    /// DOS / Check Date for date-basis labs, else Avg Payments and, where shown, Last 3 Months).
    /// </summary>
    public static XLWorkbook CreateHighlightsWorkbook(CollectionSummaryViewModel vm, string labName)
    {
        var wb = new XLWorkbook();

        var insightsWs = BuildMonthlyClaimVolumeSheet(wb, vm, labName);
        BuildWeeklyClaimVolumeSheet(wb, vm, labName, insightsWs);
        BuildTop5InsurancesGridSheet(wb, vm);
        if (vm.ShowAvgPaymentsByDateBasis)
        {
            BuildAvgPaymentsSheet(wb, vm.AvgPaymentsDos, lastMonths: 6,
                sheetName: vm.IsNorthWestLab || vm.IsAugustusLab || vm.UsesCoreBioCollectionLayout ? PanelAveragesDosSheetName : AvgPaymentsDosSheetName,
                basisLabel: "Date of Service");
            BuildAvgPaymentsSheet(wb, vm.AvgPayments, lastMonths: 6,
                sheetName: vm.IsCoreBioLab ? PanelAveragesPostedDateSheetName : vm.IsNorthWestLab || vm.IsAugustusLab || vm.UsesCoreBioCollectionLayout ? PanelAveragesCheckDateSheetName : AvgPaymentsCheckDateSheetName,
                basisLabel: vm.IsCoreBioLab ? "Posted Date" : "Check Date");
        }
        else
        {
            BuildAvgPaymentsSheet(wb, vm.AvgPayments, lastMonths: 6,
                sheetName: LabCollectionPrefix.IsVariantX(labName) ? PanelAveragesDosSheetName : null,
                basisLabel: "Date of Service");
            if (vm.ShowAvgPaymentsLast3Months)
                BuildAvgPaymentsSheet(wb, vm.AvgPaymentsLast3Months, lastMonths: 3,
                    sheetName: LabCollectionPrefix.AvgPaymentsLast3MonthsSheetName(labName),
                    basisLabel: "Date of Service");
        }

        ApplySheetOrder(wb);
        return wb;
    }

    /// <summary>Insights first, then Last 3 Months averages sheet.</summary>
    internal static void ApplySheetOrder(XLWorkbook wb)
    {
        if (wb.Worksheets.TryGetWorksheet("Insights", out var insights))
            insights.Position = 1;
        if (wb.Worksheets.TryGetWorksheet("Avg payments_Last 3 Months", out var avg3)
            || wb.Worksheets.TryGetWorksheet("Panel Averages Last 3 Months", out avg3))
            avg3.Position = 2;
    }

    /// <summary>
    /// Writes a single-row notice sheet when raw data is omitted because the row count
    /// exceeds <see cref="RawDataRowLimit"/>.
    /// </summary>
    private static void BuildRawDataOmittedNoticeSheet(
        XLWorkbook wb, string sheetBaseName, int rowCount, XLColor tabColor)
    {
        var ws = wb.AddWorksheet(sheetBaseName);
        ws.TabColor = tabColor;
        ExcelTheme.ApplyDefaults(ws);

        var cell = ws.Cell(1, 1);
        cell.Value = $"{sheetBaseName} data not included — {rowCount:N0} rows exceed the {RawDataRowLimit:N0}-row export limit. " +
                     "Use filters on the Collection Summary page to narrow the data before exporting.";
        cell.Style.Font.Bold = true;
        cell.Style.Font.FontColor = XLColor.DarkRed;
        ws.Column(1).Width = 100;
    }

    // ?? Monthly Claim Volume ????????????????????????????????????????

    private static IXLWorksheet? BuildMonthlyClaimVolumeSheet(XLWorkbook wb, CollectionSummaryViewModel vm, string labName)
    {
        var pivot = vm.MonthlyClaimVolume;
        if (!pivot.HasData) return null;

        var ws = wb.AddWorksheet("Insights");
        ws.TabColor = ExcelTheme.Collection.TabRed;
        ExcelTheme.ApplyDefaults(ws);

        var validYears = pivot.Years.Where(y => y > 1900).ToList();
        var periodsByYear = pivot.Periods
            .Where(p => p.Year > 1900)
            .GroupBy(p => p.Year)
            .OrderBy(g => g.Key)
            .ToDictionary(g => g.Key, g => g.OrderBy(p => p.Month).ToList());

        // Calculate total columns: Panel name + per-year(month*2 + yearTotal*2) + grandTotal*2
        int colCount = 1;
        foreach (var year in validYears)
        {
            var months = periodsByYear.GetValueOrDefault(year, []);
            colCount += months.Count * 2 + 2;
        }
        colCount += 2;

        int row = ExcelTheme.Collection.WriteReportMetaHeader(ws, colCount, CollectionInsightsMeta(vm, labName));
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"Monthly Claim Volume \u2014 {labName}");
        row++;

        // Header Row 1: year groups
        int hRow1 = row;
        WriteMergedHeader(ws, hRow1, hRow1 + 2, 1, 1, "Panel & Insurance", ColHeader);
        int hCol = 2;
        foreach (var year in validYears)
        {
            var months = periodsByYear.GetValueOrDefault(year, []);
            int span = months.Count * 2 + 2;
            WriteMergedHeader(ws, hRow1, hRow1, hCol, hCol + span - 1,
                $"Data based on {LabCollectionPrefix.CollectionPostedDateLabel(labName)} \u2014 {year}", ColHeader);
            hCol += span;
        }
        WriteMergedHeader(ws, hRow1, hRow1, hCol, hCol + 1, "Grand Total", ColHeader);

        // Header Row 2: month names + year total
        int hRow2 = hRow1 + 1;
        hCol = 2;
        foreach (var year in validYears)
        {
            var months = periodsByYear.GetValueOrDefault(year, []);
            foreach (var p in months)
            {
                WriteMergedHeader(ws, hRow2, hRow2, hCol, hCol + 1, p.MonthLabel, ColMonth);
                hCol += 2;
            }
            WriteMergedHeader(ws, hRow2, hRow2, hCol, hCol + 1, $"{year} Total", ColHeader);
            hCol += 2;
        }
        WriteMergedHeader(ws, hRow2, hRow2, hCol, hCol + 1, "", ColHeader);

        // Header Row 3: sub-column labels (no Average Paid)
        int hRow3 = hRow1 + 2;
        hCol = 2;
        foreach (var year in validYears)
        {
            var months = periodsByYear.GetValueOrDefault(year, []);
            foreach (var _ in months)
            {
                WriteHeaderCell(ws, hRow3, hCol++, "No. of Claims", ColMetric);
                WriteHeaderCell(ws, hRow3, hCol++, "Insurance Paid", ColMetric);
            }
            WriteHeaderCell(ws, hRow3, hCol++, "No. of Claims", ColHeader);
            WriteHeaderCell(ws, hRow3, hCol++, "Insurance Paid", ColHeader);
        }
        WriteHeaderCell(ws, hRow3, hCol++, "No. of Claims", ColHeader);
        WriteHeaderCell(ws, hRow3, hCol, "Insurance Paid", ColHeader);

        row = hRow3 + 1;

        // Data rows
        foreach (var panel in pivot.PanelRows)
        {
            var bg = ExcelTheme.Collection.GroupRowBg;
            int col = 1;
            WriteCell(ws, row, col++, panel.PanelName, bg, isText: true, bold: true, wholeDollars: true);

            foreach (var year in validYears)
            {
                var months = periodsByYear.GetValueOrDefault(year, []);
                foreach (var p in months)
                {
                    var cell = panel.ByMonth.GetValueOrDefault(p.Key);
                    WriteCell(ws, row, col++, cell?.EncounterCount ?? 0, bg, wholeDollars: true);
                    WriteCell(ws, row, col++, cell?.InsurancePaidAmount ?? 0m, bg, isCurrency: true, wholeDollars: true);
                }
                var yt = panel.ByYear.GetValueOrDefault(year);
                WriteCell(ws, row, col++, yt?.EncounterCount ?? 0, bg, wholeDollars: true);
                WriteCell(ws, row, col++, yt?.InsurancePaidAmount ?? 0m, bg, isCurrency: true, wholeDollars: true);
            }
            WriteCell(ws, row, col++, panel.TotalEncounters, bg, wholeDollars: true);
            WriteCell(ws, row, col, panel.TotalInsurancePaid, bg, isCurrency: true, wholeDollars: true);
            row++;

            int firstChild = row;
            foreach (var payer in panel.TopPayers)
            {
                col = 1;
                WriteCell(ws, row, col++, $"  {payer.PayerName}", ColChild, isText: true, wholeDollars: true);
                foreach (var year in validYears)
                {
                    var months = periodsByYear.GetValueOrDefault(year, []);
                    foreach (var p in months)
                    {
                        var cell = payer.ByMonth.GetValueOrDefault(p.Key);
                        WriteCell(ws, row, col++, cell?.EncounterCount ?? 0, ColChild, wholeDollars: true);
                        WriteCell(ws, row, col++, cell?.InsurancePaidAmount ?? 0m, ColChild, isCurrency: true, wholeDollars: true);
                    }
                    var yt = payer.ByYear.GetValueOrDefault(year);
                    WriteCell(ws, row, col++, yt?.EncounterCount ?? 0, ColChild, wholeDollars: true);
                    WriteCell(ws, row, col++, yt?.InsurancePaidAmount ?? 0m, ColChild, isCurrency: true, wholeDollars: true);
                }
                WriteCell(ws, row, col++, payer.TotalEncounters, ColChild, wholeDollars: true);
                WriteCell(ws, row, col, payer.TotalInsurancePaid, ColChild, isCurrency: true, wholeDollars: true);
                row++;
            }
            ExcelTheme.GroupChildRows(ws, firstChild, row - 1);
        }

        // Grand Total row
        {
            var bg = ColTotal;
            int col = 1;
            WriteCell(ws, row, col++, "Grand Total", bg, isText: true, bold: true, wholeDollars: true);
            foreach (var year in validYears)
            {
                var months = periodsByYear.GetValueOrDefault(year, []);
                foreach (var p in months)
                {
                    var cell = pivot.GrandTotalByMonth.GetValueOrDefault(p.Key);
                    WriteCell(ws, row, col++, cell?.EncounterCount ?? 0, bg, bold: true, wholeDollars: true);
                    WriteCell(ws, row, col++, cell?.InsurancePaidAmount ?? 0m, bg, isCurrency: true, bold: true, wholeDollars: true);
                }
                var yt = pivot.GrandTotalByYear.GetValueOrDefault(year);
                WriteCell(ws, row, col++, yt?.EncounterCount ?? 0, bg, bold: true, wholeDollars: true);
                WriteCell(ws, row, col++, yt?.InsurancePaidAmount ?? 0m, bg, isCurrency: true, bold: true, wholeDollars: true);
            }
            WriteCell(ws, row, col++, pivot.GrandTotalEncounters, bg, bold: true, wholeDollars: true);
            WriteCell(ws, row, col, pivot.GrandTotalInsurancePaid, bg, isCurrency: true, bold: true, wholeDollars: true);
        }

        AutoFitColumns(ws);
        ExcelTheme.FinishOutline(ws);
        return ws;
    }

    private static List<(string Label, string? Value)> CollectionInsightsMeta(
        CollectionSummaryViewModel vm, string labName)
    {
        var range = vm.AnalysisRange;
        var analysis = string.IsNullOrWhiteSpace(range.WeekFolder)
            ? "Billed Week Range"
            : $"Billed Week Range  |  {range.WeekFolder}";
        var inserted = range.InsertedDateTime.HasValue
            ? range.InsertedDateTime.Value.ToString("MMM d, yyyy h:mm tt")
            : "N/A";
        return
        [
            ("Client Name", labName),
            ("Report Date", DateTime.Now.ToString("dddd, MMMM d, yyyy")),
            ("Report Type", "Collection Report"),
            ("Analysis Range", analysis),
            ("ReportId (RunID)", string.IsNullOrWhiteSpace(range.RunId) ? "N/A" : range.RunId),
            ("Inserted Date", inserted),
            ("Source", "LRN (LIS)"),
        ];
    }

    private static void BuildWeeklyClaimVolumeSheet(
        XLWorkbook wb, CollectionSummaryViewModel vm, string labName, IXLWorksheet? insightsWs)
    {
        var pivot = vm.WeeklyClaimVolume;
        if (!pivot.HasData) return;

        int colCount = 1 + pivot.Weeks.Count * 2 + 2; // Panel + weeks*2 + Grand*2
        var appended = insightsWs is not null;
        var ws = insightsWs
                 ?? wb.Worksheets.FirstOrDefault(s => s.Name.Equals("Insights", StringComparison.OrdinalIgnoreCase))
                 ?? wb.AddWorksheet("Insights");
        int row;
        if (appended)
        {
            row = (ws.LastRowUsed()?.RowNumber() ?? 1) + 3;
        }
        else
        {
            ws.TabColor = ExcelTheme.Collection.TabRed;
            ExcelTheme.ApplyDefaults(ws);
            row = 1;
        }

        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"Weekly Claim Volume \u2014 {labName}");
        row++;

        // Header Row 1: week labels
        int hRow1 = row;
        WriteMergedHeader(ws, hRow1, hRow1 + 1, 1, 1, "Panel & Insurance", ColHeader);
        int hCol = 2;
        foreach (var w in pivot.Weeks)
        {
            WriteMergedHeader(ws, hRow1, hRow1, hCol, hCol + 1, w.Label, ColMonth);
            hCol += 2;
        }
        WriteMergedHeader(ws, hRow1, hRow1, hCol, hCol + 1, "Grand Total", ColHeader);

        // Header Row 2: sub-columns (no Average Paid)
        int hRow2 = hRow1 + 1;
        hCol = 2;
        foreach (var _ in pivot.Weeks)
        {
            WriteHeaderCell(ws, hRow2, hCol++, "No. of Claims", ColMetric);
            WriteHeaderCell(ws, hRow2, hCol++, "Insurance Paid", ColMetric);
        }
        WriteHeaderCell(ws, hRow2, hCol++, "No. of Claims", ColHeader);
        WriteHeaderCell(ws, hRow2, hCol, "Insurance Paid", ColHeader);

        row = hRow2 + 1;

        foreach (var panel in pivot.PanelRows)
        {
            var bg = ExcelTheme.Collection.GroupRowBg;
            int col = 1;
            WriteCell(ws, row, col++, panel.PanelName, bg, isText: true, bold: true, wholeDollars: true);
            foreach (var w in pivot.Weeks)
            {
                var cell = panel.ByWeek.GetValueOrDefault(w.Key);
                WriteCell(ws, row, col++, cell?.EncounterCount ?? 0, bg, wholeDollars: true);
                WriteCell(ws, row, col++, cell?.InsurancePaidAmount ?? 0m, bg, isCurrency: true, wholeDollars: true);
            }
            WriteCell(ws, row, col++, panel.TotalEncounters, bg, wholeDollars: true);
            WriteCell(ws, row, col, panel.TotalInsurancePaid, bg, isCurrency: true, wholeDollars: true);
            row++;

            int firstChild = row;
            foreach (var payer in panel.TopPayers)
            {
                col = 1;
                WriteCell(ws, row, col++, $"  {payer.PayerName}", ColChild, isText: true, wholeDollars: true);
                foreach (var w in pivot.Weeks)
                {
                    var cell = payer.ByWeek.GetValueOrDefault(w.Key);
                    WriteCell(ws, row, col++, cell?.EncounterCount ?? 0, ColChild, wholeDollars: true);
                    WriteCell(ws, row, col++, cell?.InsurancePaidAmount ?? 0m, ColChild, isCurrency: true, wholeDollars: true);
                }
                WriteCell(ws, row, col++, payer.TotalEncounters, ColChild, wholeDollars: true);
                WriteCell(ws, row, col, payer.TotalInsurancePaid, ColChild, isCurrency: true, wholeDollars: true);
                row++;
            }
            ExcelTheme.GroupChildRows(ws, firstChild, row - 1);
        }

        // Grand Total
        {
            var bg = ColTotal;
            int col = 1;
            WriteCell(ws, row, col++, "Grand Total", bg, isText: true, bold: true, wholeDollars: true);
            foreach (var w in pivot.Weeks)
            {
                var cell = pivot.GrandTotalByWeek.GetValueOrDefault(w.Key);
                WriteCell(ws, row, col++, cell?.EncounterCount ?? 0, bg, bold: true, wholeDollars: true);
                WriteCell(ws, row, col++, cell?.InsurancePaidAmount ?? 0m, bg, isCurrency: true, bold: true, wholeDollars: true);
            }
            WriteCell(ws, row, col++, pivot.GrandTotalEncounters, bg, bold: true, wholeDollars: true);
            WriteCell(ws, row, col, pivot.GrandTotalInsurancePaid, bg, isCurrency: true, bold: true, wholeDollars: true);
        }

        AutoFitColumns(ws);
        ExcelTheme.FinishOutline(ws);
    }

    // ?? Top 5 Insurance Reimbursement % ?????????????????????????????

    private static void BuildTop5ReimbursementSheet(XLWorkbook wb, List<InsuranceReimbursementRow> rows, string labName)
    {
        var ws = wb.AddWorksheet("Top 5 Reimbursement %");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        var isSpLogic = LabCollectionPrefix.UsesSpCollectionLogic(labName) || LabCollectionPrefix.IsNorthWest(labName)
            || LabCollectionPrefix.IsAugustus(labName) || LabCollectionPrefix.IsVariantX(labName)
            || LabCollectionPrefix.IsWellHealth(labName);
        string[] headers = isSpLogic
            ? ["Rank", "Payer Name", "Insurance Payment", "Charge Amount", "Claim Count", "Average Payment %"]
            : ["Rank", "Payer Name", "Insurance Payment", "Charge Amount", "Unique Visits", "Reimbursement %"];
        int colCount = headers.Length;

        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"Top 5 Insurance Reimbursement % \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;

        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var bg = XLColor.White;
            WriteCell(ws, row, 1, r.Rank, bg);
            WriteCell(ws, row, 2, r.PayerName, bg, isText: true);
            WriteCell(ws, row, 3, r.SumInsurancePayment, bg, isCurrency: true);
            WriteCell(ws, row, 4, r.SumChargeAmount, bg, isCurrency: true);
            WriteCell(ws, row, 5, r.UniqueVisitCount, bg);
            WriteCell(ws, row, 6, r.ReimbursementPct, bg, isPct: true);
            row++;
        }

        if (isSpLogic && rows.Count > 0)
        {
            WriteCell(ws, row, 1, "", ColTotal, isText: true);
            WriteCell(ws, row, 2, "Grand Total", ColTotal, isText: true, bold: true);
            WriteCell(ws, row, 3, rows.Sum(r => r.SumInsurancePayment), ColTotal, isCurrency: true, bold: true);
            WriteCell(ws, row, 4, rows.Sum(r => r.SumChargeAmount), ColTotal, isCurrency: true, bold: true);
            WriteCell(ws, row, 5, rows.Sum(r => r.UniqueVisitCount), ColTotal, bold: true);
            WriteCell(ws, row, 6, rows[0].TotalPaymentPctFromSp ?? 0m, ColTotal, isPct: true, bold: true);
        }

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(3);
    }

    // Top 5 Insurances grids (Executive Summary highlights)

    internal const string Top5InsurancesSheetName = "Top 5 Insurances";
    private static readonly XLColor Top5GridTitleBg  = XLColor.FromHtml("#385624");
    private static readonly XLColor Top5GridHeaderBg = XLColor.FromHtml("#E2EFDA");
    private static readonly XLColor Top5GridFooterBg = XLColor.FromHtml("#D9D9D9");

    /// <summary>
    /// Reimbursement % and Total Payment side by side on one sheet:
    /// title bar, Insurance / value header, the five payers and a grey closing row.
    /// </summary>
    private static void BuildTop5InsurancesGridSheet(XLWorkbook wb, CollectionSummaryViewModel vm)
    {
        var ws = wb.AddWorksheet(Top5InsurancesSheetName);
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);
        ws.ShowGridLines = false;

        WriteTop5Grid(ws, 1, "Top 5 Insurances | Reimbursement Percentages vs Billed Charge", "Percentage",
            vm.Top5Reimbursement.Select(r => (r.PayerName, r.ReimbursementPct)).ToList(),
            "0\"%\"");

        if (vm.ShowTop5TotalPayments)
            WriteTop5Grid(ws, 4, "Top 5 Insurances | Total Payment", "Total Payment",
                vm.Top5TotalPayments.Select(r => (r.PayerName, r.TotalPayments)).ToList(),
                ExcelTheme.Collection.AccountingNumberFormat);

        ws.Column(1).Width = 34;
        ws.Column(2).Width = 18;
        ws.Column(3).Width = 6;
        ws.Column(4).Width = 34;
        ws.Column(5).Width = 18;
    }

    private static void WriteTop5Grid(
        IXLWorksheet ws, int col, string title, string valueHeader,
        List<(string Payer, decimal Value)> rows, string valueFormat)
    {
        var titleRange = ws.Range(1, col, 1, col + 1).Merge();
        titleRange.Value = title;
        titleRange.Style.Font.Bold = true;
        titleRange.Style.Font.FontColor = XLColor.White;
        titleRange.Style.Fill.BackgroundColor = Top5GridTitleBg;
        titleRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        ws.Cell(2, col).Value = "Insurance";
        ws.Cell(2, col + 1).Value = valueHeader;
        var header = ws.Range(2, col, 2, col + 1);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = Top5GridHeaderBg;
        header.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;

        int row = 3;
        foreach (var (payer, value) in rows)
        {
            ws.Cell(row, col).Value = ExcelTheme.SanitizeText(payer);
            var valueCell = ws.Cell(row, col + 1);
            valueCell.Value = value;
            valueCell.Style.NumberFormat.Format = valueFormat;
            valueCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            row++;
        }

        ws.Range(row, col, row, col + 1).Style.Fill.BackgroundColor = Top5GridFooterBg;

        var grid = ws.Range(1, col, row, col + 1);
        grid.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        grid.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        grid.Style.Border.InsideBorderColor = XLColor.FromHtml("#BFBFBF");
        grid.Style.Border.OutsideBorderColor = XLColor.FromHtml("#BFBFBF");
    }

    // ?? Top 5 Insurance Total Payments ??????????????????????????????

    private static void BuildTop5TotalPaymentsSheet(XLWorkbook wb, List<InsuranceTotalPaymentRow> rows, string labName)
    {
        var ws = wb.AddWorksheet("Top 5 Total Payments");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        string[] headers = LabCollectionPrefix.UsesSpCollectionLogic(labName) || LabCollectionPrefix.IsNorthWest(labName)
            || LabCollectionPrefix.IsAugustus(labName)
            ? ["Rank", "Payer Name", "Total Payments", "Claim Count"]
            : ["Rank", "Payer Name", "Total Payments", "Unique Visits"];
        int colCount = headers.Length;

        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"Top 5 Insurance Total Payments \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;

        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var bg = XLColor.White;
            WriteCell(ws, row, 1, r.Rank, bg);
            WriteCell(ws, row, 2, r.PayerName, bg, isText: true);
            WriteCell(ws, row, 3, r.TotalPayments, bg, isCurrency: true);
            WriteCell(ws, row, 4, r.UniqueVisitCount, bg);
            row++;
        }

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(3);
    }

    // ?? Insurance vs Aging ??????????????????????????????????????????

    private static void BuildInsuranceAgingSheet(XLWorkbook wb, List<InsuranceAgingRow> rows, string labName)
    {
        if (TryBuildInsuranceAgingPivot(wb, rows, labName)) return;

        var agingTitle = !LabCollectionPrefix.UsesCoreBioCollectionLayout(labName)
            && (LabCollectionPrefix.UsesSpCollectionLogic(labName) || LabCollectionPrefix.IsNorthWest(labName))
            ? "Insurance Vs Aging" : "No Response Vs Aging";
        var ws = wb.AddWorksheet(agingTitle);
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        // Augustus carries a billing source (ClaimLevelData.Source, e.g. "IRCM") in front of
        // the payer; labs whose SP returns no Source column keep the original column set.
        bool showSource = rows.Any(r => !string.IsNullOrWhiteSpace(r.Source));

        var headerList = new List<string>();
        if (showSource) headerList.Add("Source");
        headerList.AddRange(
        [
            "Payer Name",
            "Current Claims", "Current Balance",
            "30+ Claims", "30+ Balance",
            "60+ Claims", "60+ Balance",
            "90+ Claims", "90+ Balance",
            "120+ Claims", "120+ Balance",
            "Total Claims", "Total Balance"
        ]);
        string[] headers = [.. headerList];
        int colCount = headers.Length;

        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"{agingTitle} \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;

        if (showSource)
        {
            // Mirror the report tab: one collapsible outline group per billing source,
            // its totals on the summary row above the payers.
            ws.Outline.SummaryVLocation = XLOutlineSummaryVLocation.Top;

            var groups = rows
                .GroupBy(r => r.Source ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

            int groupIdx = 0;
            foreach (var group in groups)
            {
                var groupRows = group.ToList();
                var sourceLabel = string.IsNullOrWhiteSpace(group.Key) ? "(blank)" : group.Key;
                var bg = XLColor.White;

                WriteAgingRow(ws, row++, sourceLabel, $"{sourceLabel} Total",
                    groupRows.Sum(r => r.ClaimsCurrent), groupRows.Sum(r => r.BalanceCurrent),
                    groupRows.Sum(r => r.Claims30), groupRows.Sum(r => r.Balance30),
                    groupRows.Sum(r => r.Claims60), groupRows.Sum(r => r.Balance60),
                    groupRows.Sum(r => r.Claims90), groupRows.Sum(r => r.Balance90),
                    groupRows.Sum(r => r.Claims120), groupRows.Sum(r => r.Balance120),
                    groupRows.Sum(r => r.ClaimsTotal), groupRows.Sum(r => r.BalanceTotal),
                    ColChild, bold: true, showSource: true);

                int firstChild = row;
                foreach (var r in groupRows)
                {
                    WriteAgingRow(ws, row++, r.Source, r.PayerName,
                        r.ClaimsCurrent, r.BalanceCurrent, r.Claims30, r.Balance30,
                        r.Claims60, r.Balance60, r.Claims90, r.Balance90,
                        r.Claims120, r.Balance120, r.ClaimsTotal, r.BalanceTotal,
                        bg, bold: false, showSource: true);
                }

                if (row > firstChild)
                {
                    ws.Rows(firstChild, row - 1).Group();
                    ws.Rows(firstChild, row - 1).Collapse();
                }

                groupIdx++;
            }
        }
        else
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                var bg = XLColor.White;
                WriteAgingRow(ws, row++, r.Source, r.PayerName,
                    r.ClaimsCurrent, r.BalanceCurrent, r.Claims30, r.Balance30,
                    r.Claims60, r.Balance60, r.Claims90, r.Balance90,
                    r.Claims120, r.Balance120, r.ClaimsTotal, r.BalanceTotal,
                    bg, bold: false, showSource: false);
            }
        }

        WriteAgingRow(ws, row, string.Empty, "Grand Total",
            rows.Sum(r => r.ClaimsCurrent), rows.Sum(r => r.BalanceCurrent),
            rows.Sum(r => r.Claims30), rows.Sum(r => r.Balance30),
            rows.Sum(r => r.Claims60), rows.Sum(r => r.Balance60),
            rows.Sum(r => r.Claims90), rows.Sum(r => r.Balance90),
            rows.Sum(r => r.Claims120), rows.Sum(r => r.Balance120),
            rows.Sum(r => r.ClaimsTotal), rows.Sum(r => r.BalanceTotal),
            ColTotal, bold: true, showSource: showSource);

        AutoFitColumns(ws);
        // AdjustToContents under-measures accounting-format values ("$ 194,887.00"),
        // which Excel then renders as "#######".
        int firstValueCol = showSource ? 3 : 2;
        for (int c = firstValueCol; c <= colCount; c++)
        {
            bool isBalance = (c - firstValueCol) % 2 == 1;
            ws.Column(c).Width = Math.Max(ws.Column(c).Width, isBalance ? 17 : 10);
        }
        ws.SheetView.FreezeRows(3);
    }

    private static void WriteAgingRow(
        IXLWorksheet ws, int row, string source, string label,
        int cCur, decimal bCur, int c30, decimal b30, int c60, decimal b60,
        int c90, decimal b90, int c120, decimal b120, int cTot, decimal bTot,
        XLColor bg, bool bold, bool showSource)
    {
        int col = 1;
        if (showSource)
            WriteCell(ws, row, col++, source, bg, isText: true, bold: bold);
        WriteCell(ws, row, col++, label, bg, isText: true, bold: bold);
        WriteCell(ws, row, col++, cCur, bg, bold: bold);
        WriteCell(ws, row, col++, bCur, bg, isCurrency: true, bold: bold);
        WriteCell(ws, row, col++, c30, bg, bold: bold);
        WriteCell(ws, row, col++, b30, bg, isCurrency: true, bold: bold);
        WriteCell(ws, row, col++, c60, bg, bold: bold);
        WriteCell(ws, row, col++, b60, bg, isCurrency: true, bold: bold);
        WriteCell(ws, row, col++, c90, bg, bold: bold);
        WriteCell(ws, row, col++, b90, bg, isCurrency: true, bold: bold);
        WriteCell(ws, row, col++, c120, bg, bold: bold);
        WriteCell(ws, row, col++, b120, bg, isCurrency: true, bold: bold);
        WriteCell(ws, row, col++, cTot, bg, bold: true);
        WriteCell(ws, row, col, bTot, bg, isCurrency: true, bold: true);
    }

    // ?? Panel vs Payment ????????????????????????????????????????????

    private static void BuildPanelPaymentSheet(XLWorkbook wb, List<PanelPaymentRow> rows, string labName)
    {
        // Formatted month grid (no PivotTable) when year/month grain is present — Cove client layout.
        var withPeriod = rows.Any(r => r.BillYear > 1900 && r.BillMonth is >= 1 and <= 12);
        if (withPeriod && LabCollectionPrefix.UsesBilledPaidPanelPayment(labName))
        {
            BuildNwPanelPaymentSheet(wb, rows, labName);
            return;
        }
        if (withPeriod)
        {
            BuildPanelPaymentMonthlySheet(wb, rows, labName);
            return;
        }

        if (TryBuildPanelPaymentPivot(wb, rows, labName)) return;

        var ws = wb.AddWorksheet("Panel Vs Payments");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        string[] headers = ["Panel Name", "No. of Claims", "Insurance Payments"];
        int colCount = headers.Length;

        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"Panel Vs Payments \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;

        // Collapse the per-month grain (Elixir) into one row per panel for the flat export.
        // Augustus ranks by Count of PanelNew; other labs rank by SUM(InsurancePayment).
        var isAugustus = labName.Equals("Augustus_Labs", StringComparison.OrdinalIgnoreCase)
            || labName.Equals("Augustus", StringComparison.OrdinalIgnoreCase);
        var flatRows = rows
            .GroupBy(r => r.PanelName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                PanelName = g.Key,
                NoOfClaims = g.Sum(x => x.NoOfClaims),
                InsurancePayments = g.Sum(x => x.InsurancePayments),
            })
            .OrderByDescending(r => isAugustus || LabCollectionPrefix.IsCoreBio(labName) ? r.NoOfClaims : r.InsurancePayments)
            .ToList();

        for (int i = 0; i < flatRows.Count; i++)
        {
            var r = flatRows[i];
            var bg = XLColor.White;
            WriteCell(ws, row, 1, r.PanelName, bg, isText: true);
            WriteCell(ws, row, 2, r.NoOfClaims, bg);
            WriteCell(ws, row, 3, r.InsurancePayments, bg, isCurrency: true);
            row++;
        }

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(3);
    }

    private static void BuildPanelPaymentMonthlySheet(XLWorkbook wb, List<PanelPaymentRow> rows, string labName)
    {
        var periods = rows
            .Where(r => r.BillYear > 1900 && r.BillMonth is >= 1 and <= 12)
            .Select(r => (Year: r.BillYear, Month: r.BillMonth))
            .Distinct()
            .OrderBy(p => p.Year).ThenBy(p => p.Month)
            .ToList();
        var years = periods.Select(p => p.Year).Distinct().OrderBy(y => y).ToList();

        var pivotRows = rows
            .Where(r => r.BillYear > 1900 && r.BillMonth is >= 1 and <= 12)
            .GroupBy(r => r.PanelName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                PanelName = g.Key,
                Cells = g.GroupBy(r => (Year: r.BillYear, Month: r.BillMonth))
                    .ToDictionary(
                        cg => cg.Key,
                        cg => (Count: cg.Sum(x => x.NoOfClaims), Payment: cg.Sum(x => x.InsurancePayments))),
                TotalClaims = g.Sum(x => x.NoOfClaims),
                TotalPay = g.Sum(x => x.InsurancePayments),
            })
            .ToList();
        if (LabCollectionPrefix.IsNorthWest(labName))
            pivotRows = pivotRows.OrderByDescending(r => r.TotalClaims).ThenByDescending(r => r.TotalPay).ToList();
        else if (!LabCollectionPrefix.UsesSpCollectionLogic(labName))
            pivotRows = pivotRows.OrderByDescending(r => r.TotalPay).ToList();

        const int metrics = 2;
        int colCount = 1 + periods.Count * metrics + years.Count * metrics + metrics;

        var ws = wb.AddWorksheet("Panel Vs Payments");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"Panel Vs Payments — {labName}");
        row++;

        int hRow1 = row;
        WriteMergedHeader(ws, hRow1, hRow1 + 1, 1, 1, "Panel", ColHeader);
        int hCol = 2;
        foreach (var year in years)
        {
            var mons = periods.Where(p => p.Year == year).ToList();
            int span = mons.Count * metrics + metrics;
            WriteMergedHeader(ws, hRow1, hRow1, hCol, hCol + span - 1, year.ToString(), ColHeader);
            hCol += span;
        }
        WriteMergedHeader(ws, hRow1, hRow1, hCol, hCol + metrics - 1, "Grand Total", ColHeader);

        int hRow2 = hRow1 + 1;
        hCol = 2;
        foreach (var year in years)
        {
            foreach (var p in periods.Where(x => x.Year == year))
            {
                var mk = new DateTime(p.Year, p.Month, 1).ToString("MMM");
                WriteMergedHeader(ws, hRow2, hRow2, hCol, hCol + 1, mk, ColHeader);
                hCol += 2;
            }
            WriteMergedHeader(ws, hRow2, hRow2, hCol, hCol + 1, $"Year {year}", ColHeader);
            hCol += 2;
        }
        WriteMergedHeader(ws, hRow2, hRow2, hCol, hCol + 1, "", ColHeader);

        // metric sub-headers on a third row for clarity
        int hRow3 = hRow2 + 1;
        hCol = 2;
        var countHeader = LabCollectionPrefix.IsVariantX(labName) || LabCollectionPrefix.UsesSpCollectionLogic(labName)
            ? "Claim Count"
            : "No. of Claims";
        var paymentHeader = "Insurance Payments";
        void WriteMetricPair()
        {
            WriteHeaderCell(ws, hRow3, hCol++, countHeader, ColHeader);
            WriteHeaderCell(ws, hRow3, hCol++, paymentHeader, ColHeader);
        }
        foreach (var year in years)
        {
            foreach (var _ in periods.Where(x => x.Year == year))
                WriteMetricPair();
            WriteMetricPair();
        }
        WriteMetricPair();

        // Fix merged first column to span 3 header rows
        ws.Range(hRow1, 1, hRow3, 1).Merge();
        ws.Cell(hRow1, 1).Value = "Panel";
        ws.Cell(hRow1, 1).Style.Fill.BackgroundColor = ColHeader;
        ws.Cell(hRow1, 1).Style.Font.Bold = true;
        ws.Cell(hRow1, 1).Style.Font.FontColor = XLColor.White;

        row = hRow3 + 1;
        foreach (var pr in pivotRows)
        {
            var bg = XLColor.White;
            int col = 1;
            WriteCell(ws, row, col++, pr.PanelName, bg, isText: true);
            foreach (var year in years)
            {
                int yClaims = 0;
                decimal yPay = 0m;
                foreach (var p in periods.Where(x => x.Year == year))
                {
                    pr.Cells.TryGetValue((p.Year, p.Month), out var cell);
                    WriteCell(ws, row, col++, cell.Count, bg);
                    WriteCell(ws, row, col++, cell.Payment, bg, isCurrency: true);
                    yClaims += cell.Count;
                    yPay += cell.Payment;
                }
                WriteCell(ws, row, col++, yClaims, bg);
                WriteCell(ws, row, col++, yPay, bg, isCurrency: true);
            }
            WriteCell(ws, row, col++, pr.TotalClaims, bg);
            WriteCell(ws, row, col, pr.TotalPay, bg, isCurrency: true);
            row++;
        }

        // Grand Total footer (matches web tfoot) — claims + payments per month / year / overall
        if (pivotRows.Count > 0)
        {
            int col = 1;
            WriteCell(ws, row, col++, "Grand Total", ColTotal, isText: true, bold: true);
            foreach (var year in years)
            {
                int yClaims = 0;
                decimal yPay = 0m;
                foreach (var p in periods.Where(x => x.Year == year))
                {
                    var monthClaims = pivotRows.Sum(pr =>
                        pr.Cells.TryGetValue((p.Year, p.Month), out var cell) ? cell.Count : 0);
                    var monthPay = pivotRows.Sum(pr =>
                        pr.Cells.TryGetValue((p.Year, p.Month), out var cell) ? cell.Payment : 0m);
                    WriteCell(ws, row, col++, monthClaims, ColTotal, bold: true);
                    WriteCell(ws, row, col++, monthPay, ColTotal, isCurrency: true, bold: true);
                    yClaims += monthClaims;
                    yPay += monthPay;
                }
                WriteCell(ws, row, col++, yClaims, ColTotal, bold: true);
                WriteCell(ws, row, col++, yPay, ColTotal, isCurrency: true, bold: true);
            }
            WriteCell(ws, row, col++, pivotRows.Sum(pr => pr.TotalClaims), ColTotal, bold: true);
            WriteCell(ws, row, col, pivotRows.Sum(pr => pr.TotalPay), ColTotal, isCurrency: true, bold: true);
        }

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(hRow3);
        ws.SheetView.FreezeColumns(1);
    }

    /// <summary>
    /// Panel Vs Payment with Billed Claim Count, Total Billed Charges, Paid Claim Count and Insurance
    /// Payment per billed month, sorted by Billed Claim Count. NorthWest: PanelType x ChargeEnteredDate;
    /// Cove: Panelname x FirstBilledDate.
    /// </summary>
    private static void BuildNwPanelPaymentSheet(XLWorkbook wb, List<PanelPaymentRow> rows, string labName)
    {
        var periodRows = rows.Where(r => r.BillYear > 1900 && r.BillMonth is >= 1 and <= 12).ToList();
        var periods = periodRows
            .Select(r => (Year: r.BillYear, Month: r.BillMonth))
            .Distinct()
            .OrderBy(p => p.Year).ThenBy(p => p.Month)
            .ToList();
        var years = periods.Select(p => p.Year).Distinct().OrderBy(y => y).ToList();

        static (int BilledClaims, decimal BilledCharges, int PaidClaims, decimal Payments) Sum(IEnumerable<PanelPaymentRow> src)
        {
            var list = src as IList<PanelPaymentRow> ?? src.ToList();
            return (list.Sum(x => x.BilledClaims), list.Sum(x => x.BilledCharges),
                    list.Sum(x => x.NoOfClaims), list.Sum(x => x.InsurancePayments));
        }

        var panels = periodRows
            .GroupBy(r => r.PanelName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                PanelName = g.Key,
                Cells = g.GroupBy(r => (Year: r.BillYear, Month: r.BillMonth)).ToDictionary(cg => cg.Key, cg => Sum(cg)),
                Total = Sum(g)
            })
            .OrderByDescending(p => p.Total.BilledClaims).ThenByDescending(p => p.Total.PaidClaims)
            .ToList();

        string[] metricHeaders = ["Billed Claim Count", "Total Billed Charges", "Paid Claim Count", "Insurance Payment"];
        int metrics = metricHeaders.Length;
        int colCount = 1 + periods.Count * metrics + years.Count * metrics + metrics;

        var ws = wb.AddWorksheet("Panel Vs Payments");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);
        ExcelTheme.Collection.WriteTitleBar(ws, 1, colCount, $"Panel Vs Payments — {labName}");

        int hRow1 = 2, hRow2 = 3, hRow3 = 4;
        int hCol = 2;
        foreach (var year in years)
        {
            int span = periods.Count(p => p.Year == year) * metrics + metrics;
            WriteMergedHeader(ws, hRow1, hRow1, hCol, hCol + span - 1, year.ToString(), ColHeader);
            hCol += span;
        }
        WriteMergedHeader(ws, hRow1, hRow2, hCol, hCol + metrics - 1, "Grand Total", ColHeader);

        hCol = 2;
        foreach (var year in years)
        {
            foreach (var p in periods.Where(x => x.Year == year))
            {
                WriteMergedHeader(ws, hRow2, hRow2, hCol, hCol + metrics - 1,
                    new DateTime(p.Year, p.Month, 1).ToString("MMM"), ColHeader);
                hCol += metrics;
            }
            WriteMergedHeader(ws, hRow2, hRow2, hCol, hCol + metrics - 1, $"{year} Total", ColHeader);
            hCol += metrics;
        }

        hCol = 2;
        int metricGroups = periods.Count + years.Count + 1;
        for (int g = 0; g < metricGroups; g++)
            foreach (var h in metricHeaders)
                WriteHeaderCell(ws, hRow3, hCol++, h, ColHeader);

        WriteMergedHeader(ws, hRow1, hRow3, 1, 1, "Panel", ColHeader);

        void WriteValues(int r, ref int col, (int BilledClaims, decimal BilledCharges, int PaidClaims, decimal Payments) v, XLColor bg)
        {
            WriteCell(ws, r, col++, v.BilledClaims, bg);
            WriteCell(ws, r, col++, v.BilledCharges, bg, isCurrency: true);
            WriteCell(ws, r, col++, v.PaidClaims, bg);
            WriteCell(ws, r, col++, v.Payments, bg, isCurrency: true);
        }

        int row = hRow3 + 1;
        foreach (var pr in panels)
        {
            var bg = XLColor.White;
            int col = 1;
            WriteCell(ws, row, col++, pr.PanelName, bg, isText: true);
            foreach (var year in years)
            {
                foreach (var p in periods.Where(x => x.Year == year))
                {
                    pr.Cells.TryGetValue((p.Year, p.Month), out var cell);
                    WriteValues(row, ref col, cell, bg);
                }
                WriteValues(row, ref col, Sum(periodRows.Where(r => r.BillYear == year
                    && string.Equals(r.PanelName, pr.PanelName, StringComparison.OrdinalIgnoreCase))), bg);
            }
            WriteValues(row, ref col, pr.Total, bg);
            row++;
        }

        {
            int col = 1;
            WriteCell(ws, row, col++, "Grand Total", ColTotal, isText: true);
            foreach (var year in years)
            {
                foreach (var p in periods.Where(x => x.Year == year))
                    WriteValues(row, ref col, Sum(periodRows.Where(r => r.BillYear == p.Year && r.BillMonth == p.Month)), ColTotal);
                WriteValues(row, ref col, Sum(periodRows.Where(r => r.BillYear == year)), ColTotal);
            }
            WriteValues(row, ref col, Sum(periodRows), ColTotal);
            ws.Row(row).Style.Font.Bold = true;
        }

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(hRow3);
        ws.SheetView.FreezeColumns(1);
    }

    // ?? Insurance vs Payment % ??????????????????????????????????????

    private static void BuildInsurancePaymentPctSheet(XLWorkbook wb, List<InsurancePaymentPctRow> rows, string labName)
    {
        if (TryBuildInsurancePaymentPctPivot(wb, rows, labName)) return;

        var ws = wb.AddWorksheet("Insurance vs Payment %");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        var isInHealth = LabCollectionPrefix.IsInHealthDtr(labName)
            || LabCollectionPrefix.UsesSpCollectionLogic(labName)
            || LabCollectionPrefix.IsNorthWest(labName)
            || LabCollectionPrefix.IsAugustus(labName);
        var isVariantX = LabCollectionPrefix.IsVariantX(labName);
        // VariantX: AVG(PaymentPercent) + claim-count sort; include Grand Total like InHealth-style labs.
        var writeGrandTotal = isInHealth || isVariantX || LabCollectionPrefix.IsWellHealth(labName);
        string[] headers = isInHealth || isVariantX
            ? ["Row Labels", "Count of ClaimID", "Sum of InsurancePayment", "Average of PaymentPercent"]
            : ["Payer Name", "Total Claims", "Insurance Payments", "Payment %"];
        int colCount = headers.Length;

        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"Insurance vs Payment % \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;

        var exportRows = isVariantX || LabCollectionPrefix.IsAugustus(labName)
            ? rows.OrderByDescending(r => r.TotalClaims).ThenByDescending(r => r.InsurancePayments).ToList()
            : rows;

        for (int i = 0; i < exportRows.Count; i++)
        {
            var r = exportRows[i];
            var bg = XLColor.White;
            WriteCell(ws, row, 1, r.PayerName, bg, isText: true);
            WriteCell(ws, row, 2, r.TotalClaims, bg);
            WriteCell(ws, row, 3, r.InsurancePayments, bg, isCurrency: true);
            WriteCell(ws, row, 4, r.PaymentPct, bg, isPct: true);
            row++;
        }

        if (writeGrandTotal && exportRows.Count > 0)
        {
            var totalClaims = exportRows.Sum(r => r.TotalClaims);
            var avgPct = exportRows[0].TotalPaymentPctFromSp
                ?? (totalClaims == 0 ? 0m
                    : Math.Round(exportRows.Sum(r => r.PaymentPct * r.TotalClaims) / totalClaims, 2));
            WriteCell(ws, row, 1, "Grand Total", ColTotal, isText: true, bold: true);
            WriteCell(ws, row, 2, totalClaims, ColTotal, bold: true);
            WriteCell(ws, row, 3, exportRows.Sum(r => r.InsurancePayments), ColTotal, isCurrency: true, bold: true);
            WriteCell(ws, row, 4, avgPct, ColTotal, isPct: true, bold: true);
        }

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(3);
    }

    // ?? CPT vs Payment % ????????????????????????????????????????????

    private static void BuildCptPaymentPctSheet(XLWorkbook wb, List<CptPaymentPctRow> rows, string labName)
    {
        if (TryBuildCptPaymentPctPivot(wb, rows, labName)) return;

        var isVarXCpt = LabCollectionPrefix.IsVariantX(labName)
            || (rows.Count > 0 && rows[0].HasChargeAmount && !rows.Any(r => r.IsPanelRow));
        var ws = wb.AddWorksheet(LabCollectionPrefix.IsCoreBio(labName) ? "CPT vs Payment (%)" : isVarXCpt ? "CPT vs Payment" : "CPT vs Payment %");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        if (rows.Any(r => r.IsPanelRow))
        {
            WriteCptPanelHierarchy(ws, rows, labName);
            return;
        }

        if (isVarXCpt)
        {
            WriteCptUnitsAndCharges(ws, rows, labName);
            return;
        }

        if (LabCollectionPrefix.IsCoreBio(labName))
        {
            WriteCptUnitsAndAveragePct(ws, rows, labName);
            return;
        }

        if (LabCollectionPrefix.UsesCoreBioCollectionLayout(labName))
        {
            WriteCptUnitsAndPayments(ws, rows, labName);
            return;
        }

        var isNorthWest = LabCollectionPrefix.IsNorthWest(labName);
        string[] headers = LabCollectionPrefix.IsInHealthDtr(labName) || isNorthWest
            ? ["CPT Code", "Count of ClaimID", "Average of PaymentPercent"]
            : ["CPT Code", "Service Units", "Payment %"];
        int colCount = headers.Length;

        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"CPT vs Payment % \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;

        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var bg = XLColor.White;
            WriteCell(ws, row, 1, r.CptCode, bg, isText: true);
            WriteCell(ws, row, 2, r.SumServiceUnits, bg);
            WriteCell(ws, row, 3, r.PaymentPct, bg, isPct: true);
            row++;
        }

        if ((LabCollectionPrefix.IsInHealthDtr(labName) || isNorthWest) && rows.Count > 0)
        {
            var paidChg = rows.Sum(r => r.PaidChargeAmount);
            var avgPct = rows[0].TotalPaymentPctFromSp
                ?? (paidChg == 0 ? 0m : Math.Round(rows.Sum(r => r.PaidInsurancePayment) / paidChg * 100m, 2));
            WriteCell(ws, row, 1, "Grand Total", ColTotal, isText: true, bold: true);
            WriteCell(ws, row, 2, rows.Sum(r => r.SumServiceUnits), ColTotal, bold: true);
            WriteCell(ws, row, 3, avgPct, ColTotal, isPct: true, bold: true);
        }

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(3);
    }

    /// <summary>CoreBio: CPT Code | Units (Sum of Units) | Sum of InsurancePayment | PaymentPercent (Average of PaymentPercent), in SP order (units DESC).</summary>
    private static void WriteCptUnitsAndAveragePct(IXLWorksheet ws, List<CptPaymentPctRow> rows, string labName)
    {
        string[] headers = ["CPT Code", "Units", "Sum of InsurancePayment", "PaymentPercent"];
        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, headers.Length, $"CPT vs Payment (%) \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;

        foreach (var r in rows)
        {
            WriteCell(ws, row, 1, r.CptCode, XLColor.White, isText: true);
            WriteCell(ws, row, 2, r.SumServiceUnits, XLColor.White);
            WriteCell(ws, row, 3, r.PaidInsurancePayment, XLColor.White, isCurrency: true);
            WriteCell(ws, row, 4, r.SnapshotPaymentPct ?? 0m, XLColor.White, isPct: true);
            row++;
        }

        var grandPct = rows.Count == 0 ? 0m : rows[0].TotalPaymentPctFromSp ?? 0m;
        WriteCell(ws, row, 1, "Grand Total", ColTotal, isText: true, bold: true);
        WriteCell(ws, row, 2, rows.Sum(r => r.SumServiceUnits), ColTotal, bold: true);
        WriteCell(ws, row, 3, rows.Sum(r => r.PaidInsurancePayment), ColTotal, isCurrency: true, bold: true);
        WriteCell(ws, row, 4, grandPct, ColTotal, isPct: true, bold: true);

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(2);
    }

    /// <summary>Texas Diagnostic / PNC: CPT Code | Sum of Units | Sum of InsurancePayment, in SP order (units DESC).</summary>
    private static void WriteCptUnitsAndPayments(IXLWorksheet ws, List<CptPaymentPctRow> rows, string labName)
    {
        string[] headers = ["CPT Code", "Sum of Units", "Sum of InsurancePayment"];
        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, headers.Length, $"CPT vs Payment \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;

        foreach (var r in rows)
        {
            WriteCell(ws, row, 1, r.CptCode, XLColor.White, isText: true);
            WriteCell(ws, row, 2, r.SumServiceUnits, XLColor.White);
            WriteCell(ws, row, 3, r.PaidInsurancePayment, XLColor.White, isCurrency: true);
            row++;
        }

        WriteCell(ws, row, 1, "Grand Total", ColTotal, isText: true, bold: true);
        WriteCell(ws, row, 2, rows.Sum(r => r.SumServiceUnits), ColTotal, bold: true);
        WriteCell(ws, row, 3, rows.Sum(r => r.PaidInsurancePayment), ColTotal, isCurrency: true, bold: true);

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(2);
    }

    /// <summary>VariantX CPT vs Payment: CPT Code | Sum of Units | Sum of Total Charges (no Payment %).</summary>
    private static void WriteCptUnitsAndCharges(IXLWorksheet ws, List<CptPaymentPctRow> rows, string labName)
    {
        string[] headers = ["CPT Code", "Sum of Units", "Sum of Total Charges"];
        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, headers.Length, $"CPT vs Payment \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;

        foreach (var r in rows)
        {
            WriteCell(ws, row, 1, r.CptCode, XLColor.White, isText: true);
            WriteCell(ws, row, 2, r.SumServiceUnits, XLColor.White);
            WriteCell(ws, row, 3, r.PaidChargeAmount, XLColor.White, isCurrency: true);
            row++;
        }

        WriteCell(ws, row, 1, "Grand Total", ColTotal, isText: true, bold: true);
        WriteCell(ws, row, 2, rows.Sum(r => r.SumServiceUnits), ColTotal, bold: true);
        WriteCell(ws, row, 3, rows.Sum(r => r.PaidChargeAmount), ColTotal, isCurrency: true, bold: true);

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(2);
    }

    /// <summary>Panel -> CPT rows in SP order; each panel is a collapsible group over its CPT codes.</summary>
    private static void WriteCptPanelHierarchy(IXLWorksheet ws, List<CptPaymentPctRow> rows, string labName)
    {
        var showsPay = rows[0].HasInsurancePayment;
        // WellHealth: Sum of Units and Sum of ChargeAmount (held in PaidChargeAmount), no Payment %.
        var showsCharge = rows[0].HasChargeAmount;
        // Analyze Pathology: Line Level Data, the count column holds Sum of Units.
        var countHeader = LabCollectionPrefix.IsAnalyzePathology(labName) || showsCharge ? "Sum of Units" : "Claim Count";
        string[] headers = showsCharge
            ? ["Panel name / CPT Code", countHeader, "Charge Amount"]
            : showsPay
            ? ["Panel name / CPT Code", countHeader, "Insurance Payments", "Average Payment %"]
            : ["Panel name / CPT Code", countHeader, "Average Payment %"];
        var pctCol = showsPay ? 4 : 3;
        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, headers.Length, $"CPT vs Payment % \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;

        ws.Outline.SummaryVLocation = XLOutlineSummaryVLocation.Top;
        int firstChild = -1;
        void CloseGroup(int lastRow)
        {
            if (firstChild > 0 && lastRow >= firstChild)
                ws.Rows(firstChild, lastRow).Group();
            firstChild = -1;
        }

        foreach (var r in rows)
        {
            if (r.IsPanelRow)
            {
                CloseGroup(row - 1);
                WriteCell(ws, row, 1, r.CptCode, XLColor.White, isText: true, bold: true);
                WriteCell(ws, row, 2, (int)r.SumServiceUnits, XLColor.White, bold: true);
                if (showsCharge)
                {
                    WriteCell(ws, row, 3, r.PaidChargeAmount, XLColor.White, isCurrency: true, bold: true);
                }
                else
                {
                    if (showsPay) WriteCell(ws, row, 3, r.PaidInsurancePayment, XLColor.White, isCurrency: true, bold: true);
                    WriteCell(ws, row, pctCol, r.PaymentPct, XLColor.White, isPct: true, bold: true);
                }
                firstChild = row + 1;
            }
            else
            {
                WriteCell(ws, row, 1, $"  {r.CptCode}", ColChild, isText: true);
                WriteCell(ws, row, 2, (int)r.SumServiceUnits, ColChild);
                if (showsCharge)
                {
                    WriteCell(ws, row, 3, r.PaidChargeAmount, ColChild, isCurrency: true);
                }
                else
                {
                    if (showsPay) WriteCell(ws, row, 3, r.PaidInsurancePayment, ColChild, isCurrency: true);
                    WriteCell(ws, row, pctCol, r.PaymentPct, ColChild, isPct: true);
                }
            }
            row++;
        }
        CloseGroup(row - 1);

        WriteCell(ws, row, 1, "Grand Total", ColTotal, isText: true, bold: true);
        WriteCell(ws, row, 2, (int)rows.Where(r => r.IsPanelRow).Sum(r => r.SumServiceUnits), ColTotal, bold: true);
        if (showsCharge)
        {
            WriteCell(ws, row, 3, rows.Where(r => r.IsPanelRow).Sum(r => r.PaidChargeAmount), ColTotal, isCurrency: true, bold: true);
        }
        else
        {
            if (showsPay)
                WriteCell(ws, row, 3, rows.Where(r => r.IsPanelRow).Sum(r => r.PaidInsurancePayment), ColTotal, isCurrency: true, bold: true);
            WriteCell(ws, row, pctCol, rows[0].TotalPaymentPctFromSp ?? 0m, ColTotal, isPct: true, bold: true);
        }

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(3);
    }

    // ?? Panel Averages ??????????????????????????????????????????????

    private static void BuildPanelAveragesSheet(
        XLWorkbook wb, List<PanelAveragesRow> rows, PanelAveragesMetrics? grandTotal, string labName)
    {
        var spLogic = LabCollectionPrefix.UsesSpCollectionLogic(labName);
        var ws = wb.AddWorksheet(spLogic ? "Panel Average" : "Panel Averages");
        ws.TabColor = ExcelTheme.Collection.TabPeach;
        ExcelTheme.ApplyDefaults(ws);

        string[] headers = spLogic
            ?
            [
                "Description", "No of Claims", "Total Billed Amount", "Average Billed Amount",
                "No of Paid Claims", "Fully Paid Amount", "Average Fully Paid Amount",
                "No of Adjudicated Claims", "Total Payments (Fully Paid + Partial Paid)", "Average Adjudicated Amount",
                "No of Claims > 30", "All Payments - Above > 30", "Average Amount - Above > 30",
                "No of Claims > 60", "All Payments - Above > 60", "Average Amount - Above > 60"
            ]
            :
            [
                "Panel / Payer", "Claims", "Total Charges", "Avg Billed",
                "Carrier Payment", "Avg Carrier Payment",
                "Fully Paid #", "Fully Paid Amt", "Avg Fully Paid",
                "Adjudicated #", "Adjudicated Amt", "Avg Adjudicated",
                "30-Day #", "30-Day Amt", "Avg 30-Day",
                "60-Day #", "60-Day Amt", "Avg 60-Day"
            ];
        int colCount = headers.Length;

        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, spLogic
            ? $"Panel Average \u2014 Bill Status: Billed, Billed - Self Pay | Top 3 insurance by claim count \u2014 {labName}"
            : $"Panel Averages \u2014 Last 6 Months | Deposit / Posted Date \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;

        // Mirror the report tab: each panel is a collapsible outline group over its payers.
        ws.Outline.SummaryVLocation = XLOutlineSummaryVLocation.Top;

        foreach (var panel in rows)
        {
            WritePanelAveragesMetricsRow(ws, row, panel.PanelName, panel.Metrics, XLColor.White, bold: true, !spLogic);
            row++;

            int firstChild = row;
            foreach (var payer in panel.Payers)
            {
                WritePanelAveragesMetricsRow(ws, row, $"  {payer.PayerName}", payer.Metrics, ColChild, bold: false, !spLogic);
                row++;
            }
            if (row > firstChild)
            {
                ws.Rows(firstChild, row - 1).Group();
                ws.Rows(firstChild, row - 1).Collapse();
            }
        }

        if (grandTotal is not null)
        {
            WritePanelAveragesMetricsRow(ws, row, "Grand Total", grandTotal, ColTotal, bold: true, !spLogic);
            ws.Range(row, 1, row, colCount).Style.Font.Bold = true;
        }

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(3);
    }

    private static void WritePanelAveragesMetricsRow(
        IXLWorksheet ws, int row, string label, PanelAveragesMetrics m, XLColor bg, bool bold,
        bool includeCarrierPayment = true)
    {
        int col = 1;
        WriteCell(ws, row, col++, label, bg, isText: true, bold: bold);
        WriteCell(ws, row, col++, m.ClaimCount, bg);
        WriteCell(ws, row, col++, m.TotalCharges, bg, isCurrency: true);
        WriteCell(ws, row, col++, m.AvgBilled, bg, isCurrency: true);
        if (includeCarrierPayment)
        {
            WriteCell(ws, row, col++, m.CarrierPayment, bg, isCurrency: true);
            WriteCell(ws, row, col++, m.AvgCarrierPayment, bg, isCurrency: true);
        }
        WriteCell(ws, row, col++, m.FullyPaidCount, bg);
        WriteCell(ws, row, col++, m.FullyPaidAmount, bg, isCurrency: true);
        WriteCell(ws, row, col++, m.AvgFullyPaid, bg, isCurrency: true);
        WriteCell(ws, row, col++, m.AdjudicatedCount, bg);
        WriteCell(ws, row, col++, m.AdjudicatedAmount, bg, isCurrency: true);
        WriteCell(ws, row, col++, m.AvgAdjudicated, bg, isCurrency: true);
        WriteCell(ws, row, col++, m.Days30Count, bg);
        WriteCell(ws, row, col++, m.Days30Amount, bg, isCurrency: true);
        WriteCell(ws, row, col++, m.AvgDays30, bg, isCurrency: true);
        WriteCell(ws, row, col++, m.Days60Count, bg);
        WriteCell(ws, row, col++, m.Days60Amount, bg, isCurrency: true);
        WriteCell(ws, row, col, m.AvgDays60, bg, isCurrency: true);
    }

    // ?? Average Payments (Per Panel | Last 3/6 Months | Date of Service) ?????

    internal const string AvgPaymentsDosSheetName       = "Avg Payments - DOS";
    internal const string AvgPaymentsCheckDateSheetName = "Avg Payments - Check Date";
    internal const string PanelAveragesDosSheetName       = "Panel Averages - by DOS";
    internal const string PanelAveragesCheckDateSheetName = "Panel Averages - by Check Date";
    internal const string PanelAveragesPostedDateSheetName = "Panel Averages - by Posted Date";

    private static void BuildAvgPaymentsSheet(
        XLWorkbook wb, PanelAveragesResult result, int lastMonths = 6,
        string? sheetName = null, string basisLabel = "Date of Service")
    {
        if (result.PanelRows.Count == 0) return;

        sheetName ??= lastMonths <= 3 ? "Avg payments_Last 3 Months" : "Avg Payments";
        var windowText = result.WindowFrom.HasValue && result.WindowTo.HasValue
            ? $" ({result.WindowFrom.Value:MM/dd/yyyy} - {result.WindowTo.Value:MM/dd/yyyy})"
            : string.Empty;
        var ws = wb.AddWorksheet(sheetName);
        ws.TabColor = ExcelTheme.Collection.TabPeach;
        ExcelTheme.ApplyDefaults(ws);

        string[] headers =
        [
            "Panel & Payer", "No. of Claims", "Total Billed Amount", "Average Billed Amount",
            "No. of Paid Claims", "Fully Paid Amount", "Average Fully Paid Amount",
            "No. of Adjudicated Claims", "Total Payments (Fully Paid + Partial Paid)", "Average Adjudicated Amount",
            "No. of Claims - Above > 30", "All Payments - Above > 30", "Average Amount Above > 30",
            "No. of Claims - Above > 60", "All Payments - Above > 60", "Average Amount Above > 60"
        ];
        int colCount = headers.Length;

        int row = 1;
        var isPanelAveragesTitle = sheetName.StartsWith("Panel Averages", StringComparison.OrdinalIgnoreCase);
        var titlePrefix = isPanelAveragesTitle ? "Panel Averages" : "Average Payments";
        var threeMonthNote = lastMonths <= 3 && isPanelAveragesTitle
            ? " (3 calendar months ending at max DOS month)"
            : string.Empty;
        ExcelTheme.Collection.WriteTitleBar(
            ws, row, colCount,
            $"{titlePrefix} - Per Panel | Last {lastMonths} Months{threeMonthNote} | Based on {basisLabel}{windowText}");
        row++;

        var panelHdr   = ExcelTheme.Collection.AvgPayCovePanel;
        var summaryHdr = ExcelTheme.Collection.AvgPayCoveSummary;
        var fpHdr      = ExcelTheme.Collection.AvgPayCoveFullyPaid;
        var adjHdr     = ExcelTheme.Collection.AvgPayCoveAdjudicated;
        var d30Hdr     = ExcelTheme.Collection.AvgPayCove30Day;
        var d60Hdr     = ExcelTheme.Collection.AvgPayCove60Day;
        var panelBg    = XLColor.White;
        var totalBg    = ExcelTheme.Collection.AvgPayCoveTotal;

        int groupHeaderRow = row;
        int leafHeaderRow = row + 1;

        // The first four summary headers span both header rows, matching the client workbook.
        WriteMergedHeader(ws, groupHeaderRow, leafHeaderRow, 1, 1, headers[0], panelHdr);
        for (int c = 2; c <= 4; c++)
            WriteMergedHeader(ws, groupHeaderRow, leafHeaderRow, c, c, headers[c - 1], summaryHdr);

        WriteMergedHeader(ws, groupHeaderRow, groupHeaderRow, 5, 7,  "Fully Paid",  fpHdr);
        WriteMergedHeader(ws, groupHeaderRow, groupHeaderRow, 8, 10, "Adjudicated", adjHdr);
        WriteMergedHeader(ws, groupHeaderRow, groupHeaderRow, 11, 13, "30 Days",    d30Hdr);
        WriteMergedHeader(ws, groupHeaderRow, groupHeaderRow, 14, 16, "60 Days",    d60Hdr);

        XLColor[] leafColors =
        [
            fpHdr, fpHdr, fpHdr,
            adjHdr, adjHdr, adjHdr,
            d30Hdr, d30Hdr, d30Hdr,
            d60Hdr, d60Hdr, d60Hdr
        ];
        for (int c = 5; c <= headers.Length; c++)
            WriteHeaderCell(ws, leafHeaderRow, c, headers[c - 1], leafColors[c - 5]);

        row = leafHeaderRow + 1;
        int freezeRow = row;

        ws.Outline.SummaryVLocation = XLOutlineSummaryVLocation.Top;

        foreach (var panel in result.PanelRows)
        {
            WriteAvgPayMetricsRow(ws, row, panel.PanelName, panel.Metrics, panelBg, bold: true);
            row++;

            int firstChild = row;
            foreach (var payer in panel.Payers)
            {
                WriteAvgPayMetricsRow(ws, row, $"  {payer.PayerName}", payer.Metrics, ColChild, bold: false);
                row++;
            }
            if (row > firstChild)
            {
                ws.Rows(firstChild, row - 1).Group();
                ws.Rows(firstChild, row - 1).Collapse();
            }
        }

        // Client Excel includes a Total row (sum of panel metrics; averages = sum/count).
        if (result.PanelRows.Count > 0)
        {
            var total = result.PanelRows.Aggregate(
                new PanelAveragesMetrics(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                (acc, p) => new PanelAveragesMetrics(
                    acc.ClaimCount + p.Metrics.ClaimCount,
                    acc.TotalCharges + p.Metrics.TotalCharges,
                    acc.CarrierPayment + p.Metrics.CarrierPayment,
                    acc.FullyPaidCount + p.Metrics.FullyPaidCount,
                    acc.FullyPaidAmount + p.Metrics.FullyPaidAmount,
                    acc.AdjudicatedCount + p.Metrics.AdjudicatedCount,
                    acc.AdjudicatedAmount + p.Metrics.AdjudicatedAmount,
                    acc.Days30Count + p.Metrics.Days30Count,
                    acc.Days30Amount + p.Metrics.Days30Amount,
                    acc.Days60Count + p.Metrics.Days60Count,
                    acc.Days60Amount + p.Metrics.Days60Amount)
                {
                    AverageOverAllClaims = acc.AverageOverAllClaims || p.Metrics.AverageOverAllClaims
                });
            WriteAvgPayMetricsRow(ws, row, "Total", total, totalBg, bold: true);
            row++;
        }

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(freezeRow - 1);
    }

    private static void WriteAvgPayMetricsRow(
        IXLWorksheet ws, int row, string label, PanelAveragesMetrics m, XLColor bg, bool bold)
    {
        int col = 1;
        WriteCell(ws, row, col++, label,             bg, isText: true, bold: bold);
        WriteCell(ws, row, col++, m.ClaimCount,      bg);
        WriteCell(ws, row, col++, m.TotalCharges,    bg, isCurrency: true);
        WriteCell(ws, row, col++, m.AvgBilled,       bg, isCurrency: true);
        WriteCell(ws, row, col++, m.FullyPaidCount,  bg);
        WriteCell(ws, row, col++, m.FullyPaidAmount, bg, isCurrency: true);
        WriteCell(ws, row, col++, m.AvgFullyPaid,    bg, isCurrency: true);
        WriteCell(ws, row, col++, m.AdjudicatedCount,  bg);
        WriteCell(ws, row, col++, m.AdjudicatedAmount, bg, isCurrency: true);
        WriteCell(ws, row, col++, m.AvgAdjudicated,    bg, isCurrency: true);
        WriteCell(ws, row, col++, m.Days30Count,  bg);
        WriteCell(ws, row, col++, m.Days30Amount, bg, isCurrency: true);
        WriteCell(ws, row, col++, m.AvgDays30,   bg, isCurrency: true);
        WriteCell(ws, row, col++, m.Days60Count,  bg);
        WriteCell(ws, row, col++, m.Days60Amount, bg, isCurrency: true);
        WriteCell(ws, row, col,   m.AvgDays60,   bg, isCurrency: true);
    }

    // ?? Status Summary ??????????????????????????????????????????????

    private static void BuildStatusSummarySheet(XLWorkbook wb, StatusSummaryResult result, string labName)
    {

        if (!result.HasData) return;

        var ws = wb.AddWorksheet("Status Summary");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        // Summary rows appear ABOVE their detail rows (parent before children)
        ws.Outline.SummaryVLocation = XLOutlineSummaryVLocation.Top;

        var claimStatusBg = XLColor.White;
        var panelBg       = XLColor.White;
        var cptBg         = XLColor.White;
        var payerBg       = XLColor.White;
        var grandBg       = ColTotal;

        // 5 columns � no separate "Level" column; hierarchy is visual
        var ssCharge = result.HasChargeAmount;
        string[] headers = ssCharge
            ? ["Row Labels", "Count of Claims", "Sum of ChargeAmount", "Ins. Payments", "Ins. Balance", "Pt Balance"]
            : ["Row Labels", "Count of Claims", "Ins. Payments", "Ins. Balance", "Pt Balance"];
        int colCount = headers.Length;
        decimal? Charge(decimal value) => ssCharge ? value : null;
        // Without a panel level (NorthWest) CPT and payer rows move up one outline level.
        var hasPanelLevel = result.HasPanelLevel;
        var cptLevel = hasPanelLevel ? 2 : 1;

        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"Status Summary \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;
        ws.SheetView.FreezeRows(row - 1);

        foreach (var csRow in result.Rows)
        {
            // L1 � ClaimStatus: no outline level (always visible), dark header
            WriteSsRow(ws, row++, csRow.ClaimStatus,
                csRow.NoClaims, csRow.InsurancePayments, csRow.InsuranceBalance, csRow.PatientBalance,
                claimStatusBg, XLColor.Black, bold: false, indent: 0, outlineLevel: 0, Charge(csRow.ChargeAmount));

            foreach (var panelRow in csRow.PanelRows)
            {
                // L2 � Panel: outline level 1
                if (hasPanelLevel)
                    WriteSsRow(ws, row++, panelRow.PanelName,
                        panelRow.NoClaims, panelRow.InsurancePayments, panelRow.InsuranceBalance, panelRow.PatientBalance,
                        panelBg, XLColor.Black, bold: false, indent: 1, outlineLevel: 1, Charge(panelRow.ChargeAmount));

                foreach (var cptRow in panelRow.CptRows)
                {
                    // L3 � CPT: outline level 2
                    WriteSsRow(ws, row++, cptRow.CptCode,
                        cptRow.NoClaims, cptRow.InsurancePayments, cptRow.InsuranceBalance, cptRow.PatientBalance,
                        cptBg, XLColor.Black, bold: false, indent: cptLevel, outlineLevel: cptLevel, Charge(cptRow.ChargeAmount));

                    foreach (var payerRow in cptRow.Payers)
                    {
                        // L4 � Payer: outline level 3 (deepest, initially visible)
                        WriteSsRow(ws, row++, payerRow.PayerName,
                            payerRow.NoClaims, payerRow.InsurancePayments, payerRow.InsuranceBalance, payerRow.PatientBalance,
                            payerBg, XLColor.Black, bold: false, indent: cptLevel + 2, outlineLevel: cptLevel + 1, Charge(payerRow.ChargeAmount));
                    }
                }
            }
        }

        // Grand Total
        var grandLabel = ws.Cell(row, 1);
        grandLabel.Value = "Grand Total";
        grandLabel.Style.Fill.BackgroundColor = grandBg;
        grandLabel.Style.Font.Bold = true;
        grandLabel.Style.Font.FontColor = XLColor.White;

        int gc = 2;
        WriteGrandTotalCell(ws, row, gc++, result.GrandNoClaims,          grandBg);
        if (ssCharge)
            WriteGrandTotalCell(ws, row, gc++, result.GrandChargeAmount,  grandBg, isCurrency: true);
        WriteGrandTotalCell(ws, row, gc++, result.GrandInsurancePayments, grandBg, isCurrency: true);
        WriteGrandTotalCell(ws, row, gc++, result.GrandInsuranceBalance,  grandBg, isCurrency: true);
        WriteGrandTotalCell(ws, row, gc,   result.GrandPatientBalance,    grandBg, isCurrency: true);

        ws.Column(1).Width = 46;
        ws.Column(2).Width = 16;
        for (int c = 3; c <= colCount; c++)
            ws.Column(c).Width = 20;
        ExcelTheme.FinishOutline(ws);
    }

    /// <summary>Writes one Status Summary data row with outline grouping and accounting-style currency.
    /// When <paramref name="chargeAmount"/> is set it is written before Ins. Payments.</summary>
    private static void WriteSsRow(
        IXLWorksheet ws, int rowNum, string label,
        int noClaims, decimal insPayments, decimal insBalance, decimal ptBalance,
        XLColor bg, XLColor fontColor, bool bold, int indent, int outlineLevel,
        decimal? chargeAmount = null)
    {
        if (outlineLevel > 0)
            ws.Row(rowNum).OutlineLevel = outlineLevel;

        ApplySsStyle(ws.Cell(rowNum, 1), bg, fontColor, bold, indent);
        ws.Cell(rowNum, 1).Value = label;

        var claimsCell = ws.Cell(rowNum, 2);
        claimsCell.Value = noClaims;
        claimsCell.Style.NumberFormat.Format = ExcelTheme.Collection.CountNumberFormat;
        claimsCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
        ApplySsStyle(claimsCell, bg, fontColor, bold, 0);

        int col = 3;
        if (chargeAmount is decimal charge)
            WriteSsCurrency(ws.Cell(rowNum, col++), charge, bg, fontColor, bold);
        WriteSsCurrency(ws.Cell(rowNum, col++), insPayments, bg, fontColor, bold);
        WriteSsCurrency(ws.Cell(rowNum, col++), insBalance,  bg, fontColor, bold);
        WriteSsCurrency(ws.Cell(rowNum, col),   ptBalance,   bg, fontColor, bold);
    }

    private static void ApplySsStyle(IXLCell cell, XLColor bg, XLColor fontColor, bool bold, int indent)
    {
        cell.Style.Fill.BackgroundColor = bg;
        cell.Style.Font.FontColor = fontColor;
        cell.Style.Font.Bold = bold;
        if (indent > 0) cell.Style.Alignment.Indent = indent;
        cell.Style.Border.BottomBorder = XLBorderStyleValues.Hair;
        cell.Style.Border.BottomBorderColor = ExcelTheme.BorderColor;
    }

    /// <summary>
    /// Writes a currency cell using Excel accounting format: left-aligned $, right-aligned amount,
    /// "$ -" for zero � exactly matching the screenshot layout.
    /// </summary>
    private static void WriteSsCurrency(IXLCell cell, decimal value, XLColor bg, XLColor fontColor, bool bold)
    {
        cell.Value = value;
        cell.Style.NumberFormat.Format = ExcelTheme.AccountingNumberFormat2;
        cell.Style.Fill.BackgroundColor = bg;
        cell.Style.Font.FontColor = fontColor;
        cell.Style.Font.Bold = bold;
        cell.Style.Border.BottomBorder = XLBorderStyleValues.Hair;
        cell.Style.Border.BottomBorderColor = ExcelTheme.BorderColor;
    }

    private static void WriteGrandTotalCell(IXLWorksheet ws, int row, int col, object value, XLColor bg, bool isCurrency = false)
    {
        var cell = ws.Cell(row, col);
        if (value is int i) cell.Value = i;
        else if (value is decimal d) { cell.Value = d; if (isCurrency) cell.Style.NumberFormat.Format = ExcelTheme.AccountingNumberFormat2; }
        cell.Style.Fill.BackgroundColor = bg;
        cell.Style.Font.Bold = true;
        cell.Style.Font.FontColor = XLColor.White;
        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;
    }


    /// <summary>
    /// "Genetics vs ID Avg" (Rising Tides): two Panelname pivots side by side,
    /// Payment Status = Fully Paid and Payment Status &lt;&gt; No Response.
    /// </summary>
    private static void BuildGeneticsVsIdAvgSheet(XLWorkbook wb, GeneticsVsIdAvgResult result, string labName)
    {
        if (!result.HasData) return;

        var ws = wb.AddWorksheet("Genetics vs ID Avg");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        var showPct = result.FullyPaid.HasPaymentPct || result.ExcludingNoResponse.HasPaymentPct;
        string[] headers = ["Panel Group (IDs)", "# VisitNum", "Carrier Payment",
            showPct ? "Average of PaymentPercent" : "Average of CarrierPayment"];
        const int blockGap = 1;
        int rightStart = headers.Length + blockGap + 1;
        int colCount = rightStart + headers.Length - 1;

        ExcelTheme.Collection.WriteTitleBar(ws, 1, colCount, $"Genetics vs ID Avg \u2014 {labName}");

        const int filterRow = 3;
        const int headerRow = 5;
        WriteBlock(1, "Fully Paid", result.FullyPaid);
        WriteBlock(rightStart, "(Multiple Items) \u2014 excl. No Response", result.ExcludingNoResponse);

        AutoFitColumns(ws);
        ws.Column(headers.Length + 1).Width = 3;
        ws.SheetView.FreezeRows(headerRow);

        void WriteBlock(int startCol, string filterValue, GeneticsVsIdAvgBlock block)
        {
            var label = ws.Cell(filterRow, startCol);
            label.Value = "Payment Status";
            label.Style.Font.Bold = true;
            ws.Cell(filterRow, startCol + 1).Value = filterValue;

            ExcelTheme.WriteHeaderRow(ws, headerRow, startCol, headers, ColHeader);

            int row = headerRow + 1;
            foreach (var r in block.Rows)
            {
                var bg = XLColor.White;
                WriteCell(ws, row, startCol,     r.PanelName, bg, isText: true);
                WriteCell(ws, row, startCol + 1, r.ClaimCount, bg);
                WriteCell(ws, row, startCol + 2, r.CarrierPayment, bg, isCurrency: true, wholeDollars: true);
                if (showPct)
                    WriteCell(ws, row, startCol + 3, Math.Round(r.AvgPaymentPct ?? 0m, 2), bg, isPct: true);
                else
                    WriteCell(ws, row, startCol + 3, r.AveragePayment, bg, isCurrency: true, wholeDollars: true);
                row++;
            }

            WriteCell(ws, row, startCol,     "Grand Total", ColTotal, isText: true, bold: true);
            WriteCell(ws, row, startCol + 1, block.TotalClaims, ColTotal, bold: true);
            WriteCell(ws, row, startCol + 2, block.TotalPayment, ColTotal, isCurrency: true, bold: true, wholeDollars: true);
            if (showPct)
                WriteCell(ws, row, startCol + 3, Math.Round(block.TotalAvgPaymentPct, 2), ColTotal, isPct: true, bold: true);
            else
                WriteCell(ws, row, startCol + 3, block.TotalAverage, ColTotal, isCurrency: true, bold: true, wholeDollars: true);
        }
    }

    private static void BuildRepVsPaymentSheet(XLWorkbook wb, RepPaymentResult result, string labName)
    {
        if (TryBuildRepVsPaymentPivot(wb, result, labName)) return;
        if (result.Rows.Count == 0) return;

        // CheckDate year/month across columns (matches Insurance Vs Payments layout).
        BuildRepVsPaymentFlatSheet(wb, result.Rows, labName);
    }

    /// <summary>Sales Rep × CheckDate year/month grid (no PivotTable) — columns = CheckDate periods.</summary>
    private static void BuildRepVsPaymentFlatSheet(
        XLWorkbook wb, List<RepPaymentFlatRow> rows, string labName)
    {
        var periods = rows
            .Where(r => r.Year > 1900 && r.Month is >= 1 and <= 12)
            .Select(r => (Year: r.Year, Month: r.Month))
            .Distinct()
            .OrderBy(p => p.Year).ThenBy(p => p.Month)
            .ToList();

        if (periods.Count == 0)
        {
            var wsFlat = wb.AddWorksheet("Rep Vs Payment");
            wsFlat.TabColor = ExcelTheme.Collection.TabYellow;
            ExcelTheme.ApplyDefaults(wsFlat);
            string[] headers = ["Sales Rep", "No. of Claims", "Insurance Payments"];
            int row0 = 1;
            ExcelTheme.Collection.WriteTitleBar(wsFlat, row0, headers.Length, $"Rep Vs Payment — {labName}");
            row0++;
            ExcelTheme.WriteHeaderRow(wsFlat, row0, 1, headers, ExcelTheme.Collection.HeaderBg);
            row0++;
            foreach (var g in rows.GroupBy(r => r.SalesRepName, StringComparer.OrdinalIgnoreCase)
                         .OrderByDescending(g => g.Sum(x => x.InsurancePayments)))
            {
                WriteCell(wsFlat, row0, 1, g.Key, XLColor.White, isText: true);
                WriteCell(wsFlat, row0, 2, g.Sum(x => x.NoOfClaims), XLColor.White);
                WriteCell(wsFlat, row0, 3, g.Sum(x => x.InsurancePayments), XLColor.White, isCurrency: true);
                row0++;
            }
            AutoFitColumns(wsFlat);
            return;
        }

        var years = periods.Select(p => p.Year).Distinct().OrderBy(y => y).ToList();
        var pivotRows = rows
            .Where(r => r.Year > 1900 && r.Month is >= 1 and <= 12)
            .GroupBy(r => r.SalesRepName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                SalesRepName = g.Key,
                Cells = g.GroupBy(r => (Year: r.Year, Month: r.Month))
                    .ToDictionary(
                        cg => cg.Key,
                        cg => (Count: cg.Sum(x => x.NoOfClaims), Payment: cg.Sum(x => x.InsurancePayments))),
                TotalClaims = g.Sum(x => x.NoOfClaims),
                TotalPay = g.Sum(x => x.InsurancePayments),
            })
            .OrderByDescending(r => r.TotalPay)
            .ToList();

        const int metrics = 2;
        int colCount = 1 + periods.Count * metrics + years.Count * metrics + metrics;

        var ws = wb.AddWorksheet("Rep Vs Payment");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"Rep Vs Payment — {labName}");
        row++;

        int hRow1 = row;
        WriteMergedHeader(ws, hRow1, hRow1 + 1, 1, 1, "Sales Rep", ExcelTheme.Collection.HeaderBg);
        int hCol = 2;
        foreach (var year in years)
        {
            var mons = periods.Where(p => p.Year == year).ToList();
            int span = mons.Count * metrics + metrics;
            WriteMergedHeader(ws, hRow1, hRow1, hCol, hCol + span - 1, year.ToString(), ExcelTheme.Collection.HeaderBg);
            hCol += span;
        }
        WriteMergedHeader(ws, hRow1, hRow1, hCol, hCol + metrics - 1, "Grand Total", ExcelTheme.Collection.HeaderBg);

        int hRow2 = hRow1 + 1;
        hCol = 2;
        foreach (var year in years)
        {
            foreach (var p in periods.Where(x => x.Year == year))
            {
                var mk = new DateTime(p.Year, p.Month, 1).ToString("MMM");
                WriteMergedHeader(ws, hRow2, hRow2, hCol, hCol + 1, mk, ExcelTheme.Collection.HeaderBg);
                hCol += 2;
            }
            WriteMergedHeader(ws, hRow2, hRow2, hCol, hCol + 1, $"Year {year}", ExcelTheme.Collection.HeaderBg);
            hCol += 2;
        }
        WriteMergedHeader(ws, hRow2, hRow2, hCol, hCol + 1, "", ExcelTheme.Collection.HeaderBg);

        int hRow3 = hRow2 + 1;
        hCol = 2;
        void WriteMetricPair()
        {
            WriteHeaderCell(ws, hRow3, hCol++, "No. of Claims", ExcelTheme.Collection.HeaderBg);
            WriteHeaderCell(ws, hRow3, hCol++, "Insurance Payments", ExcelTheme.Collection.HeaderBg);
        }
        foreach (var year in years)
        {
            foreach (var _ in periods.Where(x => x.Year == year))
                WriteMetricPair();
            WriteMetricPair();
        }
        WriteMetricPair();

        ws.Range(hRow1, 1, hRow3, 1).Merge();
        ws.Cell(hRow1, 1).Value = "Sales Rep";
        ws.Cell(hRow1, 1).Style.Fill.BackgroundColor = ExcelTheme.Collection.HeaderBg;
        ws.Cell(hRow1, 1).Style.Font.Bold = true;
        ws.Cell(hRow1, 1).Style.Font.FontColor = XLColor.White;

        row = hRow3 + 1;
        foreach (var pr in pivotRows)
        {
            var bg = XLColor.White;
            int col = 1;
            WriteCell(ws, row, col++, pr.SalesRepName, bg, isText: true);
            foreach (var year in years)
            {
                int yClaims = 0;
                decimal yPay = 0m;
                foreach (var p in periods.Where(x => x.Year == year))
                {
                    pr.Cells.TryGetValue((p.Year, p.Month), out var cell);
                    WriteCell(ws, row, col++, cell.Count, bg);
                    WriteCell(ws, row, col++, cell.Payment, bg, isCurrency: true);
                    yClaims += cell.Count;
                    yPay += cell.Payment;
                }
                WriteCell(ws, row, col++, yClaims, bg);
                WriteCell(ws, row, col++, yPay, bg, isCurrency: true);
            }
            WriteCell(ws, row, col++, pr.TotalClaims, bg);
            WriteCell(ws, row, col, pr.TotalPay, bg, isCurrency: true);
            row++;
        }

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(hRow3);
        ws.SheetView.FreezeColumns(1);
    }

    // ?? Provider Summary ??????????????????????????????????????????????

    private static void BuildProviderSummarySheet(XLWorkbook wb, ProviderSummaryResult result, string labName)
    {
        if (!result.HasData) return;
        if (TryBuildProviderSummaryPivot(wb, result, labName)) return;

        var ws = wb.AddWorksheet("Provider Summary");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        var psCharge = result.HasChargeAmount;
        string[] headers = psCharge
            ? ["#", "Referring Provider", "No. of Claims", "Sum of ChargeAmount", "Insurance Payments",
               "Insurance Balance", "Patient Balance", "Claim Share %"]
            : ["#", "Referring Provider", "No. of Claims", "Insurance Payments",
               "Insurance Balance", "Patient Balance", "Claim Share %"];
        int colCount = headers.Length;

        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, $"Provider Summary \u2014 {labName}");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;
        int freezeRow = row;

        for (int i = 0; i < result.Rows.Count; i++)
        {
            var r = result.Rows[i];
            var bg = XLColor.White;
            var sharePct = result.GrandNoClaims > 0
                ? Math.Round((decimal)r.NoOfClaims / result.GrandNoClaims * 100m, 2)
                : 0m;

            int c = 1;
            WriteCell(ws, row, c++, r.Rank,              bg);
            WriteCell(ws, row, c++, r.ReferringProvider, bg, isText: true);
            WriteCell(ws, row, c++, r.NoOfClaims,        bg);
            if (psCharge)
                WriteCell(ws, row, c++, r.ChargeAmount,  bg, isCurrency: true);
            WriteCell(ws, row, c++, r.InsurancePayments, bg, isCurrency: true);
            WriteCell(ws, row, c++, r.InsuranceBalance,  bg, isCurrency: true);
            WriteCell(ws, row, c++, r.PatientBalance,    bg, isCurrency: true);
            WriteCell(ws, row, c,   sharePct,            bg, isPct: true);
            row++;
        }

        // Grand Total row
        var grandBg = ColTotal;
        var grandLbl = ws.Cell(row, 1);
        grandLbl.Value = "Grand Total";
        grandLbl.Style.Fill.BackgroundColor = grandBg;
        grandLbl.Style.Font.Bold = true;
        grandLbl.Style.Font.FontColor = XLColor.White;
        ws.Cell(row, 2).Style.Fill.BackgroundColor = grandBg;

        int gc = 3;
        WriteGrandTotalCell(ws, row, gc++, result.GrandNoClaims,          grandBg);
        if (psCharge)
            WriteGrandTotalCell(ws, row, gc++, result.GrandChargeAmount,  grandBg, isCurrency: true);
        WriteGrandTotalCell(ws, row, gc++, result.GrandInsurancePayments, grandBg, isCurrency: true);
        WriteGrandTotalCell(ws, row, gc++, result.GrandInsuranceBalance,  grandBg, isCurrency: true);
        WriteGrandTotalCell(ws, row, gc++, result.GrandPatientBalance,    grandBg, isCurrency: true);
        var shareCell = ws.Cell(row, gc);
        shareCell.Value = 100m;
        shareCell.Style.NumberFormat.Format = "#,##0.00\"%\"";
        shareCell.Style.Fill.BackgroundColor = grandBg;
        shareCell.Style.Font.Bold = true;
        shareCell.Style.Font.FontColor = XLColor.White;
        shareCell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(freezeRow - 1);
    }

    /// <summary>Women's Health Panel breakdown (NorthWest): ClaimStatus rows, sorted by claim count.</summary>
    private static void BuildWomensHealthBreakdownSheet(XLWorkbook wb, WomensHealthBreakdownResult result)
    {
        if (!result.HasData) return;

        var ws = wb.AddWorksheet("Women's Health Panel");
        ws.TabColor = ExcelTheme.Collection.TabYellow;
        ExcelTheme.ApplyDefaults(ws);

        string[] headers = ["Claim Status", "Claim Count", "Sum of ChargeAmount", "Sum of InsurancePayment", "Sum of InsuranceBalance"];
        int row = 1;
        ExcelTheme.Collection.WriteTitleBar(ws, row, headers.Length, "Women's Health Panel Breakdown \u2014 PanelType = Women's Health");
        row++;
        ExcelTheme.WriteHeaderRow(ws, row, 1, headers, ColHeader);
        row++;
        int freezeRow = row;

        foreach (var r in result.Rows)
        {
            var bg = XLColor.White;
            WriteCell(ws, row, 1, r.ClaimStatus,      bg, isText: true);
            WriteCell(ws, row, 2, r.NoOfClaims,       bg);
            WriteCell(ws, row, 3, r.ChargeAmount,     bg, isCurrency: true);
            WriteCell(ws, row, 4, r.InsurancePayment, bg, isCurrency: true);
            WriteCell(ws, row, 5, r.InsuranceBalance, bg, isCurrency: true);
            row++;
        }

        var grandBg = ColTotal;
        var grandLbl = ws.Cell(row, 1);
        grandLbl.Value = "Grand Total";
        grandLbl.Style.Fill.BackgroundColor = grandBg;
        grandLbl.Style.Font.Bold = true;
        grandLbl.Style.Font.FontColor = XLColor.White;
        WriteGrandTotalCell(ws, row, 2, result.Rows.Sum(r => r.NoOfClaims),       grandBg);
        WriteGrandTotalCell(ws, row, 3, result.Rows.Sum(r => r.ChargeAmount),     grandBg, isCurrency: true);
        WriteGrandTotalCell(ws, row, 4, result.Rows.Sum(r => r.InsurancePayment), grandBg, isCurrency: true);
        WriteGrandTotalCell(ws, row, 5, result.Rows.Sum(r => r.InsuranceBalance), grandBg, isCurrency: true);

        AutoFitColumns(ws);
        ws.SheetView.FreezeRows(freezeRow - 1);
    }

    // ?? Raw Data Sheets ??????????????????????????????????????????????

    /// <summary>Row threshold above which data is split into multiple sheets.</summary>
    private const int SplitThreshold = 400_000;


    /// <summary>Maximum rows per raw data sheet to prevent out-of-memory on very large tables.</summary>
    private const int MaxRawDataRows = 500_000;

    /// <summary>
    /// Builds raw data sheets. When row count exceeds <see cref="SplitThreshold"/>,
    /// data is split into separate sheets by FirstBillDate year and month
    /// (e.g. ClaimLevelData_2025_Jan, ClaimLevelData_2025_Feb).
    /// Each sheet writes and formats data in <see cref="FormatChunkSize"/> batches to avoid OOM.
    /// </summary>
    private static void BuildSplitRawDataSheets(
        XLWorkbook wb, string baseSheetName, List<Dictionary<string, object?>> rows,
        string labName, XLColor tabColor)
    {
        if (rows.Count <= SplitThreshold)
        {
            BuildRawDataSheet(wb, baseSheetName, rows, labName, tabColor);
            return;
        }

        // Group rows by year and month from FirstBillDate
        var grouped = rows
            .GroupBy(r => (Year: GetFirstBillDateYear(r), Month: GetFirstBillDateMonth(r)))
            .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Month)
            .ToList();

        foreach (var group in grouped)
        {
            var monthRows = group.ToList();
            int year = group.Key.Year;
            int month = group.Key.Month;
            string yearLabel = year > 0 ? year.ToString() : "Unknown";
            string monthLabel = year > 0
                ? new DateTime(year, month, 1).ToString("MMM")
                : "Unknown";
            string sheetName = TruncateSheetName($"{baseSheetName}_{yearLabel}_{monthLabel}");
            BuildRawDataSheet(wb, sheetName, monthRows, labName, tabColor);
        }
    }

    private static int GetFirstBillDateYear(Dictionary<string, object?> row)
    {
        if (row.TryGetValue("FirstBillDate", out var val))
        {
            if (val is DateTime dt) return dt.Year;
            if (val is string s && DateTime.TryParse(s, out var parsed)) return parsed.Year;
        }
        return 0;
    }

    private static int GetFirstBillDateMonth(Dictionary<string, object?> row)
    {
        if (row.TryGetValue("FirstBillDate", out var val))
        {
            if (val is DateTime dt) return dt.Month;
            if (val is string s && DateTime.TryParse(s, out var parsed)) return parsed.Month;
        }
        return 1;
    }

    /// <summary>Excel sheet names are limited to 31 characters.</summary>
    private static string TruncateSheetName(string name) =>
        name.Length <= 31 ? name : name[..31];

    private static void BuildRawDataSheet(
        XLWorkbook wb, string sheetName, List<Dictionary<string, object?>> rows,
        string labName, XLColor tabColor)
    {
        var ws = wb.AddWorksheet(sheetName);
        ws.TabColor = tabColor;
        ExcelTheme.ApplyDefaults(ws);

        if (rows.Count == 0)
        {
            ws.Cell(1, 1).Value = "No data available.";
            ws.Cell(1, 1).Style.Font.Italic = true;
            return;
        }

        var columns = rows[0].Keys.ToArray();
        int colCount = columns.Length;
        bool truncated = rows.Count > MaxRawDataRows;
        int rowsToWrite = Math.Min(rows.Count, MaxRawDataRows);

        // Title bar
        int row = 1;
        var titleText = truncated
            ? $"{sheetName} \u2014 {labName} (showing {rowsToWrite:N0} of {rows.Count:N0} rows)"
            : $"{sheetName} \u2014 {labName} ({rows.Count:N0} rows)";
        ExcelTheme.Collection.WriteTitleBar(ws, row, colCount, titleText);
        row++;

        // Header row
        ExcelTheme.WriteHeaderRow(ws, row, 1, columns, ColHeader);
        row++;

        // Write data rows � values only, no formatting for raw data sheets
        for (int r = 0; r < rowsToWrite; r++)
        {
            var dataRow = rows[r];
            for (int c = 0; c < columns.Length; c++)
            {
                var val = dataRow[columns[c]];
                if (val is not null)
                    SetRawCellValue(ws.Cell(row, c + 1), val);
            }
            row++;
        }



        // Truncation warning
        if (truncated)
        {
            var warnCell = ws.Cell(row, 1);
            warnCell.Value = $"? Export truncated at {MaxRawDataRows:N0} rows. Total rows in database: {rows.Count:N0}. Apply filters to reduce the dataset.";
            warnCell.Style.Font.Bold = true;
            warnCell.Style.Font.FontColor = XLColor.FromHtml("#9C0006");
            warnCell.Style.Fill.BackgroundColor = XLColor.FromHtml("#FFC7CE");
            ws.Range(row, 1, row, colCount).Merge();
        }

        // Set fixed column widths instead of AutoFitColumns (avoids scanning all rows).
        // Materialize first: setting Width registers a column definition in the
        // worksheet's internal collection, which would invalidate a live
        // ColumnsUsed() enumerator ("Collection was modified…").
        foreach (var col in ws.ColumnsUsed().ToList())
            col.Width = 18;

        ws.SheetView.FreezeRows(2);
    }

    // ?? Helpers ??????????????????????????????????????????????????????

    private static void WriteCell(IXLWorksheet ws, int row, int col, object? value, XLColor bg,
        bool isText = false, bool isCurrency = false, bool isPct = false, bool bold = false,
        bool wholeDollars = false)
    {
        var cell = ws.Cell(row, col);

        switch (value)
        {
            case string s:
                cell.Value = ExcelTheme.SanitizeText(s);
                break;
            case decimal d:
                cell.Value = d;
                if (isCurrency)
                    cell.Style.NumberFormat.Format = wholeDollars
                        ? ExcelTheme.Collection.AccountingNumberFormat
                        : ExcelTheme.AccountingNumberFormat2;
                else if (isPct) cell.Style.NumberFormat.Format = "#,##0.00\"%\"";
                break;
            case int i:
                cell.Value = i;
                cell.Style.NumberFormat.Format = ExcelTheme.Collection.CountNumberFormat;
                break;
            case null:
                break;
            default:
                cell.Value = ExcelTheme.SanitizeText(value.ToString());
                break;
        }

        ExcelTheme.StyleDataCell(cell, bg);
        cell.Style.Font.FontColor = ExcelTheme.Collection.ContrastOn(bg);
        if (bold) cell.Style.Font.Bold = true;
    }

    private static void SetRawCellValue(IXLCell cell, object? val)
    {
        if (val is null) return;

        switch (val)
        {
            case decimal d:
                cell.Value = d;
                cell.Style.NumberFormat.Format = "#,##0.00";
                break;
            case double dbl:
                if (double.IsNaN(dbl) || double.IsInfinity(dbl)) break;
                cell.Value = dbl;
                cell.Style.NumberFormat.Format = "#,##0.00";
                break;
            case int i:
                cell.Value = i;
                break;
            case long l:
                cell.Value = l;
                break;
            case DateTime dt:
                if (dt.Year < 1900 || dt.Year > 9999)
                    cell.Value = dt.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
                else
                {
                    cell.Value = dt;
                    cell.Style.NumberFormat.Format = "yyyy-MM-dd";
                }
                break;
            default:
                cell.Value = ExcelTheme.SanitizeText(val.ToString());
                break;
        }
    }

    private static void WriteMergedHeader(IXLWorksheet ws, int row1, int row2, int col1, int col2,
        string text, XLColor bg)
    {
        var range = ws.Range(row1, col1, row2, col2);
        range.Merge();
        var cell = ws.Cell(row1, col1);
        cell.Value = text;
        cell.Style.Font.Bold = true;
        cell.Style.Font.FontSize = ExcelTheme.FontSizeHeader;
        cell.Style.Font.FontColor = ExcelTheme.Collection.ContrastOn(bg);
        cell.Style.Fill.BackgroundColor = bg;
        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        cell.Style.Alignment.WrapText = true;
        range.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        range.Style.Border.OutsideBorderColor = ExcelTheme.BorderColor;
    }

    private static void WriteHeaderCell(IXLWorksheet ws, int row, int col, string text, XLColor bg)
    {
        var cell = ws.Cell(row, col);
        cell.Value = text;
        cell.Style.Font.Bold = true;
        cell.Style.Font.FontSize = ExcelTheme.FontSizeHeader;
        cell.Style.Font.FontColor = ExcelTheme.Collection.ContrastOn(bg);
        cell.Style.Fill.BackgroundColor = bg;
        cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        cell.Style.Alignment.WrapText = true;
        cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        cell.Style.Border.OutsideBorderColor = ExcelTheme.BorderColor;
    }

    private static void AutoFitColumns(IXLWorksheet ws)
    {
        // Materialize first: AdjustToContents/Width mutate the worksheet's internal
        // column collection, which would invalidate a live ColumnsUsed() enumerator
        // ("Collection was modified…").
        foreach (var col in ws.ColumnsUsed().ToList())
        {
            col.AdjustToContents();
            if (col.Width > 35) col.Width = 35;
        }
    }

    private static void WriteFilterFooter(
        IXLWorksheet ws, int startRow, int colCount,
        IReadOnlyList<(string Label, string? Value)> filters)
    {
        var range = ws.Range(startRow, 1, startRow, colCount);
        range.Merge();
        var cell = ws.Cell(startRow, 1);
        cell.Value = "Active Filters";
        cell.Style.Font.Bold = true;
        cell.Style.Font.FontSize = 11;
        cell.Style.Font.FontColor = XLColor.White;
        cell.Style.Fill.BackgroundColor = ColHeader;

        int row = startRow + 1;
        foreach (var (label, value) in filters)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            ws.Cell(row, 1).Value = label;
            ws.Cell(row, 1).Style.Font.Bold = true;
            ws.Cell(row, 2).Value = value;
            row++;
        }
    }
}
