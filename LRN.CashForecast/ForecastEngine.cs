using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast;

/// <summary>
/// Weekly insurance cash forecast. Port of cf_engine.run / actual_weekly / backtest.
/// Parity with the reference depends on details kept here on purpose: doubles (not decimals), sums in
/// input order, ordinal sorts, multiplication left to right (amt * s * h), and floor division.
/// </summary>
public static class ForecastEngine
{
    /// <summary>Per-run working state of one billed claim (the reference's _paid/_age/_g/_tw/_obs keys).</summary>
    private sealed class Work(StdClaim c, bool paid, int age, DateOnly from, int dosAge)
    {
        public readonly StdClaim C = c;
        public readonly bool Paid = paid;
        /// <summary>Days from <see cref="From"/> (DOS, or the billed date under aging_basis = billed) to as-of.</summary>
        public readonly int Age = age;
        /// <summary>The date age and time to payment count from.</summary>
        public readonly DateOnly From = from;
        /// <summary>Days from DOS to as-of, whatever the aging basis (timely filing).</summary>
        public readonly int DosAge = dosAge;
        public string G = Pooled;
        public int Tw = -1;
        public int Obs;
    }

    public static ForecastRun Run(IReadOnlyList<StdClaim> claims, DateOnly asOf, ForecastParams? parameters = null, RunMode mode = RunMode.Live)
    {
        var P = parameters ?? new ForecastParams();
        var A = asOf;
        int NW = P.HorizonWeeks;
        var histFrom = P.HistoryStart ?? DateUtil.AddMonths(A, -15);
        bool live = mode == RunMode.Live;
        int NB = Buckets.Count;

        // H = insurance claims billed by the as-of date
        var H = new List<Work>();
        int fromDosFallback = 0;
        foreach (var c in claims)
        {
            if (c.Type != "insurance" || !c.Submitted || c.Dos > A || (c.SubmittedDate is { } sd && sd > A)) continue;
            if (!live && c.InsPaid > 0 && c.PaymentDate is null) continue;
            bool paid = c.InsPaid > 0 && (live
                ? c.PaymentDate is null || c.PaymentDate <= A
                : c.PaymentDate is not null && c.PaymentDate <= A);
            var from = P.AgeFrom(c);
            if (P.AgeFromBilled && c.SubmittedDate is null) fromDosFallback++;
            int dosAge = DateUtil.Days(A, c.Dos);
            H.Add(new Work(c, paid, from == c.Dos ? dosAge : DateUtil.Days(A, from), from, dosAge));
        }
        // Time to payment from the aging date; a payment dated before it (e.g. billed after a posting) counts as 0.
        static double Lag(DateOnly paidOn, Work w) => Math.Max(DateUtil.Days(paidOn, w.From), 0);

        // 1. payers that do not pay
        var ps = new OrderedDictionary<string, (int N, double Ea, int Npd, double Paid)>(StringComparer.Ordinal);
        foreach (var w in H)
        {
            if (w.Age < P.NonpayMinAgeDays) continue;
            var s = ps.GetValueOrDefault(w.C.Payer);
            s.N += 1; s.Ea += w.C.ExpectedAmount;
            if (w.Paid) { s.Npd += 1; s.Paid += w.C.InsPaid; }
            ps[w.C.Payer] = s;
        }
        var nonpay = new OrderedDictionary<string, NonPayingPayer>(StringComparer.Ordinal);
        foreach (var (p, s) in ps)
        {
            double rate = (double)s.Npd / s.N, yl = s.Ea > 0 ? s.Paid / s.Ea : 0.0;
            if (s.N >= P.NonpayMinClaims && rate < P.NonpayMaxPaidRate && yl < P.NonpayMaxYield)
                nonpay[p] = new NonPayingPayer(p, s.N, s.Ea, s.Npd, s.Paid);
        }

        // 2. payer groups (history set). Not-credentialed payers (LRN addition) are left out like payers that do not pay.
        bool Out(StdClaim c) => c.NotCredentialed || nonpay.ContainsKey(c.Payer);
        var hh = H.Where(w => w.C.Dos >= histFrom && w.C.ExpectedAmount > 0 && !Out(w.C)).ToList();
        var cnt = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var w in P.GroupCount == ForecastParams.GroupCountHistory ? H.Where(w => w.C.Dos >= histFrom && !Out(w.C)) : hh)
            cnt[w.C.Payer] = cnt.GetValueOrDefault(w.C.Payer) + 1;
        var own = cnt.Where(kv => kv.Value >= P.MinClaimsOwnPattern).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        string Grp(string p) => own.Contains(p) ? p : Pooled;
        foreach (var w in hh) w.G = Grp(w.C.Payer);

        // 3. time to payment (weeks since DOS); undated payments placed at the group's median lag
        var lags = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        foreach (var w in hh)
            if (w.Paid && w.C.PaymentDate is { } pd)
            {
                if (!lags.TryGetValue(w.G, out var l)) lags[w.G] = l = new();
                l.Add(Lag(pd, w));
            }
        var allMed = DateUtil.Median(lags.Values.SelectMany(v => v));
        var med = lags.ToDictionary(kv => kv.Key, kv => DateUtil.Median(kv.Value), StringComparer.Ordinal);
        foreach (var w in hh)
        {
            if (w.Paid)
            {
                double lag;
                if (w.C.PaymentDate is { } pd) lag = Lag(pd, w);
                else
                {
                    var m = med.GetValueOrDefault(w.G) ?? allMed;
                    lag = Math.Min(m ?? 0, w.Age);
                }
                w.Tw = (int)Math.Floor(lag / 7);
            }
            else w.Tw = -1;
            w.Obs = DateUtil.FloorDiv(w.Age, 7);
        }

        // 4. weekly payment rate by age bucket
        (int[] Ev, int[] Ex) Rates(IEnumerable<Work> cs)
        {
            var ev = new int[NB];
            var ex = new int[NB];
            foreach (var w in cs)
            {
                int tw = w.Tw, ob = w.Obs;
                int last = tw >= 0 ? Math.Min(tw, ob - 1) : ob - 1;
                for (int i = 0; i < NB; i++)
                {
                    var (a, b) = Buckets[i];
                    int hi = Math.Min(b, last);
                    if (hi >= a) ex[i] += hi - a + 1;
                    if (tw >= 0 && a <= tw && tw <= b && tw < ob) ev[i] += 1;
                }
            }
            return (ev, ex);
        }
        var (pe, px) = Rates(hh);
        var pool = new double[NB];
        for (int i = 0; i < NB; i++) pool[i] = px[i] > 0 ? (double)pe[i] / px[i] : 0.0;
        var HZ = new Dictionary<string, double[]>(StringComparer.Ordinal);
        foreach (var g in hh.Select(w => w.G).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            var (e, x) = Rates(hh.Where(w => w.G == g));
            var r = new double[NB];
            for (int i = 0; i < NB; i++) r[i] = x[i] >= P.MinExposure ? (double)e[i] / x[i] : pool[i];
            HZ[g] = r;
        }
        static int Bidx(int w)
        {
            w = Math.Min(w, MaxBucketWeek);
            for (int i = 0; i < Buckets.Count; i++)
                if (Buckets[i].From <= w && w <= Buckets[i].To) return i;
            return Buckets.Count - 1;
        }
        double Hz(string g, int w) => w >= 0 ? (HZ.TryGetValue(g, out var r) ? r : pool)[Bidx(w)] : 0.0;

        // 5. yield (paid amount / expected amount on recently paid claims)
        var y0 = DateUtil.AddMonths(A, -P.YieldMonths);
        var acc = new Dictionary<string, (int N, double Ip, double Ea)>(StringComparer.Ordinal);
        void AddAcc(string k, Work w)
        {
            var s = acc.GetValueOrDefault(k);
            acc[k] = (s.N + 1, s.Ip + w.C.InsPaid, s.Ea + w.C.ExpectedAmount);
        }
        foreach (var w in hh)
        {
            if (!(w.Paid && w.C.Dos >= y0)) continue;
            AddAcc(KeyAll, w);
            AddAcc(KeyG(w.G), w);
            AddAcc(KeyGt(w.G, w.C.TestCategory), w);
        }
        double? Ystat(string k) =>
            acc.TryGetValue(k, out var s) && s.N >= P.MinPaidForYield && s.Ea > 0 ? s.Ip / s.Ea : null;
        double yAll = Ystat(KeyAll) ?? 0.0;
        double Yld(string g, string t) => Ystat(KeyGt(g, t)) ?? Ystat(KeyG(g)) ?? yAll;

        // 6. stream A: open billed claims
        var detail = new List<ClaimForecast>();
        var tot = new double[Classes.Count][];
        for (int i = 0; i < tot.Length; i++) tot[i] = new double[NW];
        foreach (var w in H)
        {
            if (w.Paid || (live && w.C.Status != "OPEN")) continue;
            var c = w.C;
            var g = Grp(c.Payer);
            var ws = live ? c.WorkStatus : "NONE";
            int cl;
            if (live && c.WrittenOff) cl = ClassWrittenOff;   // today's note, like the work status: not in a back-test
            else if (c.NotCredentialed) cl = ClassNotCredentialed;
            else if (nonpay.ContainsKey(c.Payer)) cl = ClassNonPaying;
            else if (c.ExpectedAmount <= 0) cl = ClassNoExpected;
            else if (w.DosAge > P.TimelyFilingDays) cl = ClassTimelyFiling;   // filing limits count from DOS
            else if (ws == "HARD_DENIAL") cl = ClassHardDenial;
            else if (ws == "PATIENT_RESP") cl = ClassPatientResp;
            else if (ws == "ON_HOLD") cl = ClassOnHold;
            else if (ws == "PAID_NOT_POSTED") cl = ClassPaidNotPosted;
            else if (ws == "DENIAL_WORKING") cl = ClassDenialWorking;
            else cl = ClassInForecast;
            var className = Classes[cl];
            bool excluded = IsExcluded(className);

            double y = Yld(g, c.TestCategory), amt = c.ExpectedAmount * y, s = 1.0;
            var W = new double[NW];
            if (!excluded)
                for (int k = 0; k < NW; k++)
                {
                    double h = Hz(g, DateUtil.FloorDiv(w.Age + 7 * k, 7));
                    W[k] = amt * s * h;
                    s *= 1 - h;
                }
            for (int k = 0; k < NW; k++) tot[cl][k] += W[k];
            detail.Add(new ClaimForecast(c.Id, c.Payer, c.NotCredentialed ? c.Payer : nonpay.ContainsKey(c.Payer) ? NonPayingGroup : g, c.TestCategory, c.Dos,
                w.Age, ws, c.ExpectedAmount, y, amt, className, excluded ? 0.0 : 1 - s, W));
        }

        // 7. stream C: new billings at the run-rate; stream B: recent DOS not yet billed
        var v1 = A.AddDays(-7 * P.RunRateGapWeeks);
        var v0 = v1.AddDays(-7 * P.RunRateWeeks);
        var volSum = new Dictionary<(string G, string T), double>();
        foreach (var w in H)
        {
            var c = w.C;
            if (v0 < c.Dos && c.Dos <= v1 && c.ExpectedAmount > 0 && !Out(c))
            {
                var k = (Grp(c.Payer), c.TestCategory);
                volSum[k] = volSum.GetValueOrDefault(k) + c.ExpectedAmount;
            }
        }
        var volKeys = volSum.Keys.OrderBy(k => k.G, StringComparer.Ordinal).ThenBy(k => k.T, StringComparer.Ordinal).ToList();
        var vol = volSum.ToDictionary(kv => kv.Key, kv => kv.Value / P.RunRateWeeks);

        var NEW = new double[NW];
        var newRows = new List<RunRateRow>();
        foreach (var (g, t) in volKeys)
        {
            double r = vol[(g, t)], y = Yld(g, t);
            var row = new double[NW];
            for (int j = 0; j < NW; j++)
            {
                double s = 1.0;
                for (int k = j; k < NW; k++)
                {
                    double h = Hz(g, k - j);
                    row[k] += r * y * s * h;
                    s *= 1 - h;
                }
            }
            for (int k = 0; k < NW; k++) NEW[k] += row[k];
            newRows.Add(new RunRateRow(g, t, r, y, row));
        }

        var LAG = new double[NW];
        var lagRows = new List<RecentShortfallRow>();
        var billedRows = new List<RecentBilledRow>();
        for (int j = 1; j <= P.RunRateGapWeeks; j++)
        {
            var a = A.AddDays(-7 * j);
            var b = a.AddDays(7);
            var have = new Dictionary<(string, string), double>();
            foreach (var w in H)
            {
                var c = w.C;
                if (a < c.Dos && c.Dos <= b && c.ExpectedAmount > 0 && !Out(c))
                {
                    var k = (Grp(c.Payer), c.TestCategory);
                    have[k] = have.GetValueOrDefault(k) + c.ExpectedAmount;
                }
            }
            foreach (var (g, t) in volKeys)
            {
                billedRows.Add(new RecentBilledRow(j, b, g, t, have.GetValueOrDefault((g, t))));
                double miss = Math.Max(vol[(g, t)] - have.GetValueOrDefault((g, t)), 0.0);
                if (miss <= 0) continue;
                double y = Yld(g, t), s = 1.0, cash = 0.0;
                var cw = new double[NW];
                for (int k = 0; k < NW; k++)
                {
                    double h = Hz(g, k + j - 1);
                    double v = miss * y * s * h;
                    LAG[k] += v; cash += v; cw[k] = v;
                    s *= 1 - h;
                }
                lagRows.Add(new RecentShortfallRow(b, g, t, miss, cash, cw));
            }
        }

        // 8. totals with adjustable shares
        double f = P.IncludeUnbilled * P.VolumeFactor;
        var weekly = new List<WeeklyForecast>(NW);
        for (int k = 0; k < NW; k++)
        {
            double o = tot[ClassInForecast][k];
            double dw = tot[ClassDenialWorking][k] * P.DenialWorkingShare;
            double pn = tot[ClassPaidNotPosted][k] * P.PaidNotPostedShare;
            double bb = LAG[k] * f, n = NEW[k] * f;
            weekly.Add(new WeeklyForecast(k + 1, A.AddDays(7 * (k + 1)), o, dw, pn, bb, n, o + dw + pn + bb + n));
        }

        double[] Curve(string g)
        {
            double s = 1.0;
            var outC = new double[53];
            for (int w = 0; w < 53; w++) { s *= 1 - Hz(g, w); outC[w] = 1 - s; }
            return outC;
        }
        var groups = new List<PayerGroupPattern>();
        foreach (var g in HZ.Keys.OrderBy(x => -cnt.GetValueOrDefault(x)).ThenBy(x => x, StringComparer.Ordinal))
        {
            var cs = hh.Where(w => w.G == g).ToList();
            var cv = Curve(g);
            var dl = cs.Where(w => w.Paid && w.C.PaymentDate is not null).Select(w => Lag(w.C.PaymentDate!.Value, w));
            groups.Add(new PayerGroupPattern(g, cs.Count, cs.Count(w => w.Paid), DateUtil.Median(dl),
                cv[3], cv[7], cv[12], cv[25], cv[51], Yld(g, "__none__"), HZ[g]));
        }

        var classes = Classes.Select(k =>
        {
            int n = 0; double e = 0.0;
            foreach (var x in detail) if (x.ForecastClass == k) { n++; e += x.ExpectedAmount; }
            return new ForecastClassTotal(k, n, e);
        }).Where((x, i) => i < ReferenceClassCount || x.Claims > 0).ToList();

        return new ForecastRun
        {
            AsOf = A, Mode = mode, Params = P, Weekly = weekly,
            Totals = new ForecastTotals(Sum(tot[ClassInForecast]), Sum(tot[ClassDenialWorking]), Sum(tot[ClassPaidNotPosted]),
                Sum(LAG), Sum(NEW), Sum(weekly.Select(w => w.Total))),
            NonpayingPayers = nonpay.Values.OrderBy(x => -x.Expected).ToList(),
            Groups = groups, PooledRate = pool, YieldOverall = yAll, YieldPaidClaims = acc.GetValueOrDefault(KeyAll).N, RunRate = newRows, RecentShortfall = lagRows,
            RecentBilled = billedRows, GroupRates = HZ.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<double>)kv.Value, StringComparer.Ordinal),
            OpenClaimClasses = classes, Detail = detail, ClaimsInHistory = hh.Count, ClaimsBilled = H.Count,
            AgedFromDosFallback = fromDosFallback,
        };
    }

    /// <summary>Actual dated insurance payments per week after as-of (and <paramref name="back"/> weeks before), for charts and back-tests.</summary>
    public static IReadOnlyList<ActualWeek> ActualWeekly(IReadOnlyList<StdClaim> claims, DateOnly asOf, int weeks = 13, int back = 0)
    {
        var outList = new List<ActualWeek>();
        for (int k = -back; k < weeks; k++)
        {
            var a = asOf.AddDays(7 * k);
            var b = a.AddDays(7);
            double old = 0.0, neu = 0.0, nc = 0.0;
            foreach (var c in claims)
                if (c.Type == "insurance" && c.InsPaid > 0 && c.PaymentDate is { } pd && a < pd && pd <= b)
                {
                    // Not-credentialed payers are forecast at $0: their payments are reported apart, not compared.
                    if (c.NotCredentialed) nc += c.InsPaid;
                    else if (c.Dos <= asOf) old += c.InsPaid; else neu += c.InsPaid;
                }
            outList.Add(new ActualWeek(b, old, neu, old + neu, nc));
        }
        return outList;
    }

    /// <summary>Forecast as if on <paramref name="asOf"/> (back-test mode), compared with what was actually paid.</summary>
    public static BacktestResult Backtest(IReadOnlyList<StdClaim> claims, DateOnly asOf, ForecastParams? parameters = null)
    {
        var R = Run(claims, asOf, parameters, RunMode.Backtest);
        var act = ActualWeekly(claims, asOf, R.Params.HorizonWeeks);
        var rows = R.Weekly.Zip(act, (w, a) => new BacktestWeek(w.WeekEnding, w.Total, a.Total)).ToList();
        double F = Sum(rows.Select(r => r.Forecast)), Aa = Sum(rows.Select(r => r.Actual));
        double? diff = Aa != 0 ? (F - Aa) / Aa : null;
        double? miss = Aa != 0 ? Sum(rows.Select(r => Math.Abs(r.Forecast - r.Actual))) / Aa : null;
        return new BacktestResult(R.AsOf, rows, F, Aa, diff, miss);
    }

    /// <summary>Latest DOS or payment date in the data (the as-of default when the configuration leaves it blank).</summary>
    public static DateOnly LastDataDate(IReadOnlyList<StdClaim> claims) => LastDataDate(claims, DateOnly.MaxValue);

    /// <summary>
    /// The latest DOS or payment date on or before <paramref name="notAfter"/>. A date after it is a typo in the data
    /// (PNC had check dates in 2049), and taking it as the as-of would leave every claim outside the history windows
    /// and the forecast at $0. When every date is after it, <paramref name="notAfter"/> itself.
    /// </summary>
    public static DateOnly LastDataDate(IReadOnlyList<StdClaim> claims, DateOnly notAfter)
    {
        var max = DateOnly.MinValue;
        foreach (var c in claims)
        {
            if (c.Dos > max && c.Dos <= notAfter) max = c.Dos;
            if (c.PaymentDate is { } p && p > max && p <= notAfter) max = p;
        }
        return max == DateOnly.MinValue && notAfter != DateOnly.MaxValue && claims.Count > 0 ? notAfter : max;
    }

    /// <summary>Claims whose DOS or payment date is after <paramref name="notAfter"/> (left out of the as-of default).</summary>
    public static int FutureDated(IReadOnlyList<StdClaim> claims, DateOnly notAfter) =>
        claims.Count(c => c.Dos > notAfter || c.PaymentDate is { } p && p > notAfter);

    private const string KeyAll = "all";
    private static string KeyG(string g) => "g\u0001" + g;
    private static string KeyGt(string g, string t) => "gt\u0001" + g + "\u0001" + t;

    /// <summary>Sequential sum in input order (Python sum()).</summary>
    internal static double Sum(IEnumerable<double> v)
    {
        double s = 0.0;
        foreach (var x in v) s += x;
        return s;
    }
}
