namespace LRN.CashForecast.Source;

/// <summary>A denial code split into its CARC group (CO / PR / PI / OA, or null) and the code itself.</summary>
public readonly record struct DenialCodeParts(string? Group, string Code)
{
    /// <summary>Group and code together ("PR1"), or the code alone when there is no group.</summary>
    public string Full => Group + Code;
    public override string ToString() => Group is null ? Code : $"{Group}-{Code}";
}

/// <summary>
/// Denial code parsing, the same rules as the AR Workbench (dbo.ARWB_tvf_SplitDenialCodes and
/// dbo.ARWB_tvf_NormalizeDenialCode) so a code means the same thing in both places:
/// split on , ; | / and line breaks (a space is not a delimiter: "CO 16" is one code); upper case;
/// spaces, hyphens, colons and tabs removed; a leading CO / PR / PI / OA is the group.
/// </summary>
public static class DenialCodes
{
    private static readonly char[] Delimiters = [',', ';', '|', '/', '\r', '\n'];
    private static readonly string[] Groups = ["CO", "PR", "PI", "OA"];

    /// <summary>Severity used when a claim carries several codes: the most severe mapped status wins.</summary>
    private static readonly string[] Severity = ["HARD_DENIAL", "PATIENT_RESP", "ON_HOLD", "PAID_NOT_POSTED", "DENIAL_WORKING", "NONE"];

    public static IReadOnlyList<DenialCodeParts> Split(string? list)
    {
        var result = new List<DenialCodeParts>();
        if (string.IsNullOrWhiteSpace(list)) return result;
        foreach (var item in list.Split(Delimiters))
            if (Normalize(item) is { } p) result.Add(p);
        return result;
    }

    public static DenialCodeParts? Normalize(string? raw)
    {
        var t = raw?.Trim();
        if (string.IsNullOrEmpty(t) || t.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return null;
        var v = t.ToUpperInvariant().Replace(" ", "").Replace("-", "").Replace(":", "").Replace("\t", "");
        if (v.Length > 2 && Array.IndexOf(Groups, v[..2]) >= 0) return new DenialCodeParts(v[..2], v[2..]);
        return v.Length == 0 ? null : new DenialCodeParts(null, v);
    }

    /// <summary>
    /// The config's denial_code_work_status keyed by normalized code. A key with a group ("PR-1")
    /// applies to that group only; a bare key ("204") applies to the code under any group.
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildLookup(IReadOnlyDictionary<string, string> map)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in map)
            if (Normalize(k) is { } p) d[p.Full] = v;
        return d;
    }

    /// <summary>
    /// The work status for a claim's denial codes: each code is looked up group-and-code first, then
    /// code alone; the most severe mapped status wins; an unmapped code counts as DENIAL_WORKING.
    /// Codes mapped to NONE are informational and ignored. Returns null when the claim has no codes.
    /// </summary>
    public static string? Resolve(IReadOnlyList<DenialCodeParts> codes, IReadOnlyDictionary<string, string> lookup, ICollection<DenialCodeParts>? unmapped = null)
    {
        if (codes.Count == 0) return null;
        int best = Severity.Length - 1;
        foreach (var c in codes)
        {
            string status;
            if (lookup.TryGetValue(c.Full, out var byFull)) status = byFull;
            else if (c.Group is not null && lookup.TryGetValue(c.Code, out var byCode)) status = byCode;
            else { status = "DENIAL_WORKING"; unmapped?.Add(c); }
            int i = Array.IndexOf(Severity, status);
            if (i >= 0 && i < best) best = i;
        }
        return Severity[best];
    }
}
