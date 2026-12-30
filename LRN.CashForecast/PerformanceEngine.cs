using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast;

/// <summary>One row of a performance view (a value of the dimension, or a value × breakdown pair).</summary>
public sealed record PerformanceRow
{
    public required string Value { get; init; }
    public string? ByValue { get; init; }
    public int Units { get; init; }
    public double Expected { get; init; }
    public double Collected { get; init; }
    public int MaturedUnits { get; init; }
    public double MaturedExpected { get; init; }
    public double MaturedCollected { get; init; }
    public double? PaidPctOfExpected { get; init; }
    public double? PaidUnitsPct { get; init; }
    public double? YieldWhenPaid { get; init; }
    public double? MedianDaysToPay { get; init; }
    public double? ClosedUnpaidPct { get; init; }
    /// <summary>Expected for its mix: Σ matured expected × the client-wide rate of its (payer group, test category) cell.</summary>
    public double BenchmarkCollected { get; init; }
    public double? BenchmarkPct { get; init; }
    /// <summary>Matured collected ÷ expected for its mix. 1.0 = as expected.</summary>
    public double? Index { get; init; }
    public required string Rating { get; init; }
    public int OpenUnits { get; init; }
    public double OpenExpected { get; init; }
    public double OpenCollectible { get; init; }
    public double OpenNotCollectible { get; init; }
    public double ForecastOpenClaims { get; init; }
    public double ForecastUnbilled { get; init; }
    public double Forecast13w { get; init; }
    public double? ForecastShare { get; init; }
    public required IReadOnlyList<MonthlyPerformance> Monthly { get; init; }
}

public sealed record MonthlyPerformance(string Month, int Units, double Expected, double Collected);

/// <summary>A view: <see cref="Unit"/> is "claim", or "line" when CPT is the view or the breakdown.</summary>
public sealed record PerformanceResult(string Dimension, string? By, string Unit, IReadOnlyList<PerformanceRow> Rows);

public static class Ratings
{
    public const string TooFew = "Too few claims", NoBenchmark = "No benchmark", Above = "Above expected",
        Below = "Below expected", AsExpected = "As expected";
}

/// <summary>
/// Performance scorecard by sales rep, clinic, referring provider, payer, panel, test category or CPT (alone or
/// crossed). Port of cf_engine._units and cf_engine.performance; rows of every view add up to the 13-week forecast.
/// </summary>
public static class PerformanceEngine
{
    private const int DimRep = 0, DimClinic = 1, DimProv = 2, DimPayer = 3, DimPanel = 4, DimTest = 5, DimCpt = 6;

    private sealed class Unit
    {
        public required string?[] Dims;
        public required string G, Tm, Month;
        public bool Mat, Paid, ClosedNo, Rr;
        public double? Lag;
        public double Ea, Col, Fc, Oc, On;
        public int Open;
    }

    private sealed class Agg
    {
        public int N, Mn, Mpn, Cno, OnN;
        public double Ea, Col, Mea, Mcol, Mpea, Mpcol, Bench, Oea, Oc, Onc, Fo, Fu;
        public readonly List<double> Lags = new();
        public readonly Dictionary<string, (int N, double Ea, double Col)> Months = new(StringComparer.Ordinal);
    }

    public static int DimensionIndex(string dim)
    {
        for (int i = 0; i < Dimensions.Count; i++) if (Dimensions[i] == dim) return i;
        throw new ArgumentException($"Unknown dimension '{dim}'. Use one of: {string.Join(", ", Dimensions)}.", nameof(dim));
    }

    private static List<Unit> Units(IReadOnlyList<StdClaim> claims, ForecastRun R, IReadOnlyDictionary<string, List<StdLine>>? lines, bool useLines)
    {
        var P = R.Params;
        var A = R.AsOf;
        var nonpay = R.NonpayingPayers.Select(x => x.Payer).ToHashSet(StringComparer.Ordinal);
        var own = R.Groups.Select(g => g.Group).Where(g => g != Pooled).ToHashSet(StringComparer.Ordinal);
        string Grp(string p) => nonpay.Contains(p) ? NonPayingGroup : own.Contains(p) ? p : Pooled;
        double Share(string? cl) => cl == Classes[ClassInForecast] ? 1.0
            : cl == Classes[ClassDenialWorking] ? P.DenialWorkingShare
            : cl == Classes[ClassPaidNotPosted] ? P.PaidNotPostedShare : 0.0;
        var det = new Dictionary<string, ClaimForecast>(StringComparer.Ordinal);
        foreach (var x in R.Detail) det[x.ClaimId] = x;
        var v1 = A.AddDays(-7 * P.RunRateGapWeeks);
        var v0 = v1.AddDays(-7 * P.RunRateWeeks);

        var units = new List<Unit>();
        foreach (var c in claims)
        {
            if (!(c.Type == "insurance" && c.Submitted && c.Dos <= A && (c.SubmittedDate is null || c.SubmittedDate <= A))) continue;
            bool paid = c.InsPaid > 0 && (c.PaymentDate is null || c.PaymentDate <= A);
            var from = P.AgeFrom(c);   // aging_basis: maturity and days to pay count from the same date as the forecast
            int age = DateUtil.Days(A, from);
            var g = Grp(c.Payer);
            det.TryGetValue(c.Id, out var x);
            var cl = x?.ForecastClass;
            double fc = x is not null ? ForecastEngine.Sum(x.Weekly) * Share(cl) : 0.0;
            bool isOpen = !paid && c.Status == "OPEN";
            bool mat = age >= P.MaturityDays;
            double? lag = paid && c.PaymentDate is { } pd ? Math.Max(DateUtil.Days(pd, from), 0) : null;
            bool closedNo = mat && !paid && (c.Status == "ADJUSTED" || c.Status == "PATIENT_RESP");
            bool rr = v0 < c.Dos && c.Dos <= v1 && c.ExpectedAmount > 0 && !nonpay.Contains(c.Payer);
            double col = paid ? c.InsPaid : 0.0;
            double oc = isOpen && cl is not null && !IsExcluded(cl) ? c.ExpectedAmount : 0.0;
            double on = isOpen && (cl is null || IsExcluded(cl)) ? c.ExpectedAmount : 0.0;
            string?[] baseDims = [c.SalesRep, c.Clinic, c.ReferringProvider, c.Payer, c.Panel, c.TestCategory, null];
            var month = DateUtil.Iso(c.Dos)[..7];

            List<StdLine>? ls = null;
            if (!useLines || lines is null || !lines.TryGetValue(c.Id, out ls) || ls.Count == 0)
            {
                var dims = (string?[])baseDims.Clone();
                if (useLines) dims[DimCpt] = NoLineDetail;
                units.Add(new Unit
                {
                    Dims = dims, G = g, Tm = c.TestCategory, Month = month, Mat = mat, Paid = paid, Lag = lag, ClosedNo = closedNo, Rr = rr,
                    Ea = c.ExpectedAmount, Col = col, Fc = fc, Oc = oc, On = on, Open = isOpen ? 1 : 0,
                });
                continue;
            }
            double tot = ForecastEngine.Sum(ls.Select(l => l.ExpectedAmount));
            foreach (var l in ls)
            {
                double sh = tot > 0 ? l.ExpectedAmount / tot : 1.0 / ls.Count;
                double lc = paid ? (l.PaidAmount ?? col * sh) : 0.0;
                var dims = (string?[])baseDims.Clone();
                dims[DimCpt] = l.Cpt;
                units.Add(new Unit
                {
                    Dims = dims, G = g, Tm = c.TestCategory, Month = month, Mat = mat, Paid = paid, Lag = lag, ClosedNo = closedNo, Rr = rr,
                    Ea = l.ExpectedAmount, Col = lc, Fc = fc * sh, Oc = oc * sh, On = on * sh, Open = isOpen ? 1 : 0,
                });
            }
        }
        return units;
    }

    /// <summary>
    /// KPIs per value of <paramref name="dim"/> (and of <paramref name="by"/> when given). Rates use matured units only;
    /// the index compares what was collected with what the same payer / test mix collects across the whole client.
    /// </summary>
    public static PerformanceResult Performance(IReadOnlyList<StdClaim> claims, ForecastRun R, string dim, string? by = null,
        IReadOnlyDictionary<string, List<StdLine>>? lines = null)
    {
        var P = R.Params;
        int di = DimensionIndex(dim);
        int bi = by is null ? -1 : DimensionIndex(by);
        bool useLines = di == DimCpt || bi == DimCpt;
        var U = Units(claims, R, lines, useLines);
        bool payerInView = di == DimPayer || bi == DimPayer;
        bool dropTest = di is DimPanel or DimCpt or DimTest;

        (string, string) Cell(Unit u) =>
            (payerInView ? "" : u.G, bi >= 0 ? u.Dims[bi]! : dropTest ? "" : u.Tm);

        var rateSum = new Dictionary<(string, string), (double Col, double Ea)>();
        foreach (var u in U)
            if (u.Mat && u.Ea > 0)
            {
                var k = Cell(u);
                var s = rateSum.GetValueOrDefault(k);
                rateSum[k] = (s.Col + u.Col, s.Ea + u.Ea);
            }
        var rate = rateSum.ToDictionary(kv => kv.Key, kv => kv.Value.Ea > 0 ? kv.Value.Col / kv.Value.Ea : 0.0);

        double f = P.IncludeUnbilled * P.VolumeFactor;
        var kc = new Dictionary<(string, string), double>();
        foreach (var r in R.RunRate) kc[(r.Group, r.TestCategory)] = kc.GetValueOrDefault((r.Group, r.TestCategory)) + ForecastEngine.Sum(r.Weekly);
        foreach (var r in R.RecentShortfall) kc[(r.Group, r.TestCategory)] = kc.GetValueOrDefault((r.Group, r.TestCategory)) + r.Cash;
        var krr = new Dictionary<(string, string), double>();
        foreach (var u in U) if (u.Rr) krr[(u.G, u.Tm)] = krr.GetValueOrDefault((u.G, u.Tm)) + u.Ea;

        var agg = new OrderedDictionary<(string, string?), Agg>();
        foreach (var u in U)
        {
            var key = (u.Dims[di]!, bi >= 0 ? u.Dims[bi] : null);
            if (!agg.TryGetValue(key, out var a)) agg[key] = a = new Agg();
            a.N += 1; a.Ea += u.Ea; a.Col += u.Col;
            var mo = a.Months.GetValueOrDefault(u.Month);
            a.Months[u.Month] = (mo.N + 1, mo.Ea + u.Ea, mo.Col + u.Col);
            if (u.Mat)
            {
                a.Mn += 1; a.Mea += u.Ea; a.Mcol += u.Col; a.Bench += u.Ea * rate.GetValueOrDefault(Cell(u), 0.0);
                if (u.Col > 0) { a.Mpn += 1; a.Mpea += u.Ea; a.Mpcol += u.Col; }
                if (u.ClosedNo) a.Cno += 1;
            }
            if (u.Lag is { } lag) a.Lags.Add(lag);
            if (u.Open != 0) { a.OnN += 1; a.Oea += u.Ea; }
            a.Oc += u.Oc; a.Onc += u.On; a.Fo += u.Fc;
            if (u.Rr)
            {
                var k = (u.G, u.Tm);
                a.Fu += krr.TryGetValue(k, out var kr) && kr != 0 ? u.Ea / kr * kc.GetValueOrDefault(k, 0.0) * f : 0.0;
            }
        }

        double totalFc = ForecastEngine.Sum(agg.Values.Select(a => a.Fo + a.Fu));
        var rows = new List<PerformanceRow>(agg.Count);
        foreach (var (key, a) in agg)
        {
            double? idx = a.Bench > 0 ? a.Mcol / a.Bench : null;
            string rt = a.Mn < P.RatingMinClaims ? Ratings.TooFew
                : idx is null ? Ratings.NoBenchmark
                : idx >= P.IndexGood ? Ratings.Above
                : idx <= P.IndexPoor ? Ratings.Below
                : Ratings.AsExpected;
            double fc13 = a.Fo + a.Fu;
            rows.Add(new PerformanceRow
            {
                Value = key.Item1, ByValue = key.Item2, Units = a.N, Expected = a.Ea, Collected = a.Col,
                MaturedUnits = a.Mn, MaturedExpected = a.Mea, MaturedCollected = a.Mcol,
                PaidPctOfExpected = a.Mea > 0 ? a.Mcol / a.Mea : null,
                PaidUnitsPct = a.Mn != 0 ? (double)a.Mpn / a.Mn : null,
                YieldWhenPaid = a.Mpea > 0 ? a.Mpcol / a.Mpea : null,
                MedianDaysToPay = DateUtil.Median(a.Lags),
                ClosedUnpaidPct = a.Mn != 0 ? (double)a.Cno / a.Mn : null,
                BenchmarkCollected = a.Bench, BenchmarkPct = a.Mea > 0 ? a.Bench / a.Mea : null,
                Index = idx, Rating = rt, OpenUnits = a.OnN, OpenExpected = a.Oea, OpenCollectible = a.Oc, OpenNotCollectible = a.Onc,
                ForecastOpenClaims = a.Fo, ForecastUnbilled = a.Fu, Forecast13w = fc13,
                ForecastShare = totalFc > 0 ? fc13 / totalFc : null,
                Monthly = a.Months.OrderBy(m => m.Key, StringComparer.Ordinal)
                    .Select(m => new MonthlyPerformance(m.Key, m.Value.N, m.Value.Ea, m.Value.Col)).ToList(),
            });
        }
        var sorted = rows.OrderBy(r => -r.Expected)
                         .ThenBy(r => r.Value, StringComparer.Ordinal)
                         .ThenBy(r => r.ByValue ?? "None", StringComparer.Ordinal)
                         .ToList();
        return new PerformanceResult(dim, by, useLines ? "line" : "claim", sorted);
    }
}
