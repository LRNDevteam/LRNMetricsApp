namespace LRN.CashForecast.Source;

/// <summary>Where a line's expected amount came from under expected_amount_method = historical_mode (most specific first).</summary>
public enum ExpectedSource { PayerPanel = 0, Payer = 1, Cpt = 2, FeeSchedule = 3, PayerGroup = 4, OtherPayers = 5 }

/// <summary>A line's expected amount per unit and the level it was found at.</summary>
public readonly record struct PaidMode(double PerUnit, ExpectedSource Source, int PaidLines);

/// <summary>
/// The historical expected amount (Forecasting Model Clarifications, 2026-12-24): "derived from the historical
/// data for the respective payer group and panel. Get the expected amount by CPT … use mode (the amount paid
/// most number of frequency)".
/// <list type="bullet">
/// <item>History = every line with an insurance payment above 0 whose claim is in the extract. The amount is the
/// line's payment per unit, to the cent (a line of 2 units paid $70 counts as $35.00), so the mode is per unit and
/// a line's expected amount is the mode × its units.</item>
/// <item>Levels: the claim's payer (after payer_alias, ignoring case) + panel + CPT; then payer + CPT; then CPT
/// over all payers. A level is used when it has at least expected_mode_min_paid_lines paid lines; otherwise the
/// next. With no level, the fee schedule; with no rate either, the line is unpriced (0). The payer stands in for
/// the forecast's payer group: small payers fall through to the all-payer CPT level, as the engine pools them.</item>
/// <item>Ties: the higher amount (a full contracted payment over a partial one).</item>
/// <item>The history is the whole extract, not only claims paid before the as-of date: a back-test sees
/// amounts paid later. The effect is small (an amount per CPT, not timing) and is noted on the plan.</item>
/// </list>
/// </summary>
public sealed class PaidModes
{
    private readonly Dictionary<string, Tally> _byPayerPanel = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Tally> _byPayer = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Tally> _byCpt = new(StringComparer.Ordinal);
    private readonly string[] _payerKey;
    private readonly string[] _panelKey;
    private readonly int _min;

    private PaidModes(string[] payerKey, string[] panelKey, int min)
    {
        _payerKey = payerKey;
        _panelKey = panelKey;
        _min = min;
    }

    /// <param name="lines">All lines of the extract.</param>
    /// <param name="claims">The kept claims (first row per ClaimID).</param>
    /// <param name="index">ClaimID → position in <paramref name="claims"/>.</param>
    public static PaidModes Build(IReadOnlyList<SourceLine> lines, IReadOnlyList<SourceClaim> claims,
        IReadOnlyDictionary<string, int> index, LabForecastConfig cfg)
    {
        var alias = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in cfg.PayerAlias) alias[k.ToLowerInvariant()] = v;
        var payerKey = new string[claims.Count];
        var panelKey = new string[claims.Count];
        for (int i = 0; i < claims.Count; i++)
        {
            var c = claims[i];
            var payer = DateUtil.CollapseSpaces(c.PayerName);
            if (payer.Length == 0) payer = DateUtil.CollapseSpaces(c.PayerNameRaw);
            if (payer.Length > 0) payer = alias.GetValueOrDefault(payer.ToLowerInvariant(), payer);
            payerKey[i] = payer.ToLowerInvariant();
            panelKey[i] = DateUtil.CollapseSpaces(c.PanelName).ToLowerInvariant();
        }

        var m = new PaidModes(payerKey, panelKey, cfg.ModeMinPaidLines);
        foreach (var l in lines)
        {
            var id = l.ClaimId?.Trim() ?? "";
            if (!index.TryGetValue(id, out var ci)) continue;
            var cpt = DateUtil.CollapseSpaces(l.CptCode).ToUpperInvariant();
            if (cpt.Length == 0) continue;
            if (SourceMapper.Money(l.InsurancePayment) is not { } paid || paid <= 0) continue;
            double units = SourceMapper.Money(l.Units) is { } u && u != 0 ? u : 1.0;
            long cents = (long)Math.Round(paid / units * 100, MidpointRounding.AwayFromZero);
            if (cents <= 0) continue;
            Add(m._byCpt, cpt, cents);
            if (payerKey[ci].Length == 0) continue;
            Add(m._byPayer, PayerKey(payerKey[ci], cpt), cents);
            Add(m._byPayerPanel, PayerPanelKey(payerKey[ci], panelKey[ci], cpt), cents);
        }
        return m;
    }

    /// <summary>The expected amount per unit for a line of <paramref name="cpt"/> on claim number <paramref name="claim"/>, or null (use the fee schedule).</summary>
    public PaidMode? Find(int claim, string cpt)
    {
        var payer = _payerKey[claim];
        if (payer.Length > 0)
        {
            if (Mode(_byPayerPanel, PayerPanelKey(payer, _panelKey[claim], cpt), ExpectedSource.PayerPanel) is { } a) return a;
            if (Mode(_byPayer, PayerKey(payer, cpt), ExpectedSource.Payer) is { } b) return b;
        }
        return Mode(_byCpt, cpt, ExpectedSource.Cpt);
    }

    private PaidMode? Mode(Dictionary<string, Tally> d, string key, ExpectedSource source) =>
        d.TryGetValue(key, out var t) && t.Total >= _min ? new PaidMode(t.ModeCents / 100.0, source, t.Total) : null;

    private static string PayerKey(string payer, string cpt) => payer + "\u0001" + cpt;
    private static string PayerPanelKey(string payer, string panel, string cpt) => payer + "\u0001" + panel + "\u0001" + cpt;

    private static void Add(Dictionary<string, Tally> d, string key, long cents)
    {
        if (!d.TryGetValue(key, out var t)) d[key] = t = new Tally();
        t.Add(cents);
    }

    private sealed class Tally
    {
        private readonly Dictionary<long, int> _n = new();
        private long? _mode;
        public int Total { get; private set; }

        public void Add(long cents)
        {
            _n[cents] = _n.GetValueOrDefault(cents) + 1;
            Total++;
            _mode = null;
        }

        /// <summary>The most frequent amount; ties go to the higher amount.</summary>
        public long ModeCents => _mode ??= _n.OrderByDescending(kv => kv.Value).ThenByDescending(kv => kv.Key).First().Key;
    }
}
