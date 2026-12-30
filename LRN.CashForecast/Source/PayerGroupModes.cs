namespace LRN.CashForecast.Source;

/// <summary>
/// expected_amount_method = payer_group_mode ("Update Expected Payment Calculation", 2026-12-24).
/// <list type="bullet">
/// <item>History: every line with an insurance payment above 0 (written-off claims included) whose claim's
/// lookback date (DOS, or the date the claim was loaded) is in the <c>lookback_weeks</c> weeks ending on the
/// as-of date: after as-of − 7 × weeks, up to and including as-of.</item>
/// <item>Amount: the payment per unit to the cent (2 units paid $200 counts as $100), so a line's expected
/// payment is the amount × its units.</item>
/// <item>Per payer group + CPT, the most frequent amount (not the highest): $100 paid 25 times beats $150 paid
/// 15 times. A tie goes to the amount paid most recently (payment posted date, else the claim's check
/// date); a tie on that too to the higher amount.</item>
/// <item>A payer group + CPT needs <c>min_payments</c> payments; with fewer, the same CPT under
/// <see cref="PayerGroupMap.OtherPayers"/>; with fewer there too, no expected payment. Never an all-payer amount,
/// never the fee schedule.</item>
/// </list>
/// </summary>
public sealed class PayerGroupModes
{
    private readonly Dictionary<(string Group, string Cpt), Tally> _tallies = new();
    private readonly int _min;

    public DateOnly From { get; }
    public DateOnly To { get; }
    public int PaymentsInWindow { get; private set; }

    private PayerGroupModes(int min, DateOnly from, DateOnly to)
    {
        _min = min;
        From = from;
        To = to;
    }

    /// <param name="claimGroup">Payer group per kept claim.</param>
    /// <param name="claimLookbackDate">Lookback date per kept claim (null = outside every window).</param>
    /// <param name="claimCheckDate">Claim check date per kept claim (tie-break when a line has no posted date).</param>
    public static PayerGroupModes Build(IReadOnlyList<SourceLine> lines, IReadOnlyDictionary<string, int> index,
        string[] claimGroup, DateOnly?[] claimLookbackDate, DateOnly?[] claimCheckDate, DateOnly asOf, int weeks, int minPayments)
    {
        var m = new PayerGroupModes(minPayments, asOf.AddDays(-7 * weeks), asOf);
        foreach (var l in lines)
        {
            var id = l.ClaimId?.Trim() ?? "";
            if (!index.TryGetValue(id, out var ci)) continue;
            if (claimLookbackDate[ci] is not { } d || d <= m.From || d > m.To) continue;
            var cpt = DateUtil.CollapseSpaces(l.CptCode).ToUpperInvariant();
            if (cpt.Length == 0) continue;
            if (SourceMapper.Money(l.InsurancePayment) is not { } paid || paid <= 0) continue;
            double units = SourceMapper.Money(l.Units) is { } u && u != 0 ? u : 1.0;
            long cents = (long)Math.Round(paid / units * 100, MidpointRounding.AwayFromZero);
            if (cents <= 0) continue;
            var posted = ParseDate(l.PaymentPostedDate) ?? claimCheckDate[ci];
            var key = (claimGroup[ci], cpt);
            if (!m._tallies.TryGetValue(key, out var t)) m._tallies[key] = t = new Tally();
            t.Add(cents, posted);
            m.PaymentsInWindow++;
        }
        return m;
    }

    /// <summary>The expected payment per unit for <paramref name="cpt"/> under <paramref name="group"/>, or null (no expected payment).</summary>
    public PaidMode? Find(string group, string cpt)
    {
        if (_tallies.TryGetValue((group, cpt), out var own) && own.Total >= _min)
            return new PaidMode(own.ModeCents / 100.0, group == PayerGroupMap.OtherPayers ? ExpectedSource.OtherPayers : ExpectedSource.PayerGroup, own.Total);
        if (group != PayerGroupMap.OtherPayers && _tallies.TryGetValue((PayerGroupMap.OtherPayers, cpt), out var other) && other.Total >= _min)
            return new PaidMode(other.ModeCents / 100.0, ExpectedSource.OtherPayers, other.Total);
        return null;
    }

    /// <summary>Payments in the window for a payer group + CPT (0 when none).</summary>
    public int Payments(string group, string cpt) => _tallies.TryGetValue((group, cpt), out var t) ? t.Total : 0;

    /// <summary>Each payer group + CPT with its payments, amount (null below the minimum) and how often that amount was paid.</summary>
    public IEnumerable<(string Group, string Cpt, int Payments, double? Amount, int AmountCount)> Rows() =>
        _tallies.Select(kv => (kv.Key.Group, kv.Key.Cpt, kv.Value.Total,
            kv.Value.Total >= _min ? kv.Value.ModeCents / 100.0 : (double?)null, kv.Value.ModeCount));

    internal static DateOnly? ParseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var iso = SourceMapper.Date(raw, "", new SourceMapper.Counter());
        return DateUtil.TryParse(iso, out var d) ? d : null;
    }

    private sealed class Tally
    {
        private readonly Dictionary<long, (int N, DateOnly? Latest)> _n = new();
        private long? _mode;
        public int Total { get; private set; }

        public void Add(long cents, DateOnly? posted)
        {
            var (n, latest) = _n.GetValueOrDefault(cents);
            _n[cents] = (n + 1, latest is null || (posted is not null && posted > latest) ? posted ?? latest : latest);
            Total++;
            _mode = null;
        }

        /// <summary>Most frequent amount; tie → most recently paid; tie → higher amount.</summary>
        public long ModeCents => _mode ??= _n
            .OrderByDescending(kv => kv.Value.N)
            .ThenByDescending(kv => kv.Value.Latest ?? DateOnly.MinValue)
            .ThenByDescending(kv => kv.Key)
            .First().Key;

        public int ModeCount => _n[ModeCents].N;
    }
}
