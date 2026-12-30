namespace LRN.CashForecast.Source;

/// <summary>
/// expected_amount_method = group_panel_mode: the PNC reporting team's expected amount
/// (PNC_Forecast_Parameters_Validation, CPT Mode and Definitions sheets, 2026-12-23).
/// <list type="bullet">
/// <item>Payer group = the forecast's own group: a payer (after payer_alias, ignoring case) with at least
/// min_claims_own_pattern claims in the payment history is its own group; other insurers share
/// <see cref="CashForecastConstants.Pooled"/>; self-pay and client bill are "Not insurance". The history is the
/// engine's: insurance claims billed by the as-of date, DOS from history_start (15 months), payer neither
/// not credentialed nor a payer that does not pay. The count is taken before the expected-amount test (the
/// engine's group_count = history), because the amount itself depends on the group.</item>
/// <item>A not-credentialed payer keeps its own group (its amounts are shown, never forecast).</item>
/// <item>Per payer group + panel + CPT: the most frequent line payment (the line's amount, not per unit) on lines
/// paid above 0 whose claim DOS is on or after as-of − lookback_months and whose check date (the line's, else the
/// claim's) is on or before the as-of date. Tie: the higher amount. No such payment: 0 for the line.</item>
/// <item>"Payers that do not pay" need the expected amount (paid ÷ expected), and the groups need that list: the
/// two are solved in turn until the list stops changing.</item>
/// </list>
/// </summary>
public sealed class GroupPanelModes
{
    public const string NotInsurance = "Not insurance";
    private const string PooledKey = "\u0001pooled";
    private const string NotInsuranceKey = "\u0001not insurance";

    /// <summary>What the pricing needs to know about one kept claim.</summary>
    public readonly record struct ClaimFacts(
        bool Valid, string PayerKey, string PayerName, bool Insurance, bool Submitted, DateOnly? Dos, DateOnly? Billed,
        double InsPaid, DateOnly? CheckDate, string PanelKey, bool NotCredentialed);

    private readonly ClaimFacts[] _claims;
    private readonly string[] _groupKey;
    private readonly Dictionary<(string Group, string Panel, string Cpt), Tally> _tallies = new();

    public DateOnly From { get; }
    public DateOnly AsOf { get; }
    /// <summary>Paid lines the amounts were learned from.</summary>
    public int PaymentsInWindow { get; private set; }
    /// <summary>Payers with their own group (display spelling).</summary>
    public IReadOnlyList<string> OwnGroups { get; private set; } = [];
    /// <summary>Payers that do not pay (display spelling), as the engine will find them.</summary>
    public IReadOnlyList<string> NonPaying { get; private set; } = [];
    /// <summary>Expected amount per kept claim (sum of its line amounts).</summary>
    public double[] ClaimExpected { get; private set; } = [];

    private GroupPanelModes(ClaimFacts[] claims, DateOnly from, DateOnly asOf)
    {
        _claims = claims;
        _groupKey = new string[claims.Length];
        From = from;
        AsOf = asOf;
    }

    public static GroupPanelModes Build(ClaimFacts[] claims, IReadOnlyList<SourceLine> lines, IReadOnlyDictionary<string, int> index,
        ForecastParams P, DateOnly asOf, int months)
    {
        var m = new GroupPanelModes(claims, DateUtil.AddMonths(asOf, -months), asOf);
        var histFrom = P.HistoryStart ?? DateUtil.AddMonths(asOf, -15);

        // The engine's billed history set H and each claim's age (aging_basis), per kept claim.
        int n = claims.Length;
        var inH = new bool[n];
        var age = new int[n];
        var paid = new bool[n];
        for (int i = 0; i < n; i++)
        {
            var c = claims[i];
            if (!c.Valid || c.Dos is not { } dos) continue;
            inH[i] = c.Insurance && c.Submitted && dos <= asOf && !(c.Billed is { } b && b > asOf);
            var from = P.AgeFromBilled && c.Billed is { } bd ? bd : dos;
            age[i] = DateUtil.Days(asOf, from);
            paid[i] = c.InsPaid > 0 && (c.CheckDate is null || c.CheckDate <= asOf);
        }

        // Line → claim, CPT and the payment that counts toward a mode (null = not a counted payment).
        var lineClaim = new int[lines.Count];
        var lineCpt = new string[lines.Count];
        var lineCents = new long?[lines.Count];
        for (int k = 0; k < lines.Count; k++)
        {
            var l = lines[k];
            lineClaim[k] = index.TryGetValue(l.ClaimId?.Trim() ?? "", out var ci) ? ci : -1;
            lineCpt[k] = DateUtil.CollapseSpaces(l.CptCode).ToUpperInvariant();
            if (lineClaim[k] < 0 || lineCpt[k].Length == 0) continue;
            var c = claims[ci];
            if (!c.Valid || c.Dos is not { } dos || dos < m.From) continue;
            if (SourceMapper.Money(l.InsurancePayment) is not { } amt || amt <= 0) continue;
            var check = PayerGroupModes.ParseDate(l.CheckDate) ?? c.CheckDate;
            if (check is null || check > asOf) continue;
            long cents = (long)Math.Round(amt * 100, MidpointRounding.AwayFromZero);
            if (cents > 0) lineCents[k] = cents;
        }

        // Payers that do not pay, first by the share of claims paid only (the money test needs the amounts).
        var nonpay = FindNonPaying(claims, inH, age, paid, null, P, ratesOnly: true);
        for (int round = 0; ; round++)
        {
            m.Assign(inH, histFrom, nonpay, P);
            m.Count(lineClaim, lineCpt, lineCents);
            m.Price(lines, lineClaim, lineCpt);
            var next = FindNonPaying(claims, inH, age, paid, m.ClaimExpected, P, ratesOnly: false);
            if (next.SetEquals(nonpay) || round >= 5) { nonpay = next; break; }
            nonpay = next;
        }
        m.NonPaying = nonpay.Select(k => claims.First(c => c.PayerKey == k).PayerName).OrderBy(x => x, StringComparer.Ordinal).ToList();
        return m;
    }

    /// <summary>The claim's payer group key → display name.</summary>
    public string GroupName(int claim) => _groupKey[claim] switch
    {
        PooledKey => CashForecastConstants.Pooled,
        NotInsuranceKey => NotInsurance,
        null => CashForecastConstants.Pooled,
        _ => _claims[claim].PayerName,
    };

    /// <summary>The expected amount of a line of <paramref name="cpt"/> on claim number <paramref name="claim"/>, or null (no payment to learn from: 0).</summary>
    public double? LineAmount(int claim, string cpt) =>
        _tallies.TryGetValue((_groupKey[claim] ?? PooledKey, _claims[claim].PanelKey, cpt), out var t) ? t.ModeCents / 100.0 : null;

    private void Assign(bool[] inH, DateOnly histFrom, HashSet<string> nonpay, ForecastParams P)
    {
        var cnt = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < _claims.Length; i++)
        {
            var c = _claims[i];
            if (inH[i] && c.Dos >= histFrom && !c.NotCredentialed && !nonpay.Contains(c.PayerKey))
                cnt[c.PayerKey] = cnt.GetValueOrDefault(c.PayerKey) + 1;
        }
        var own = cnt.Where(kv => kv.Value >= P.MinClaimsOwnPattern).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);   // payer key → first spelling seen
        for (int i = 0; i < _claims.Length; i++)
        {
            var c = _claims[i];
            _groupKey[i] = !c.Insurance ? NotInsuranceKey
                : c.PayerKey.Length > 0 && (own.Contains(c.PayerKey) || c.NotCredentialed) ? c.PayerKey
                : PooledKey;
            if (own.Contains(c.PayerKey) && c.Insurance) names.TryAdd(c.PayerKey, c.PayerName);
        }
        OwnGroups = names.Values.OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    private void Count(int[] lineClaim, string[] lineCpt, long?[] lineCents)
    {
        _tallies.Clear();
        PaymentsInWindow = 0;
        for (int k = 0; k < lineClaim.Length; k++)
        {
            if (lineCents[k] is not { } cents) continue;
            int ci = lineClaim[k];
            var key = (_groupKey[ci] ?? PooledKey, _claims[ci].PanelKey, lineCpt[k]);
            if (!_tallies.TryGetValue(key, out var t)) _tallies[key] = t = new Tally();
            t.Add(cents);
            PaymentsInWindow++;
        }
    }

    private void Price(IReadOnlyList<SourceLine> lines, int[] lineClaim, string[] lineCpt)
    {
        var e = new double[_claims.Length];
        for (int k = 0; k < lines.Count; k++)
        {
            int ci = lineClaim[k];
            if (ci < 0 || lineCpt[k].Length == 0) continue;
            if (LineAmount(ci, lineCpt[k]) is { } a) e[ci] += a;
        }
        ClaimExpected = e;
    }

    /// <summary>The engine's "payers that do not pay" rule on the billed claims aged nonpay_min_age_days or more.</summary>
    private static HashSet<string> FindNonPaying(ClaimFacts[] claims, bool[] inH, int[] age, bool[] paid, double[]? expected,
        ForecastParams P, bool ratesOnly)
    {
        var s = new Dictionary<string, (int N, double Ea, int Npd, double Paid)>(StringComparer.Ordinal);
        for (int i = 0; i < claims.Length; i++)
        {
            if (!inH[i] || age[i] < P.NonpayMinAgeDays) continue;
            var c = claims[i];
            var x = s.GetValueOrDefault(c.PayerKey);
            x.N += 1; x.Ea += expected?[i] ?? 0;
            if (paid[i]) { x.Npd += 1; x.Paid += c.InsPaid; }
            s[c.PayerKey] = x;
        }
        var outSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (p, x) in s)
        {
            double rate = (double)x.Npd / x.N, yl = x.Ea > 0 ? x.Paid / x.Ea : 0.0;
            if (x.N >= P.NonpayMinClaims && rate < P.NonpayMaxPaidRate && (ratesOnly || yl < P.NonpayMaxYield)) outSet.Add(p);
        }
        return outSet;
    }

    private sealed class Tally
    {
        private readonly Dictionary<long, int> _n = new();
        private long? _mode;

        public void Add(long cents)
        {
            _n[cents] = _n.GetValueOrDefault(cents) + 1;
            _mode = null;
        }

        /// <summary>The most frequent amount; ties go to the higher amount.</summary>
        public long ModeCents => _mode ??= _n.OrderByDescending(kv => kv.Value).ThenByDescending(kv => kv.Key).First().Key;
    }
}
