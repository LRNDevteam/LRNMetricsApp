using static LRN.CashForecast.CashForecastConstants;

namespace LRN.CashForecast.Source;

/// <summary>How a raw value is handled under the current configuration.</summary>
public enum MappingState
{
    /// <summary>The configuration maps it.</summary>
    Mapped,
    /// <summary>Not in the map but already a standard value (e.g. a status written "PAID"), or blank where blank has a rule.</summary>
    Standard,
    /// <summary>Not mapped: the engine applies its fallback and counts it.</summary>
    Unmapped,
    /// <summary>A map entry for a value that is not in the lab's current data (kept, shown so nothing is lost).</summary>
    NotInData,
}

/// <param name="RawValue">The value as found in the data (or the map key, for NotInData).</param>
/// <param name="Claims">Claims carrying it (for denial codes: claims whose work status came from that code).</param>
/// <param name="MappedTo">The configured value, when there is one.</param>
/// <param name="MapKey">The key a mapping for this row is stored under in the config (null = cannot be mapped).</param>
/// <param name="Effective">What the engine uses for these claims.</param>
/// <param name="Note">Extra explanation, e.g. which key matched.</param>
public sealed record MappingRow(string RawValue, int Claims, string? MappedTo, string? MapKey, MappingState State, string Effective, string? Note);

/// <param name="Key">The config key: status_map, payer_type_map, work_status_map, denial_code_work_status, test_category_map, payer_alias.</param>
/// <param name="Allowed">The values a row can be mapped to; empty = free text.</param>
/// <param name="Suggestions">Free-text sections: values to offer (e.g. test categories found in the data, payer names).</param>
/// <param name="UnmappedMeans">What the engine does with an unmapped value.</param>
public sealed record MappingSection(
    string Key, string Title, IReadOnlyList<string> Allowed, IReadOnlyList<string> Suggestions,
    IReadOnlyList<MappingRow> Rows, int UnmappedValues, int UnmappedClaims, string UnmappedMeans);

/// <summary>A forecast run on the lab's data with the configuration being edited.</summary>
public sealed record ForecastPreview(
    DateOnly AsOf, bool AsOfFromData, double Total13w, double Next4w, double OpenClaims, double RecentNotBilled, double NewBillings,
    int ClaimsInForecast, IReadOnlyList<ForecastClassTotal> Classes, IReadOnlyList<NonPayingPayer> NonPayingPayers,
    int ClaimsInHistory, int PaidWithoutPaymentDate, int PaidClaims);

public sealed record MappingReviewResult(
    IReadOnlyList<MappingSection> Sections,
    IReadOnlyDictionary<string, int> ClaimIssues,
    IReadOnlyDictionary<string, int> LineIssues,
    IReadOnlyList<SourceCheck> Checks,
    SourceProfile Profile,
    bool IsArwbLab,
    ForecastPreview? Preview,
    string? PreviewError,
    IReadOnlyList<string> ConfigErrors)
{
    /// <summary>
    /// The onboarding gate (spec: "bring every unmapped count to 0"): the engine's own unmapped status,
    /// unmapped work_status and unknown payer_type counts. Taken from the engine, not the rows, because a
    /// payer-name entry in payer_type_map covers some claims of a raw type and not others.
    /// </summary>
    public int UnmappedTotal =>
        ClaimIssues.GetValueOrDefault(Standardiser.IssueUnmappedStatus)
        + ClaimIssues.GetValueOrDefault(Standardiser.IssueUnmappedWorkStatus)
        + ClaimIssues.GetValueOrDefault(Standardiser.IssueUnknownPayerType);
}

/// <summary>
/// Builds the config screen's review of a lab: every raw value per map with its mapping and what the
/// engine does with it (the same rules as <see cref="Standardiser"/>), the engine's issue counts, the
/// source data checks, and a forecast run with the configuration as it stands.
/// </summary>
public static class MappingReview
{
    public const string StatusMap = "status_map", PayerTypeMap = "payer_type_map", WorkStatusMap = "work_status_map",
        DenialCodeMap = "denial_code_work_status", TestCategoryMap = "test_category_map", PayerAlias = "payer_alias";

    public static MappingReviewResult Build(SourceLoad load, LabForecastConfig cfg, bool runPreview = true)
    {
        var errors = cfg.Validate();
        var std = Standardiser.Standardise(load.ClaimRows, cfg);
        var lines = Standardiser.StandardiseLines(load.LineRows, std.Claims);
        var p = load.Profile;

        var sections = new List<MappingSection>
        {
            StatusSection(p, cfg),
            WorkStatusSection(p, cfg),
            PayerTypeSection(p, cfg),
            DenialSection(p, cfg),
            CategorySection(p, cfg),
            AliasSection(p, cfg),
        };

        ForecastPreview? preview = null;
        string? previewError = null;
        if (runPreview)
        {
            if (errors.Count > 0) previewError = "Fix the configuration errors to see a forecast.";
            else if (std.Claims.Count == 0) previewError = "No claims could be read.";
            else
            {
                var fromData = cfg.AsOfDate() is null;
                var asOf = cfg.AsOfDate() ?? ForecastEngine.LastDataDate(std.Claims, DateOnly.FromDateTime(DateTime.Today));
                var r = ForecastEngine.Run(std.Claims, asOf, cfg.ResolveParams());
                var inForecast = r.OpenClaimClasses.FirstOrDefault(c => c.ForecastClass == Classes[ClassInForecast]);
                preview = new ForecastPreview(asOf, fromData, r.Totals.Total, r.Weekly.Take(4).Sum(w => w.Total),
                    r.Weekly.Sum(w => w.OpenClaims + w.DenialsWorking + w.PaidNotPosted), r.Weekly.Sum(w => w.RecentNotBilled),
                    r.Weekly.Sum(w => w.NewBillings), inForecast?.Claims ?? 0, r.OpenClaimClasses, r.NonpayingPayers,
                    r.ClaimsInHistory, std.Issues.GetValueOrDefault(Standardiser.IssuePaidNoDate), std.Claims.Count(c => c.InsPaid > 0));
            }
        }

        return new MappingReviewResult(sections, std.Issues, lines.Issues, load.Checks, p, load.IsArwbLab, preview, previewError, errors);
    }

    // ------------------------------------------------------------------ sections

    private static MappingSection StatusSection(SourceProfile p, LabForecastConfig cfg)
    {
        var map = Lookup(cfg.StatusMap);
        var rows = new List<MappingRow>();
        foreach (var (raw, n) in p.Statuses)
        {
            if (raw == NotSet) { rows.Add(new(raw, n, null, null, MappingState.Unmapped, "OPEN", "Blank status: cannot be mapped; fix it in the source data.")); continue; }
            if (map.TryGetValue(raw.ToLowerInvariant(), out var m)) rows.Add(new(raw, n, m.Value, raw, MappingState.Mapped, m.Value, Matched(raw, m.Key)));
            else if (Statuses.Contains(raw.ToUpperInvariant())) rows.Add(new(raw, n, null, raw, MappingState.Standard, raw.ToUpperInvariant(), null));
            else rows.Add(new(raw, n, null, raw, MappingState.Unmapped, "OPEN", null));
        }
        AddNotInData(rows, cfg.StatusMap, p.Statuses.Keys);
        return Section(StatusMap, "Claim status", Statuses, [], rows, "treated as OPEN");
    }

    private static MappingSection WorkStatusSection(SourceProfile p, LabForecastConfig cfg)
    {
        var map = Lookup(cfg.WorkStatusMap);
        var rows = new List<MappingRow>();
        foreach (var (raw, n) in p.ArwbQueues)
        {
            if (map.TryGetValue(raw.ToLowerInvariant(), out var m)) rows.Add(new(raw, n, m.Value, raw, MappingState.Mapped, m.Value, Matched(raw, m.Key)));
            else rows.Add(new(raw, n, null, raw, MappingState.Unmapped, "NONE", null));
        }
        AddNotInData(rows, cfg.WorkStatusMap, p.ArwbQueues.Keys);
        return Section(WorkStatusMap, "AR Workbench queue â†’ work status", WorkStatuses, [], rows, "treated as NONE (normal forecast)");
    }

    private static MappingSection PayerTypeSection(SourceProfile p, LabForecastConfig cfg)
    {
        var map = Lookup(cfg.PayerTypeMap);
        var rows = new List<MappingRow>();
        foreach (var (raw, n) in p.PayerTypes)
        {
            if (raw == NotSet) { rows.Add(new(raw, n, null, null, MappingState.Standard, "insurance", "Blank payer type = insurance.")); continue; }
            if (map.TryGetValue(raw.ToLowerInvariant(), out var m)) rows.Add(new(raw, n, m.Value, raw, MappingState.Mapped, m.Value, Matched(raw, m.Key)));
            else if (CashForecastConstants.PayerTypes.Contains(raw.ToLowerInvariant())) rows.Add(new(raw, n, null, raw, MappingState.Standard, raw.ToLowerInvariant(), null));
            else rows.Add(new(raw, n, null, raw, MappingState.Unmapped, "insurance", null));
        }
        // Keys that are payer names (the spec allows a payer name or a raw type) are kept as their own rows.
        var payers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, n) in p.Payers) payers[name] = payers.GetValueOrDefault(name) + n;
        var seen = new HashSet<string>(p.PayerTypes.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in cfg.PayerTypeMap)
        {
            if (seen.Contains(k)) continue;
            rows.Add(payers.TryGetValue(k, out var n)
                ? new(k, n, v, k, MappingState.Mapped, v, "Payer name: applies to this payer whatever its payer type.")
                : new(k, 0, v, k, MappingState.NotInData, v, "Not in the current data."));
        }
        return Section(PayerTypeMap, "Payer type (financial class, or a payer name)", CashForecastConstants.PayerTypes,
            p.Payers.Keys.Take(500).ToList(), rows, "unknown payer type, treated as insurance");
    }

    private static MappingSection DenialSection(SourceProfile p, LabForecastConfig cfg)
    {
        var lookup = DenialCodes.BuildLookup(cfg.DenialCodeWorkStatus);
        var keyByFull = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var k in cfg.DenialCodeWorkStatus.Keys)
            if (DenialCodes.Normalize(k) is { } np) keyByFull[np.Full] = k;
        var used = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<MappingRow>();
        foreach (var (raw, n) in p.DenialCodes)
        {
            if (DenialCodes.Normalize(raw) is not { } c) continue;
            if (lookup.TryGetValue(c.Full, out var v)) { used.Add(c.Full); rows.Add(new(raw, n, v, raw, MappingState.Mapped, v, Matched(raw, keyByFull[c.Full]))); }
            else if (c.Group is not null && lookup.TryGetValue(c.Code, out var bare))
            {
                used.Add(c.Code);
                rows.Add(new(raw, n, bare, raw, MappingState.Mapped, bare, $"Matched by the code alone ('{keyByFull[c.Code]}', any group)."));
            }
            else rows.Add(new(raw, n, null, raw, MappingState.Unmapped, "DENIAL_WORKING", null));
        }
        foreach (var (full, key) in keyByFull)
            if (!used.Contains(full)) rows.Add(new(key, 0, cfg.DenialCodeWorkStatus[key], key, MappingState.NotInData, cfg.DenialCodeWorkStatus[key], "Not on any claim outside an AR Workbench queue."));
        return Section(DenialCodeMap, "Denial code â†’ work status (claims not in an AR Workbench queue)", WorkStatuses, [], rows,
            "treated as DENIAL_WORKING (counted at the denials-being-worked share)");
    }

    private static MappingSection CategorySection(SourceProfile p, LabForecastConfig cfg)
    {
        var map = Lookup(cfg.TestCategoryMap, collapse: true);
        var rows = new List<MappingRow>();
        foreach (var (raw, n) in p.PanelsWithoutPanelType)
        {
            if (raw == NotSet) { rows.Add(new(raw, n, null, null, MappingState.Unmapped, DefaultTestCategory, "No panel name either.")); continue; }
            if (map.TryGetValue(raw.ToLowerInvariant(), out var m)) rows.Add(new(raw, n, m.Value, raw, MappingState.Mapped, m.Value, Matched(raw, m.Key)));
            else rows.Add(new(raw, n, null, raw, MappingState.Unmapped, DefaultTestCategory, null));
        }
        AddNotInData(rows, cfg.TestCategoryMap, p.PanelsWithoutPanelType.Keys);
        return Section(TestCategoryMap, "Panel â†’ test category (claims with a blank PanelType)", [], p.PanelTypes.Keys.ToList(), rows,
            "test category \"All\": yields are learned per payer only");
    }

    private static MappingSection AliasSection(SourceProfile p, LabForecastConfig cfg)
    {
        var payers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, n) in p.Payers) payers[name] = payers.GetValueOrDefault(name) + n;
        var rows = cfg.PayerAlias
            .Select(kv => payers.TryGetValue(kv.Key, out var n)
                ? new MappingRow(kv.Key, n, kv.Value, kv.Key, MappingState.Mapped, kv.Value, null)
                : new MappingRow(kv.Key, 0, kv.Value, kv.Key, MappingState.NotInData, kv.Value, "Not in the current data."))
            .ToList();
        return Section(PayerAlias, "Payer renames (applied before grouping)", [], p.Payers.Keys.Take(500).ToList(), rows, "");
    }

    // ------------------------------------------------------------------ helpers

    private static MappingSection Section(string key, string title, IReadOnlyList<string> allowed, IReadOnlyList<string> suggestions,
        List<MappingRow> rows, string unmappedMeans)
    {
        var unmapped = rows.Where(r => r.State == MappingState.Unmapped).ToList();
        return new MappingSection(key, title, allowed, suggestions, rows, unmapped.Count, unmapped.Sum(r => r.Claims), unmappedMeans);
    }

    /// <summary>Map keyed by lower-cased key (the standardiser's lookup), remembering the key as written.</summary>
    private static Dictionary<string, (string Key, string Value)> Lookup(Dictionary<string, string> map, bool collapse = false)
    {
        var d = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var (k, v) in map) d[(collapse ? DateUtil.CollapseSpaces(k) : k).ToLowerInvariant()] = (k, v);
        return d;
    }

    private static string? Matched(string raw, string key) => raw == key ? null : $"Matched by '{key}' (case ignored).";

    private static void AddNotInData(List<MappingRow> rows, Dictionary<string, string> map, IEnumerable<string> inData)
    {
        var seen = new HashSet<string>(inData, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in map)
            if (!seen.Contains(k)) rows.Add(new(k, 0, v, k, MappingState.NotInData, v, "Not in the current data."));
    }
}
