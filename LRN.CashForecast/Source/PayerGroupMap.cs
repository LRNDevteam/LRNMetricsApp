namespace LRN.CashForecast.Source;

/// <summary>
/// Payer name → payer group, shared by all labs (LRNMaster.dbo.CashForecastPayerGroupMember). A payer that is
/// not listed belongs to <see cref="OtherPayers"/>. Names are matched by <see cref="Key"/>, which must stay the
/// same as LRNMaster.dbo.fn_CashForecastPayerKey: upper case, every character other than A–Z and 0–9 a
/// space, spaces collapsed, trimmed ("Aetna - FL (PPO)" → "AETNA FL PPO").
/// </summary>
public sealed class PayerGroupMap
{
    public const string OtherPayers = "Other Payers";

    private readonly Dictionary<string, string> _byKey;

    /// <param name="members">Payer key or name → group name.</param>
    /// <param name="version">Changes whenever a grouping changes (cache key).</param>
    public PayerGroupMap(IEnumerable<KeyValuePair<string, string>> members, string version = "")
    {
        _byKey = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, group) in members)
        {
            var k = Key(name);
            if (k.Length > 0 && !string.IsNullOrWhiteSpace(group)) _byKey[k] = group.Trim();
        }
        Version = version;
    }

    public static readonly PayerGroupMap Empty = new([], "empty");

    public string Version { get; }
    public int Count => _byKey.Count;

    /// <summary>The payer's group; <see cref="OtherPayers"/> when the payer is not grouped.</summary>
    public string GroupOf(string? payerName) =>
        _byKey.TryGetValue(Key(payerName), out var g) ? g : OtherPayers;

    public bool Contains(string? payerName) => _byKey.ContainsKey(Key(payerName));

    /// <summary>The matching key of a payer name (same as SQL dbo.fn_CashForecastPayerKey).</summary>
    public static string Key(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var sb = new System.Text.StringBuilder(name.Length);
        bool space = false;
        foreach (var c in name)
        {
            // ASCII only, so SQL (which folds by code point too) gives exactly the same key.
            var ch = c is >= 'a' and <= 'z' ? (char)(c - 32) : c;
            bool keep = ch is >= 'A' and <= 'Z' or >= '0' and <= '9';
            if (keep) { if (space && sb.Length > 0) sb.Append(' '); sb.Append(ch); space = false; }
            else space = true;
        }
        return sb.ToString();
    }
}
