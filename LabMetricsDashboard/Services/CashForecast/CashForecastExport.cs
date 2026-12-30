using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using LRN.CashForecast;
using LRN.CashForecast.Views;

namespace LabMetricsDashboard.Services.CashForecast;

/// <summary>What one Cash Forecast workbook holds (plan Part 12). <see cref="ClaimDetail"/> is null when the user may not export claims.</summary>
public sealed record CashForecastWorkbookData(
    ForecastView Forecast,
    int ConfigVersion,
    bool Preview,
    DateTime DataReadAtUtc,
    DateTime GeneratedAtUtc,
    IReadOnlyCollection<string> WhatIfs,
    BacktestView? Backtest,
    string? BacktestError,
    PerformanceView? Performance,
    PerformanceQuery? PerformanceQuery,
    IReadOnlyList<ClaimForecast>? ClaimDetail);

/// <summary>
/// The Cash Forecast downloads: the reference's weekly, claim-detail and performance CSVs (same columns and
/// rounding as cashforecast-ui.js) and the Excel workbook. Kept free of MVC so LRN.SnapshotGenerator's weekly job
/// (Part 13) builds the same workbook, through <see cref="CashForecastWorkbookBuilder"/>.
/// </summary>
public static class CashForecastExport
{
    public const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string CsvContentType = "text/csv";

    private const string Money = ExcelTheme.AccountingNumberFormat2;
    private const string Count = "#,##0";
    private const string Pct = "0.0%";
    private const string Ratio = "0.00";
    private const string Date = "mm/dd/yyyy";
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    /// <summary>Rows written to the Performance sheet at most (the page shows 300).</summary>
    public const int PerformanceSheetRows = 20000;

    public static readonly IReadOnlyDictionary<string, string> DimensionLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["sales_rep"] = "Sales rep", ["clinic"] = "Clinic", ["referring_provider"] = "Referring provider", ["payer"] = "Payer",
        ["panel"] = "Panel", ["test_category"] = "Test category", ["cpt"] = "CPT",
    };

    public static string Label(string dim) => DimensionLabels.TryGetValue(dim, out var l) ? l : dim;

    /// <summary>File names, as the reference: cash_forecast_weekly_{asOf}.csv and so on, with the lab in front.</summary>
    public static string FileName(string lab, string kind, DateOnly asOf, string ext) =>
        $"{SafeName(lab)}_{kind}_{asOf:yyyy-MM-dd}.{ext}";

    private static string SafeName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var t = new string(s.Select(c => bad.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray());
        return t.Length == 0 ? "lab" : t;
    }

    // ------------------------------------------------------------------ CSV

    /// <summary>Reference dl-weekly: every weekly field, money to 2 decimals.</summary>
    public static byte[] WeeklyCsv(ForecastRun run)
    {
        var sb = new StringBuilder("week,week_ending,open_claims,denials_working,paid_not_posted,recent_not_billed,new_billings,total\n");
        foreach (var w in run.Weekly)
            Line(sb, w.Week.ToString(CultureInfo.InvariantCulture), Iso(w.WeekEnding), F2(w.OpenClaims), F2(w.DenialsWorking),
                F2(w.PaidNotPosted), F2(w.RecentNotBilled), F2(w.NewBillings), F2(w.Total));
        return Utf8(sb);
    }

    /// <summary>
    /// Reference dl-detail: one row per open billed claim. week_1..N and total are the claim's own forecast before
    /// the denials-being-worked and paid-not-posted shares, as in the reference.
    /// </summary>
    public static byte[] ClaimDetailCsv(ForecastRun run)
    {
        int nw = run.Params.HorizonWeeks;
        var sb = new StringBuilder("claim_id,payer,payer_group,test_category,dos,age_days,work_status,expected_amount,yield,expected_if_paid,forecast_class,chance_paid");
        for (int i = 1; i <= nw; i++) sb.Append(",week_").Append(i);
        sb.Append(",total\n");
        var cells = new List<string>(13 + nw);
        foreach (var d in run.Detail)
        {
            cells.Clear();
            cells.AddRange([Text(d.ClaimId), Text(d.Payer), Text(d.Group), Text(d.TestCategory), Iso(d.Dos),
                d.AgeDays.ToString(CultureInfo.InvariantCulture), Text(d.WorkStatus), F2(d.ExpectedAmount), F4(d.Yield),
                F2(d.ExpectedIfPaid), Text(d.ForecastClass), F4(d.ChancePaid)]);
            for (int i = 0; i < nw; i++) cells.Add(F2(i < d.Weekly.Count ? d.Weekly[i] : 0));
            cells.Add(F2(d.Weekly.Sum()));
            Line(sb, cells);
        }
        return Utf8(sb);
    }

    private static readonly string[] PerformanceFields =
    [
        "units", "expected", "collected", "matured_units", "matured_expected", "matured_collected", "paid_pct_of_expected",
        "benchmark_pct", "index", "rating", "paid_units_pct", "yield_when_paid", "median_days_to_pay", "closed_unpaid_pct",
        "open_collectible", "open_not_collectible", "forecast_open_claims", "forecast_unbilled", "forecast_13w", "forecast_share",
    ];

    /// <summary>Reference pdl: the filtered rows of the view; numbers under 10 to 4 decimals, others to 2.</summary>
    public static byte[] PerformanceCsv(PerformanceView view)
    {
        var sb = new StringBuilder();
        var head = new List<string> { Text(Label(view.Dimension)) };
        if (view.By is not null) head.Add(Text(Label(view.By)));
        head.AddRange(PerformanceFields);
        Line(sb, head);
        foreach (var r in view.Rows)
        {
            var cells = new List<string> { Text(r.Value) };
            if (view.By is not null) cells.Add(Text(r.ByValue));
            cells.AddRange([Num(r.Units), Num(r.Expected), Num(r.Collected), Num(r.MaturedUnits), Num(r.MaturedExpected),
                Num(r.MaturedCollected), Num(r.PaidPctOfExpected), Num(r.BenchmarkPct), Num(r.Index), Text(r.Rating),
                Num(r.PaidUnitsPct), Num(r.YieldWhenPaid), Num(r.MedianDaysToPay), Num(r.ClosedUnpaidPct), Num(r.OpenCollectible),
                Num(r.OpenNotCollectible), Num(r.ForecastOpenClaims), Num(r.ForecastUnbilled), Num(r.Forecast13w), Num(r.ForecastShare)]);
            Line(sb, cells);
        }
        return Utf8(sb);
    }

    private static string F2(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
    private static string F4(double v) => v.ToString("0.0000", CultureInfo.InvariantCulture);
    private static string Num(double? v) => v is not { } x || double.IsNaN(x) ? "" : Math.Abs(x) < 10 ? F4(x) : F2(x);
    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>
    /// A text cell. Values a spreadsheet would run as a formula (=, +, -, @, tab, CR) get a leading apostrophe;
    /// payer and clinic names come from lab data.
    /// </summary>
    internal static string Text(string? v)
    {
        v ??= "";
        if (v.Length > 0 && "=+-@\t\r".Contains(v[0])) v = "'" + v;
        return v;
    }

    private static void Line(StringBuilder sb, params string[] cells) => Line(sb, (IEnumerable<string>)cells);

    private static void Line(StringBuilder sb, IEnumerable<string> cells)
    {
        bool first = true;
        foreach (var c in cells)
        {
            if (!first) sb.Append(',');
            first = false;
            if (c.AsSpan().IndexOfAny("\",\n\r") >= 0) sb.Append('"').Append(c.Replace("\"", "\"\"")).Append('"');
            else sb.Append(c);
        }
        sb.Append('\n');
    }

    /// <summary>UTF-8 with a BOM, so Excel opens payer names with accents correctly.</summary>
    private static byte[] Utf8(StringBuilder sb) => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];

    // ------------------------------------------------------------------ Excel

    public static byte[] Workbook(CashForecastWorkbookData data)
    {
        using var wb = new XLWorkbook();
        var v = data.Forecast;
        SummarySheet(wb, data);
        WeeklySheet(wb, v);
        PayerGroupSheet(wb, v);
        ClassesSheet(wb, v);
        NonPayingSheet(wb, v);
        PatternsSheet(wb, v);
        BacktestSheet(wb, data);
        if (data.Performance is not null) PerformanceSheet(wb, data.Performance, data.PerformanceQuery);
        if (data.ClaimDetail is not null) ClaimDetailSheet(wb, v, data.ClaimDetail);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    private static IXLWorksheet NewSheet(XLWorkbook wb, string name, XLColor tab, int cols, string title, string? subtitle)
    {
        var ws = wb.Worksheets.Add(name);
        ExcelTheme.ApplyDefaults(ws);
        ws.SetTabColor(tab);
        ExcelTheme.WriteTitleBar(ws, 1, cols, ExcelTheme.SanitizeText(title));
        ws.Row(1).Height = 22;
        if (subtitle is not null)
        {
            var c = ws.Cell(2, 1);
            c.Value = ExcelTheme.SanitizeText(subtitle);
            c.Style.Font.Italic = true;
            c.Style.Font.FontColor = XLColor.FromHtml("#595959");
        }
        return ws;
    }

    /// <summary>One table: headers at <paramref name="row"/>, banded rows, optional total row. Returns the next free row.</summary>
    private static int Table<T>(IXLWorksheet ws, int row, IReadOnlyList<Col<T>> cols, IEnumerable<T> items,
        IReadOnlyList<object?[]>? extraRows = null, object?[]? total = null, bool band = true)
    {
        ExcelTheme.WriteHeaderRow(ws, row, 1, cols.Select(c => c.Header).ToArray());
        ws.Row(row).Height = 30;
        int r = row + 1, i = 0;
        foreach (var item in items)
        {
            var bg = band ? ExcelTheme.GetRowBg(i) : XLColor.White;
            for (int c = 0; c < cols.Count; c++)
            {
                var cell = ws.Cell(r, c + 1);
                Set(cell, cols[c].Value(item), cols[c].Format);
                ExcelTheme.StyleDataCell(cell, bg);
            }
            r++; i++;
        }
        foreach (var extra in extraRows ?? [])
        {
            for (int c = 0; c < cols.Count; c++)
            {
                var cell = ws.Cell(r, c + 1);
                Set(cell, c < extra.Length ? extra[c] : null, cols[c].Format);
                ExcelTheme.StyleDataCell(cell, ExcelTheme.SubLabelBg);
                cell.Style.Font.Italic = true;
            }
            r++;
        }
        if (total is not null)
        {
            for (int c = 0; c < cols.Count; c++) Set(ws.Cell(r, c + 1), c < total.Length ? total[c] : null, cols[c].Format);
            ExcelTheme.StyleTotalRow(ws, r, 1, cols.Count);
            r++;
        }
        return r;
    }

    private sealed record Col<T>(string Header, Func<T, object?> Value, string? Format = null);

    private static void Set(IXLCell cell, object? value, string? format)
    {
        switch (value)
        {
            case null: break;
            case string s: cell.Value = ExcelTheme.SanitizeText(s); break;
            case DateOnly d: cell.Value = d.ToDateTime(TimeOnly.MinValue); cell.Style.NumberFormat.Format = format ?? Date; return;
            case DateTime t: cell.Value = t; cell.Style.NumberFormat.Format = format ?? "mm/dd/yyyy hh:mm"; return;
            case int n: cell.Value = n; break;
            case double x when double.IsNaN(x) || double.IsInfinity(x): break;
            case double x: cell.Value = x; break;
            case bool b: cell.Value = b ? "Yes" : "No"; break;
            default: cell.Value = Convert.ToString(value, CultureInfo.InvariantCulture); break;
        }
        if (format is not null && value is int or double) cell.Style.NumberFormat.Format = format;
    }

    private static int Section(IXLWorksheet ws, int row, int cols, string title)
    {
        ExcelTheme.WriteSectionTitle(ws, row, 1, cols, title);
        return row + 1;
    }

    /// <summary>Label / value rows. Returns the next free row.</summary>
    private static int Pairs(IXLWorksheet ws, int row, IEnumerable<(string Label, object? Value, string? Format)> pairs)
    {
        foreach (var (label, value, format) in pairs)
        {
            var l = ws.Cell(row, 1);
            l.Value = label;
            l.Style.Font.Bold = true;
            l.Style.Font.FontColor = ExcelTheme.TitleBg;
            Set(ws.Cell(row, 2), value, format);
            ws.Cell(row, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Left;
            row++;
        }
        return row;
    }

    /// <summary>Fits widths on the first rows only, so big sheets stay quick.</summary>
    private static void Fit(IXLWorksheet ws, int cols, int lastRow, double first = 30, double min = 12, double max = 60)
    {
        int end = Math.Min(lastRow, 400);
        for (int c = 1; c <= cols; c++)
        {
            ws.Column(c).AdjustToContents(3, Math.Max(3, end));
            ws.Column(c).Width = Math.Min(max, Math.Max(ws.Column(c).Width, c == 1 ? first : min));
        }
    }

    private static string Mdy(DateOnly d) => d.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);

    private static void SummarySheet(XLWorkbook wb, CashForecastWorkbookData data)
    {
        var v = data.Forecast;
        var c = v.Cards;
        const int cols = 4;
        var ws = NewSheet(wb, "Summary", ExcelTheme.TabGreen, cols, $"Cash Forecast — {v.Lab}",
            $"Insurance cash expected over the {c.Weeks} weeks after {Mdy(v.AsOf)}. Patient, self-pay and client-bill collections are not included.");
        int r = Section(ws, 4, cols, "Run");
        r = Pairs(ws, r,
        [
            ("Lab", v.Lab, null), ("Client", v.Client, null), ("As of", v.AsOf, null),
            ("As of is", v.AsOfIsDefault ? "the lab's default" : "chosen on the page", null),
            ("Latest date in the data", v.LastDataDate, null), ("Data read (UTC)", data.DataReadAtUtc, null),
            ("Mapping version", data.ConfigVersion, null),
            ("Status", data.Preview ? "Preview: the lab is not switched on or its mapping is not marked ready" : "Live", null),
            ("What-ifs applied", data.WhatIfs.Count == 0 ? "None (the lab's saved parameters)" : string.Join(", ", data.WhatIfs), null),
            ("Generated (UTC)", data.GeneratedAtUtc, null),
        ]);

        r = Section(ws, r + 1, cols, "Headline");
        r = Pairs(ws, r,
        [
            ($"Next 4 weeks (weeks ending {Mdy(c.Next4wFrom)}–{Mdy(c.Next4wTo)})", c.Next4w, Money),
            ($"{c.Weeks}-week forecast", c.Total, Money),
            ("Weekly average, forecast", c.WeeklyAverage, Money),
            ("Weekly average, actual (last 13 weeks)", c.ActualWeeklyAverage, Money),
            ("From claims already sent", c.FromBilledClaims, Money),
            ("Share of the forecast from claims already sent", c.FromBilledShare, Pct),
            ("Open claims given no value (expected amount)", c.NoValueExpected, Money),
            ("Open claims given no value (claims)", c.NoValueClaims, Count),
            ("Open insurance claims already sent", c.OpenClaims, Count),
            ("Their expected amount", c.OpenExpected, Money),
            ("History claims", v.ClaimsInHistory, Count),
            ("Overall yield (paid ÷ expected)", v.YieldOverall, Pct),
            ("Paid claims behind the overall yield", v.YieldPaidClaims, Count),
            ("Yield warning", v.YieldTooFewPaid ? "Too few paid claims to trust a yield: do not use this forecast" : "None", null),
            ("Claim age counted from", v.AgingBasis == ForecastParams.AgingBilled ? "Billed date (no billed date: date of service)" : "Date of service", null),
            ("Claims aged from date of service (no billed date)", v.AgedFromDosFallback, Count),
            ("Expected amount", v.ExpectedAmountMethod switch
            {
                LabForecastConfig.ExpectedHistoricalMode => "Most frequent paid amount per CPT (payer, panel), summed per claim",
                LabForecastConfig.ExpectedPayerGroupMode => "Most frequent paid amount per CPT for the payer group, summed per claim",
                LabForecastConfig.ExpectedGroupPanelMode => "Most frequent line payment per forecast payer group, panel and CPT (last months by date of service), summed per claim",
                _ => "Fee schedule × units",
            }, null),
        ]);

        r = Section(ws, r + 1, cols, "Parameters");
        var whatIf = new HashSet<string>(data.WhatIfs, StringComparer.Ordinal);
        r = Table(ws, r,
        [
            new Col<KeyValuePair<string, object?>>("Parameter", p => p.Key),
            new("Value", p => p.Value switch { null => "", DateOnly d => Iso(d), double x => x, int n => n, var o => Convert.ToString(o, CultureInfo.InvariantCulture) }),
            new("What-if", p => whatIf.Contains(p.Key) ? "Yes" : ""),
            new("Meaning", p => ForecastParams.Descriptions.TryGetValue(p.Key, out var d) ? d : ""),
        ], v.Params);

        var issues = v.ClaimIssues.Select(kv => ("Claims", kv.Key, kv.Value))
            .Concat(v.LineIssues.Select(kv => ("CPT lines", kv.Key, kv.Value))).ToList();
        if (issues.Count > 0)
        {
            r = Section(ws, r + 1, cols, "Data checks (rows left out or adjusted)");
            Table(ws, r, [new Col<(string, string, int)>("File", x => x.Item1), new("Check", x => x.Item2), new("Rows", x => x.Item3, Count)], issues);
        }
        ws.Column(1).Width = 46;
        ws.Column(2).Width = 26;
        ws.Column(3).Width = 10;
        ws.Column(4).Width = 90;
        ws.Column(4).Style.Alignment.WrapText = true;
    }

    private static void WeeklySheet(XLWorkbook wb, ForecastView v)
    {
        var wk = v.Weekly;
        const int cols = 9;
        var ws = NewSheet(wb, "Weekly", ExcelTheme.TabGreen, cols, $"Weekly forecast — {v.Lab}, as of {Mdy(v.AsOf)}",
            "Each amount is the cash expected across the week that ends on that date. Denials being worked and paid-not-posted are at their shares; recent and future tests at the test volume.");
        double cum = 0;
        int r = Table(ws, 4,
        [
            new Col<WeeklyForecast>("Week", w => w.Week, Count), new("Week ending", w => w.WeekEnding),
            new("Open claims, in forecast", w => w.OpenClaims, Money), new("Denials being worked", w => w.DenialsWorking, Money),
            new("Paid, not posted", w => w.PaidNotPosted, Money), new("Recent tests not yet billed", w => w.RecentNotBilled, Money),
            new("Future tests", w => w.NewBillings, Money), new("Total", w => w.Total, Money), new("Cumulative", w => cum += w.Total, Money),
        ], wk, total: ["Total", null, wk.Sum(w => w.OpenClaims), wk.Sum(w => w.DenialsWorking), wk.Sum(w => w.PaidNotPosted),
            wk.Sum(w => w.RecentNotBilled), wk.Sum(w => w.NewBillings), v.Cards.Total, null]);
        ws.SheetView.FreezeRows(4);

        var hist = v.ActualLast13Weeks;
        if (hist.Count > 0)
        {
            r = Section(ws, r + 1, 4, $"Actual insurance deposits, last {hist.Count} weeks");
            r = Table(ws, r,
            [
                new Col<ActualWeek>("Week ending", h => h.WeekEnding), new("From claims billed by as-of", h => h.FromClaimsBilledByAsOf, Money),
                new("From later claims", h => h.FromLaterClaims, Money), new("Total", h => h.Total, Money),
            ], hist, total: ["Total", hist.Sum(h => h.FromClaimsBilledByAsOf), hist.Sum(h => h.FromLaterClaims), hist.Sum(h => h.Total)]);
        }
        Fit(ws, cols, r, first: 10, min: 15);
    }

    private static void PayerGroupSheet(XLWorkbook wb, ForecastView v)
    {
        var g = v.ByPayerGroup;
        int nw = v.Weekly.Count;
        const int cols = 7;
        var ws = NewSheet(wb, "By insurer group", ExcelTheme.TabBlue, cols, "Where the forecast cash comes from",
            $"Insurers with {v.Params.GetValueOrDefault("min_claims_own_pattern")}+ history claims are their own group; the rest share \"All other paying payers\". " +
            "Recent tests not yet billed and paid-not-posted are not split by insurer group.");
        double unb = v.Weekly.Sum(w => w.RecentNotBilled), pnp = v.Weekly.Sum(w => w.PaidNotPosted);
        var extra = new List<object?[]>();
        if (unb > 0) extra.Add(["Recent tests not yet billed (all insurers)", null, null, null, null, null, unb]);
        if (pnp > 0) extra.Add(["Paid, not posted (all insurers)", null, null, null, null, null, pnp]);
        int r = Table(ws, 4,
        [
            new Col<PayerGroupForecast>("Insurer group", x => x.Group), new("Open claims in forecast", x => x.OpenClaimsInForecast, Count),
            new("Their expected amount", x => x.TheirExpected, Money), new("From open claims", x => x.FromOpenClaims, Money),
            new("Denials being worked", x => x.DenialsWorking, Money), new("Future tests", x => x.NewBillings, Money),
            new($"{nw}-week total", x => x.Total, Money),
        ], g, extra, ["Total", g.Sum(x => x.OpenClaimsInForecast), g.Sum(x => x.TheirExpected), g.Sum(x => x.FromOpenClaims),
            g.Sum(x => x.DenialsWorking), g.Sum(x => x.NewBillings), v.Cards.Total]);
        ws.SheetView.FreezeRows(4);
        Fit(ws, cols, r, first: 38, min: 16);
    }

    private static void ClassesSheet(XLWorkbook wb, ForecastView v)
    {
        var cls = v.OpenClaimClasses.Where(x => x.Claims > 0).ToList();
        const int cols = 3;
        var ws = NewSheet(wb, "Open claims", ExcelTheme.TabBlue, cols, "What is in and out of the forecast",
            string.Format(Us, "{0:N0} open insurance claims already sent, {1:C0} expected.", v.Cards.OpenClaims, v.Cards.OpenExpected));
        int r = Table(ws, 4,
        [
            new Col<ForecastClassTotal>("Class", x => x.ForecastClass), new("Claims", x => x.Claims, Count), new("Expected", x => x.Expected, Money),
        ], cls, total: ["Total", cls.Sum(x => x.Claims), cls.Sum(x => x.Expected)]);
        Fit(ws, cols, r, first: 44, min: 16);
    }

    private static void NonPayingSheet(XLWorkbook wb, ForecastView v)
    {
        var P = v.Params;
        const int cols = 6;
        var ws = NewSheet(wb, "Insurers that do not pay", ExcelTheme.TabRed, cols, "Insurers given zero cash",
            $"{P.GetValueOrDefault("nonpay_min_claims")}+ claims aged {P.GetValueOrDefault("nonpay_min_age_days")}+ days, under " +
            $"{Pctx(P.GetValueOrDefault("nonpay_max_paid_rate"))} paid and under {Pctx(P.GetValueOrDefault("nonpay_max_yield"))} of expected collected.");
        int r;
        if (v.NonPayingPayers.Count == 0) { ws.Cell(4, 1).Value = "None."; r = 5; }
        else
            r = Table(ws, 4,
            [
                new Col<NonPayingPayer>("Insurer", x => x.Payer), new("Claims", x => x.Claims, Count), new("Paid claims", x => x.PaidClaims, Count),
                new("% paid", x => x.Claims > 0 ? (double?)x.PaidClaims / x.Claims : null, Pct), new("Expected", x => x.Expected, Money),
                new("Paid", x => x.Paid, Money),
            ], v.NonPayingPayers);
        Fit(ws, cols, r, first: 40, min: 14);
    }

    private static string Pctx(object? o) => o is double d ? d.ToString("0%", CultureInfo.InvariantCulture) : Convert.ToString(o, CultureInfo.InvariantCulture) ?? "";

    private static void PatternsSheet(XLWorkbook wb, ForecastView v)
    {
        const int cols = 11;
        var ws = NewSheet(wb, "Payment patterns", ExcelTheme.TabBlue, cols, "How fast each insurer group pays, and how much",
            $"Share of claims paid by weeks since the test date (model), and yield = insurance paid ÷ expected amount on paid claims with test dates in the last {v.Params.GetValueOrDefault("yield_months")} months.");
        int r = Table(ws, 4,
        [
            new Col<PayerGroupPattern>("Insurer group", x => x.Group), new("History claims", x => x.Claims, Count), new("Paid claims", x => x.PaidClaims, Count),
            new("% paid so far", x => x.Claims > 0 ? (double?)x.PaidClaims / x.Claims : null, Pct),
            new("Median days to pay", x => x.MedianDaysToPay, "#,##0"),
            new("Paid by wk 4", x => x.PaidByWeek4, Pct), new("by wk 8", x => x.PaidByWeek8, Pct), new("by wk 13", x => x.PaidByWeek13, Pct),
            new("by wk 26", x => x.PaidByWeek26, Pct), new("by wk 52", x => x.PaidByWeek52, Pct), new("Yield", x => x.YieldAll, Pct),
        ], v.PaymentPatterns);
        Fit(ws, cols, r, first: 34, min: 11);
    }

    private static void BacktestSheet(XLWorkbook wb, CashForecastWorkbookData data)
    {
        const int cols = 4;
        var ws = NewSheet(wb, "Back-test", ExcelTheme.TabGold, cols, "How accurate would it have been?",
            "The model re-run as of a past date with only the data known then, against what was actually paid. Within ±10% is the accuracy target.");
        if (data.Backtest is not { } bt)
        {
            ws.Cell(4, 1).Value = ExcelTheme.SanitizeText(data.BacktestError ?? "Not run.");
            ws.Column(1).Width = 100;
            return;
        }
        var B = bt.Result;
        int r = Pairs(ws, 4,
        [
            ("Forecast as of", B.AsOf, null), ("Forecast", B.ForecastTotal, Money), ("Actual", B.ActualTotal, Money),
            ("Difference (forecast vs actual)", B.DifferencePct, "+0.0%;-0.0%;0.0%"), ("Average weekly miss", B.MeanAbsWeeklyMiss, "0%"),
            ("Within ±10%", B.DifferencePct is { } d ? (Math.Abs(d) <= 0.10 ? "Yes" : "No") : "—", null),
            ("Weeks that have happened by the data date", $"{bt.CompleteWeeks} of {bt.Weeks}" +
                (bt.CompleteWeeks < bt.Weeks ? " (the actual total is incomplete; pick an earlier date for a full comparison)" : ""), null),
        ]);
        r = Table(ws, r + 1,
        [
            new Col<BacktestWeek>("Week ending", w => w.WeekEnding), new("Forecast", w => w.Forecast, Money), new("Actual", w => w.Actual, Money),
            new("Difference", w => w.Forecast - w.Actual, Money),
        ], B.Weekly, total: ["Total", B.ForecastTotal, B.ActualTotal, B.ForecastTotal - B.ActualTotal]);
        Fit(ws, cols, r, first: 40, min: 16);
    }

    private static void PerformanceSheet(XLWorkbook wb, PerformanceView pv, PerformanceQuery? q)
    {
        bool by = pv.By is not null;
        var unit = pv.Unit == "line" ? "lines" : "claims";
        var cols = new List<Col<PerformanceRow>> { new(Label(pv.Dimension), x => x.Value) };
        if (by) cols.Add(new(Label(pv.By!), x => x.ByValue));
        cols.AddRange(
        [
            new($"Rating", x => x.Rating), new("Index", x => x.Index, Ratio),
            new($"{char.ToUpperInvariant(unit[0])}{unit[1..]}", x => x.Units, Count), new("Expected", x => x.Expected, Money), new("Collected", x => x.Collected, Money),
            new($"Matured {unit}", x => x.MaturedUnits, Count), new("Matured expected", x => x.MaturedExpected, Money),
            new("Matured collected", x => x.MaturedCollected, Money), new("Paid % of expected", x => x.PaidPctOfExpected, Pct),
            new("Expected for its mix", x => x.BenchmarkPct, Pct), new($"% of {unit} paid", x => x.PaidUnitsPct, Pct),
            new("Yield when paid", x => x.YieldWhenPaid, Pct), new("Median days to pay", x => x.MedianDaysToPay, "#,##0"),
            new("Closed unpaid", x => x.ClosedUnpaidPct, Pct), new("Open collectible", x => x.OpenCollectible, Money),
            new("Open not collectible", x => x.OpenNotCollectible, Money), new("Forecast, open claims", x => x.ForecastOpenClaims, Money),
            new("Forecast, not yet billed", x => x.ForecastUnbilled, Money), new("13-week forecast", x => x.Forecast13w, Money),
            new("Share of forecast", x => x.ForecastShare, Pct),
        ]);
        var name = Label(pv.Dimension) + (by ? " × " + Label(pv.By!) : "");
        var ws = NewSheet(wb, "Performance", ExcelTheme.TabGold, cols.Count, $"Performance by {name}",
            $"Index = matured collected ÷ expected for its mix (1.00 = as expected). Matured = DOS {pv.MaturityDays:0}+ days before as-of. " +
            $"Above {pv.IndexGood:0.00} is above expected; below {pv.IndexPoor:0.00} is below.");
        var sm = pv.Summary;
        int r = Pairs(ws, 4,
        [
            ("Paid % of expected (matured)", sm.PaidPctOfExpected, Pct),
            ("Above expected", string.Format(Us, "{0:N0} ({1:C0} expected)", sm.AboveCount, sm.AboveExpected), null),
            ("Below expected", string.Format(Us, "{0:N0} ({1:C0} expected, {2:C0} short of their mix)", sm.BelowCount, sm.BelowExpected, sm.BelowShortOfMix), null),
            ("13-week forecast in this view", sm.Forecast13w, Money),
            ("Rows", pv.MatchingRows > pv.Rows.Count ? string.Format(Us, "{0:N0} of {1:N0} matching (of {2:N0})", pv.Rows.Count, pv.MatchingRows, sm.Rows) : string.Format(Us, "{0:N0} matching (of {1:N0})", pv.Rows.Count, sm.Rows), null),
        ]);
        if (q is not null)
            r = ExcelTheme.WriteFilterSummary(ws, r - 1, 4,
            [
                ("Show", q.Show == "all" ? null : q.Show), ($"Min matured {unit}", q.MinMatured > 0 ? q.MinMatured.ToString(CultureInfo.InvariantCulture) : null),
                ("Search", q.Search), ("Sorted by", q.Sort),
            ]);
        int head = r + 1;
        r = Table(ws, head, cols, pv.Rows, band: pv.Rows.Count <= 3000);
        ws.SheetView.FreezeRows(head);
        if (pv.Rows.Count > 0) ws.Range(head, 1, r - 1, cols.Count).SetAutoFilter();
        Fit(ws, cols.Count, r, first: 34, min: 12);
    }

    private static void ClaimDetailSheet(XLWorkbook wb, ForecastView v, IReadOnlyList<ClaimForecast> detail)
    {
        int nw = v.Weekly.Count;
        var headers = new List<string> { "Claim ID", "Payer", "Insurer group", "Test category", "DOS", "Age (days)", "Work status",
            "Expected amount", "Yield", "Expected if paid", "Forecast class", "Chance paid" };
        for (int i = 1; i <= nw; i++) headers.Add($"Week {i}");
        headers.Add("Total");
        int cols = headers.Count;
        var ws = NewSheet(wb, "Claim detail", ExcelTheme.TabRed, cols, $"Claim detail — {v.Lab}, as of {Mdy(v.AsOf)}",
            "One row per open billed insurance claim. Weekly amounts are the claim's own forecast, before the denials-being-worked and paid-not-posted shares.");
        const int head = 4;
        ExcelTheme.WriteHeaderRow(ws, head, 1, headers.ToArray());
        ws.Row(head).Height = 30;
        // Plain values with column formats: per-cell styling of tens of thousands of rows is slow.
        int r = head + 1;
        foreach (var d in detail)
        {
            ws.Cell(r, 1).Value = ExcelTheme.SanitizeText(d.ClaimId);
            ws.Cell(r, 2).Value = ExcelTheme.SanitizeText(d.Payer);
            ws.Cell(r, 3).Value = ExcelTheme.SanitizeText(d.Group);
            ws.Cell(r, 4).Value = ExcelTheme.SanitizeText(d.TestCategory);
            ws.Cell(r, 5).Value = d.Dos.ToDateTime(TimeOnly.MinValue);
            ws.Cell(r, 6).Value = d.AgeDays;
            ws.Cell(r, 7).Value = ExcelTheme.SanitizeText(d.WorkStatus);
            ws.Cell(r, 8).Value = d.ExpectedAmount;
            ws.Cell(r, 9).Value = d.Yield;
            ws.Cell(r, 10).Value = d.ExpectedIfPaid;
            ws.Cell(r, 11).Value = ExcelTheme.SanitizeText(d.ForecastClass);
            ws.Cell(r, 12).Value = d.ChancePaid;
            for (int i = 0; i < nw; i++) ws.Cell(r, 13 + i).Value = i < d.Weekly.Count ? d.Weekly[i] : 0;
            ws.Cell(r, 13 + nw).Value = d.Weekly.Sum();
            r++;
        }
        int last = Math.Max(r - 1, head + 1);
        ws.Range(head + 1, 5, last, 5).Style.NumberFormat.Format = Date;
        ws.Range(head + 1, 6, last, 6).Style.NumberFormat.Format = Count;
        ws.Range(head + 1, 8, last, 8).Style.NumberFormat.Format = Money;
        ws.Range(head + 1, 9, last, 9).Style.NumberFormat.Format = Pct;
        ws.Range(head + 1, 10, last, 10).Style.NumberFormat.Format = Money;
        ws.Range(head + 1, 12, last, 12).Style.NumberFormat.Format = Pct;
        ws.Range(head + 1, 13, last, 13 + nw).Style.NumberFormat.Format = Money;
        ws.SheetView.FreezeRows(head);
        ws.SheetView.FreezeColumns(1);
        if (detail.Count > 0) ws.Range(head, 1, r - 1, cols).SetAutoFilter();
        double[] widths = [16, 30, 26, 18, 11, 10, 18, 15, 9, 15, 30, 11];
        for (int c = 1; c <= cols; c++) ws.Column(c).Width = c <= widths.Length ? widths[c - 1] : 13;
    }
}
