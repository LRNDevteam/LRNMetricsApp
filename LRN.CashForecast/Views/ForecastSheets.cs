using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast.Views;

// The reporting team's workbook sheets (docs/Forecasting_Summary/PNC_Forecasting/PNC_Cash_Forecast_12.17.2026.xlsx) that
// the forecast tab did not show: Assumptions, Not Yet Billed, Weekly Rates, Payment Chance, Monthly Trend, the
// not-credentialed impact (their "Carelon Impact") and Claim Detail. Everything comes from one engine run; nothing here
// changes a forecast number.

/// <param name="Live">Changing it on the page re-runs the forecast at once (a what-if); otherwise it is the lab's configuration.</param>
public sealed record AssumptionRow(string Setting, string Value, bool Live, string WhatItDoes);

/// <summary>One payer group + test category of the Not Yet Billed sheet. Cash is after include_unbilled × volume_factor.</summary>
/// <param name="Billed">Expected amount already billed per recent DOS week, latest first.</param>
/// <param name="Missing">Shortfall against a normal week per recent DOS week, latest first (never below 0).</param>
public sealed record NotYetBilledRow(
    string Group, string TestCategory, double ExpectedRunRateWeeks, double NormalWeek, IReadOnlyList<double> Billed,
    IReadOnlyList<double> Missing, double Yield, IReadOnlyList<double> Recent, IReadOnlyList<double> Future,
    double RecentTotal, double FutureTotal);

/// <param name="RecentWeeks">The recent DOS weeks (latest first): their first and last DOS.</param>
public sealed record NotYetBilledView(
    int RunRateWeeks, DateOnly NormalFrom, DateOnly NormalTo, IReadOnlyList<DateRange> RecentWeeks, double Factor,
    IReadOnlyList<NotYetBilledRow> Rows);

public sealed record DateRange(DateOnly From, DateOnly To);

/// <summary>Chance a claim of <paramref name="AgeWeeks"/> weeks today is paid in each forecast week (rate × still unpaid).</summary>
public sealed record PaymentChanceRow(string Group, int AgeWeeks, IReadOnlyList<double> Weekly, double PaidWithin);

/// <summary>Billed insurance claims by month of DOS: payers the forecast covers, and not-credentialed payers apart.</summary>
public sealed record MonthlyTrendRow(
    string Month, int Claims, double Expected, double Collected, int NcClaims, double NcExpected, double NcCollected);

/// <summary>A past-date check of the run with every payer credentialed.</summary>
public sealed record ImpactBacktest(DateOnly AsOf, double Forecast, double Actual, double? DifferencePct);

/// <summary>
/// What the not_credentialed_payers rule does (their "Carelon Impact"): the forecast with those payers at $0 against a
/// run that treats them as normal payers (every other rule the same), and their actual deposits in the last 13 weeks.
/// </summary>
public sealed record NotCredentialedImpact(
    IReadOnlyList<string> Payers, IReadOnlyList<WeeklyForecast> WithRule, IReadOnlyList<WeeklyForecast> WithoutRule,
    double TotalWithRule, double TotalWithoutRule, IReadOnlyList<ActualWeek> ActualLast13Weeks, double PaidLast13Weeks,
    IReadOnlyList<ImpactBacktest> Backtests);

/// <summary>Everything the extra tabs show for one run.</summary>
public sealed record ForecastSheetsView(
    IReadOnlyList<AssumptionRow> Assumptions, NotYetBilledView NotYetBilled, IReadOnlyList<string> AgeBuckets,
    IReadOnlyList<int> BucketFrom, IReadOnlyList<PaymentChanceRow> PaymentChance, IReadOnlyList<MonthlyTrendRow> MonthlyTrend,
    NotCredentialedImpact? Impact);

/// <summary>One open billed claim, as the Claim Detail sheet lists it. Weekly cash is after the class share.</summary>
public sealed record ClaimDetailRow(
    string ClaimId, string Payer, string Group, string Panel, DateOnly Dos, DateOnly? FirstBilled, int AgeDays, string WorkStatus,
    string ForecastClass, double ExpectedAmount, double Yield, double AmountIfPaid, double ShareCounted, int AgeWeeks,
    double ChancePaid, IReadOnlyList<double> Weekly, double Total);

public sealed record ClaimDetailPage(int Total, int Page, int PageSize, double TotalExpected, double TotalCash,
    IReadOnlyList<string> Classes, IReadOnlyList<string> Groups, IReadOnlyList<ClaimDetailRow> Rows);

public static class ForecastSheets
{
    /// <summary>Ages listed per payer group in Payment Chance (0 to 52 weeks, as the reference).</summary>
    public const int ChanceAges = 53;
    public const int TrendMonths = 36;
    public const int MaxPageSize = 500;

    public static ForecastSheetsView Build(PreparedLab lab, ForecastRun R, NotCredentialedImpact? impact) =>
        new(Assumptions(lab, R), NotYetBilled(R), R.AgeBuckets, Buckets.Select(b => b.From).ToList(), PaymentChance(R),
            MonthlyTrend(lab.Claims, R.AsOf), impact);

    // ------------------------------------------------------------------ assumptions

    public static IReadOnlyList<AssumptionRow> Assumptions(PreparedLab lab, ForecastRun R)
    {
        var P = R.Params;
        var A = R.AsOf;
        var cfg = lab.Config;
        var hist = P.HistoryStart ?? DateUtil.AddMonths(A, -15);
        var y0 = DateUtil.AddMonths(A, -P.YieldMonths);
        var v1 = A.AddDays(-7 * P.RunRateGapWeeks);
        var v0 = v1.AddDays(-7 * P.RunRateWeeks);
        string Pc(double v) => (v * 100).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "%";
        string D(DateOnly d) => d.ToString("MM/dd/yyyy", System.Globalization.CultureInfo.InvariantCulture);
        var rows = new List<AssumptionRow>
        {
            new("Share counted: open billed claims", "100%", false, "Claims in forecast count in full."),
            new("Share counted: denials being worked", Pc(P.DenialWorkingShare), true,
                "Denials being worked" + (cfg.WorkStatusRules is { Count: > 0 } ? ", drafts and missing info (the lab's work-status rules)" : "") + "."),
            new("Share counted: paid per billing team, not posted", Pc(P.PaidNotPostedShare), true, "Tick “Include paid, not posted” for 100%."),
            new("New-billing volume", Pc(P.VolumeFactor), true, "Scales tests not yet billed and future tests. 110% means 10% more tests."),
            new("Include claims not yet billed", P.IncludeUnbilled > 0 ? "Yes" : "No", true, "Recent and future tests in or out of the forecast."),
            new("Today date (as of)", D(A), true, $"Forecast week 1 is {D(A.AddDays(1))} to {D(A.AddDays(7))}."),
            new("Payment rate basis", P.AgeFromBilled ? "Billed date" : "Date of service", true, "Claim age and time to payment count from this date."),
            new("Payment history", P.HistoryStart is null ? "15 months" : "From " + D(hist), true, $"DOS from {D(hist)}."),
            new("Yield window", $"{P.YieldMonths} months", true, $"Paid claims with DOS from {D(y0)}."),
            new("Expected amount", ExpectedMethodText(cfg), false,
                cfg.ExpectedAmountMethodOrDefault == LabForecastConfig.ExpectedGroupPanelMode
                    ? $"Paid lines with DOS from {D(DateUtil.AddMonths(lab.DefaultAsOf, -cfg.LookbackMonthsOrDefault))} (learned at the data date {D(lab.DefaultAsOf)})."
                    : "Set on the mapping screen."),
            new("Claims for own payer pattern", Num(P.MinClaimsOwnPattern), true, $"Fewer than this share “{Pooled}”."),
            new("Paid claims needed to trust a yield", Num(P.MinPaidForYield), true, "Fewer: the payer group's, else the overall, yield is used."),
            new("Timely filing (days)", Num(P.TimelyFilingDays), true, "Older open claims get no value."),
            new("Payers that do not pay", $"{Num(P.NonpayMinClaims)}+ claims aged {Num(P.NonpayMinAgeDays)}+ days, under {Pc(P.NonpayMaxPaidRate)} paid and under {Pc(P.NonpayMaxYield)} collected", true,
                "Their open claims get no value."),
            new("Run-rate weeks", P.RunRateWeeks.ToString(System.Globalization.CultureInfo.InvariantCulture), true,
                $"DOS {D(v0.AddDays(1))} to {D(v1)} set the size of a normal week."),
            new("Recent weeks not fully billed", P.RunRateGapWeeks.ToString(System.Globalization.CultureInfo.InvariantCulture), true,
                $"DOS {D(v1.AddDays(1))} to {D(A)}."),
            new("Weeks forecast", P.HorizonWeeks.ToString(System.Globalization.CultureInfo.InvariantCulture), true, "Number of forecast weeks."),
        };
        if (cfg.NotCredentialedPayers is { Count: > 0 } nc)
            rows.Add(new("Payer given no value: not credentialed", string.Join(", ", nc), false,
                "Unpaid claims excluded, out of the history and the run-rate. See the Not credentialed tab."));
        if (cfg.WriteOffByReason == true || cfg.WriteOffStatuses is { Count: > 0 })
            rows.Add(new("Written off", cfg.WriteOffByReason == true ? "Any write-off reason" : string.Join(", ", cfg.WriteOffStatuses!), false,
                "Open claims written off get no value; they stay in the payment history."));
        return rows;
    }

    private static string Num(double v) => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static string ExpectedMethodText(LabForecastConfig cfg) => cfg.ExpectedAmountMethodOrDefault switch
    {
        LabForecastConfig.ExpectedGroupPanelMode => $"Most common line payment per payer group, panel and CPT, last {cfg.LookbackMonthsOrDefault} months",
        LabForecastConfig.ExpectedPayerGroupMode => "Most common payment per payer group and CPT",
        LabForecastConfig.ExpectedFeeSchedule => "Fee schedule × units",
        _ => "Most common paid amount per CPT",
    };

    // ------------------------------------------------------------------ not yet billed

    public static NotYetBilledView NotYetBilled(ForecastRun R)
    {
        var P = R.Params;
        int NW = R.Weekly.Count, gap = P.RunRateGapWeeks;
        double f = P.IncludeUnbilled * P.VolumeFactor;
        var A = R.AsOf;
        var v1 = A.AddDays(-7 * gap);
        var v0 = v1.AddDays(-7 * P.RunRateWeeks);
        var weeks = Enumerable.Range(1, gap).Select(j => new DateRange(A.AddDays(-7 * j + 1), A.AddDays(-7 * (j - 1)))).ToList();

        var billed = R.RecentBilled.ToDictionary(b => (b.Group, b.TestCategory, b.WeeksBack), b => b.Billed);
        var shortfall = R.RecentShortfall.ToLookup(s => (s.Group, s.TestCategory));
        var rows = new List<NotYetBilledRow>();
        foreach (var r in R.RunRate)
        {
            var key = (r.Group, r.TestCategory);
            var recent = new double[NW];
            var missing = new double[gap];
            foreach (var s in shortfall[key])
            {
                int j = (A.DayNumber - s.DosWeekEnding.DayNumber) / 7 + 1;   // DOS week ending as-of − 7(j−1)
                if (j >= 1 && j <= gap) missing[j - 1] = s.MissingExpected;
                if (s.Weekly is { } w) for (int k = 0; k < NW && k < w.Count; k++) recent[k] += w[k] * f;
            }
            var b = Enumerable.Range(1, gap).Select(j => billed.GetValueOrDefault((r.Group, r.TestCategory, j))).ToList();
            var future = r.Weekly.Select(x => x * f).ToList();
            rows.Add(new NotYetBilledRow(r.Group, r.TestCategory, r.ExpectedPerWeek * P.RunRateWeeks, r.ExpectedPerWeek, b, missing, r.Yield,
                recent, future, ForecastEngine.Sum(recent), ForecastEngine.Sum(future)));
        }
        rows = rows.OrderByDescending(x => x.RecentTotal + x.FutureTotal).ToList();
        return new NotYetBilledView(P.RunRateWeeks, v0.AddDays(1), v1, weeks, f, rows);
    }

    // ------------------------------------------------------------------ payment chance

    public static IReadOnlyList<double> RatesOf(ForecastRun R, string group) =>
        R.GroupRates.TryGetValue(group, out var r) ? r : R.PooledRate;

    /// <summary>The engine's stream A: week k's chance = rate at (age + k) × chance still unpaid.</summary>
    public static (double[] Weekly, double Within) Chance(IReadOnlyList<double> rates, int ageWeeks, int weeks)
    {
        var w = new double[weeks];
        double s = 1.0;
        for (int k = 0; k < weeks; k++)
        {
            double h = rates[Bucket(ageWeeks + k)];
            w[k] = s * h;
            s *= 1 - h;
        }
        return (w, 1 - s);
    }

    public static int Bucket(int week)
    {
        week = Math.Min(Math.Max(week, 0), MaxBucketWeek);
        for (int i = 0; i < Buckets.Count; i++)
            if (Buckets[i].From <= week && week <= Buckets[i].To) return i;
        return Buckets.Count - 1;
    }

    public static IReadOnlyList<PaymentChanceRow> PaymentChance(ForecastRun R)
    {
        int NW = R.Weekly.Count;
        var rows = new List<PaymentChanceRow>();
        foreach (var g in R.Groups.Select(x => x.Group))
        {
            var rates = RatesOf(R, g);
            for (int age = 0; age < ChanceAges; age++)
            {
                var (w, within) = Chance(rates, age, NW);
                rows.Add(new PaymentChanceRow(g, age, w, within));
            }
        }
        return rows;
    }

    // ------------------------------------------------------------------ monthly trend

    /// <summary>Billed insurance claims with DOS on or before as-of, by month (latest <see cref="TrendMonths"/> months).</summary>
    public static IReadOnlyList<MonthlyTrendRow> MonthlyTrend(IReadOnlyList<StdClaim> claims, DateOnly asOf)
    {
        var acc = new SortedDictionary<string, (int N, double E, double C, int Nn, double Ne, double Nc)>(StringComparer.Ordinal);
        foreach (var c in claims)
        {
            if (c.Type != "insurance" || !c.Submitted || c.Dos > asOf) continue;
            var m = c.Dos.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
            var a = acc.GetValueOrDefault(m);
            double paid = c.InsPaid > 0 && (c.PaymentDate is null || c.PaymentDate <= asOf) ? c.InsPaid : 0;
            if (c.NotCredentialed) { a.Nn++; a.Ne += c.ExpectedAmount; a.Nc += paid; }
            else { a.N++; a.E += c.ExpectedAmount; a.C += paid; }
            acc[m] = a;
        }
        return acc.Skip(Math.Max(0, acc.Count - TrendMonths))
            .Select(kv => new MonthlyTrendRow(kv.Key, kv.Value.N, kv.Value.E, kv.Value.C, kv.Value.Nn, kv.Value.Ne, kv.Value.Nc)).ToList();
    }

    // ------------------------------------------------------------------ not credentialed

    /// <summary>A copy of the claims with no payer marked not credentialed (the "with Carelon" run).</summary>
    public static IReadOnlyList<StdClaim> AllCredentialed(IReadOnlyList<StdClaim> claims) =>
        claims.Select(c => !c.NotCredentialed ? c : new StdClaim
        {
            Id = c.Id, Payer = c.Payer, Type = c.Type, Dos = c.Dos, Submitted = c.Submitted, SubmittedDate = c.SubmittedDate,
            Status = c.Status, ExpectedAmount = c.ExpectedAmount, InsPaid = c.InsPaid, PaymentDate = c.PaymentDate,
            TestCategory = c.TestCategory, WorkStatus = c.WorkStatus, SalesRep = c.SalesRep, Clinic = c.Clinic,
            ReferringProvider = c.ReferringProvider, Panel = c.Panel, ExpectedNote = c.ExpectedNote, WriteOffReason = c.WriteOffReason,
            PayerGroup = c.PayerGroup, WrittenOff = c.WrittenOff, NotCredentialed = false,
        }).ToList();

    public static NotCredentialedImpact Impact(PreparedLab lab, ForecastRun withRule, ForecastRun withoutRule,
        IReadOnlyList<BacktestResult> backtests)
    {
        var payers = lab.Claims.Where(c => c.NotCredentialed).Select(c => c.Payer).Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal).ToList();
        var hist = ForecastEngine.ActualWeekly(lab.Claims, withRule.AsOf, weeks: 0, back: 13);
        return new NotCredentialedImpact(payers, withRule.Weekly, withoutRule.Weekly, withRule.Totals.Total, withoutRule.Totals.Total,
            hist, ForecastEngine.Sum(hist.Select(h => h.NotCredentialed)),
            backtests.Select(b => new ImpactBacktest(b.AsOf, b.ForecastTotal, b.ActualTotal, b.DifferencePct)).ToList());
    }

    // ------------------------------------------------------------------ claim detail

    public static double ShareOf(string forecastClass, ForecastParams P) =>
        forecastClass == Classes[ClassInForecast] ? 1.0
        : forecastClass == Classes[ClassDenialWorking] ? P.DenialWorkingShare
        : forecastClass == Classes[ClassPaidNotPosted] ? P.PaidNotPostedShare
        : 0.0;

    /// <summary>
    /// One page of the Claim Detail sheet. <paramref name="search"/> matches claim ID, payer or group; <paramref name="cls"/> and
    /// <paramref name="group"/> filter exactly; sort: cash (13-week cash, default), expected, age, dos.
    /// </summary>
    public static ClaimDetailPage ClaimDetail(PreparedLab lab, ForecastRun R, int page, int pageSize, string? search, string? cls,
        string? group, string? sort)
    {
        var P = R.Params;
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        var billedOn = new Dictionary<string, DateOnly?>(StringComparer.Ordinal);
        foreach (var c in lab.Claims) billedOn.TryAdd(c.Id, c.SubmittedDate);
        var panel = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in lab.Claims) panel.TryAdd(c.Id, c.Panel);

        var q = search?.Trim();
        IEnumerable<ClaimForecast> rows = R.Detail;
        if (!string.IsNullOrEmpty(q))
            rows = rows.Where(d => d.ClaimId.Contains(q, StringComparison.OrdinalIgnoreCase) || d.Payer.Contains(q, StringComparison.OrdinalIgnoreCase)
                || d.Group.Contains(q, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(cls)) rows = rows.Where(d => d.ForecastClass == cls);
        if (!string.IsNullOrEmpty(group)) rows = rows.Where(d => d.Group == group);

        double Cash(ClaimForecast d) => ForecastEngine.Sum(d.Weekly) * ShareOf(d.ForecastClass, P);
        var list = (sort switch
        {
            "expected" => rows.OrderByDescending(d => d.ExpectedAmount),
            "age" => rows.OrderByDescending(d => d.AgeDays),
            "dos" => rows.OrderByDescending(d => d.Dos),
            _ => rows.OrderByDescending(Cash).ThenByDescending(d => d.ExpectedAmount),
        }).ThenBy(d => d.ClaimId, StringComparer.Ordinal).ToList();

        int pages = Math.Max(1, (list.Count + pageSize - 1) / pageSize);
        page = Math.Clamp(page, 1, pages);
        var shown = list.Skip((page - 1) * pageSize).Take(pageSize).Select(d =>
        {
            double share = ShareOf(d.ForecastClass, P);
            var w = d.Weekly.Select(x => x * share).ToList();
            var pn = panel.GetValueOrDefault(d.ClaimId) is { } p && p != NotSet ? p : d.TestCategory;
            return new ClaimDetailRow(d.ClaimId, d.Payer, d.Group, pn, d.Dos, billedOn.GetValueOrDefault(d.ClaimId), d.AgeDays, d.WorkStatus,
                d.ForecastClass, d.ExpectedAmount, d.Yield, d.ExpectedIfPaid, share, DateUtil.FloorDiv(d.AgeDays, 7), d.ChancePaid, w,
                ForecastEngine.Sum(w));
        }).ToList();

        return new ClaimDetailPage(list.Count, page, pageSize, list.Sum(d => d.ExpectedAmount), list.Sum(Cash),
            R.Detail.Select(d => d.ForecastClass).Distinct(StringComparer.Ordinal).OrderBy(x => Array.IndexOf(Classes.ToArray(), x)).ToList(),
            R.Detail.Select(d => d.Group).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList(),
            shown);
    }
}
