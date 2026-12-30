using System.Text.Json;
using System.Text.Json.Serialization;

namespace LRN.CashForecast;

/// <summary>
/// Per-client configuration (client_config_example.json). Everything client-specific lives here; the
/// engine never changes. Map lookups ignore case.
/// </summary>
public sealed class LabForecastConfig
{
    [JsonPropertyName("client")] public string? Client { get; set; }

    /// <summary>Data date of the extract (yyyy-MM-dd). Blank = latest DOS or payment date in the data.</summary>
    [JsonPropertyName("as_of")] public string? AsOf { get; set; }

    /// <summary>Client claim status → OPEN / PAID / PARTIAL_PAID / ADJUSTED / PATIENT_RESP.</summary>
    [JsonPropertyName("status_map")] public Dictionary<string, string> StatusMap { get; set; } = new();

    /// <summary>Worklist status → NONE / DENIAL_WORKING / HARD_DENIAL / PATIENT_RESP / ON_HOLD / PAID_NOT_POSTED.</summary>
    [JsonPropertyName("work_status_map")] public Dictionary<string, string> WorkStatusMap { get; set; } = new();

    /// <summary>Payer name or raw payer type → insurance / self_pay / client_bill.</summary>
    [JsonPropertyName("payer_type_map")] public Dictionary<string, string> PayerTypeMap { get; set; } = new();

    /// <summary>Payer renames applied before grouping.</summary>
    [JsonPropertyName("payer_alias")] public Dictionary<string, string> PayerAlias { get; set; } = new();

    /// <summary>Overrides of <see cref="ForecastParams"/> by snake_case name.</summary>
    [JsonPropertyName("params")] public Dictionary<string, JsonElement> Params { get; set; } = new();

    // ---- LRN additions (not in the reference schema; the engine ignores them, the source repository uses them) ----

    /// <summary>Panel name → test category, used when the lab's PanelType is blank. Unmapped panels fall to "All".</summary>
    [JsonPropertyName("test_category_map")] public Dictionary<string, string> TestCategoryMap { get; set; } = new();

    /// <summary>
    /// Denial code (e.g. "CO-29", "PR-1") → work status, used when a claim is not in an AR Workbench queue.
    /// A denied open claim whose code is not listed is DENIAL_WORKING.
    /// </summary>
    [JsonPropertyName("denial_code_work_status")] public Dictionary<string, string> DenialCodeWorkStatus { get; set; } = new();

    /// <summary>
    /// How each claim's expected amount is found (Forecasting Model Clarifications, 2026-12-24).
    /// <see cref="ExpectedHistoricalMode"/> (blank = this): per CPT, the most frequent paid amount per unit in
    /// the lab's own paid lines for the claim's payer and panel, × units, summed over the claim's lines; with
    /// too few paid lines it falls back to payer + CPT, then CPT, then the fee schedule.
    /// <see cref="ExpectedFeeSchedule"/>: fee-schedule rate × units only.
    /// </summary>
    [JsonPropertyName("expected_amount_method"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ExpectedAmountMethod { get; set; }

    /// <summary>Paid lines a payer + panel + CPT (or payer + CPT, or CPT) needs before its mode is used. Blank = 5.</summary>
    [JsonPropertyName("expected_mode_min_paid_lines"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? ExpectedModeMinPaidLines { get; set; }

    public const string ExpectedHistoricalMode = "historical_mode";
    public const string ExpectedFeeSchedule = "fee_schedule";
    /// <summary>
    /// "Update Expected Payment Calculation" (2026-12-24): per payer group + CPT, the most frequent paid amount
    /// per unit in the last <see cref="LookbackWeeksOrDefault"/> weeks; fewer than <see cref="MinPaymentsOrDefault"/>
    /// payments → the same CPT under "Other Payers"; fewer there too → no expected payment (flagged).
    /// The fee schedule is not used. See <see cref="Source.PayerGroupModes"/>.
    /// </summary>
    public const string ExpectedPayerGroupMode = "payer_group_mode";
    /// <summary>
    /// The reporting team's PNC method (PNC_Forecast_Parameters_Validation, 2026-12-23): per forecast payer group
    /// (the engine's own groups: a payer with min_claims_own_pattern history claims, else "All other paying
    /// payers") + panel + CPT, the most frequent line payment (not per unit) on paid lines whose claim DOS is in the
    /// last <see cref="LookbackMonthsOrDefault"/> months and whose check date is on or before the as-of date. Tie:
    /// the higher amount. No payment: 0 for the line. Written-off claims keep their amount (they stay in the payment
    /// history) and are excluded from the forecast. See <see cref="Source.GroupPanelModes"/>.
    /// </summary>
    public const string ExpectedGroupPanelMode = "group_panel_mode";
    public static readonly IReadOnlyList<string> ExpectedAmountMethods = [ExpectedHistoricalMode, ExpectedFeeSchedule, ExpectedPayerGroupMode, ExpectedGroupPanelMode];
    public const int DefaultModeMinPaidLines = 5;
    public const int DefaultLookbackMonths = 9;

    // ---- group_panel_mode and the reporting team's collectability rules (all optional; blank = off).

    /// <summary>Months of paid lines (by claim DOS, counted back from the as-of date) group_panel_mode learns from. Blank = 9.</summary>
    [JsonPropertyName("lookback_months"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? LookbackMonths { get; set; }

    /// <summary>True: a claim with any WriteOffReason is written off (Not Collectible), whatever its Status.</summary>
    [JsonPropertyName("write_off_by_reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? WriteOffByReason { get; set; }

    /// <summary>
    /// Payers the lab is not credentialed with (after payer_alias, ignoring case): every unpaid claim is excluded
    /// ("Excluded: payer not credentialed"), their claims leave the payment history and new tests are forecast at $0.
    /// </summary>
    [JsonPropertyName("not_credentialed_payers"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? NotCredentialedPayers { get; set; }

    /// <summary>
    /// Work status from the claim's billing Status / ClaimStatus instead of the AR Workbench queue and denial codes:
    /// the first rule that matches wins; no match = NONE. Empty = off.
    /// </summary>
    [JsonPropertyName("work_status_rules"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<WorkStatusRule>? WorkStatusRules { get; set; }

    /// <summary>True: the test category (yield, run-rate) is the panel name, as the reporting team's yield by payer group + panel.</summary>
    [JsonPropertyName("test_category_from_panel"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? TestCategoryFromPanel { get; set; }

    [JsonIgnore] public int LookbackMonthsOrDefault => LookbackMonths is { } n && n >= 1 ? n : DefaultLookbackMonths;

    // ---- Admin > Forecasting Summary, tab 1 (per lab). Used by payer_group_mode; write-offs by every method.

    /// <summary>Weeks of paid lines the payer-group mode learns from (counted back from the as-of date). Blank = 15.</summary>
    [JsonPropertyName("lookback_weeks"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? LookbackWeeks { get; set; }

    /// <summary>The date that places a payment in the lookback: dos (default), ingested (claim load date) or received (not available yet).</summary>
    [JsonPropertyName("lookback_date"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? LookbackDate { get; set; }

    /// <summary>Payments a payer group + CPT needs in the lookback for its own amount. Blank = 20.</summary>
    [JsonPropertyName("min_payments"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? MinPayments { get; set; }

    /// <summary>
    /// Claim / line Status (or Claim Status) values meaning "written off: no further payment expected". Such
    /// claims get no expected payment and show their write-off reason. Matched ignoring case and outer spaces.
    /// </summary>
    [JsonPropertyName("write_off_statuses"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? WriteOffStatuses { get; set; }

    public const string LookbackDos = "dos";
    public const string LookbackIngested = "ingested";
    public const string LookbackReceived = "received";
    public static readonly IReadOnlyList<string> LookbackDates = [LookbackDos, LookbackIngested, LookbackReceived];
    public const int DefaultLookbackWeeks = 15;
    public const int DefaultMinPayments = 20;

    [JsonIgnore] public int LookbackWeeksOrDefault => LookbackWeeks is { } n && n >= 1 ? n : DefaultLookbackWeeks;
    [JsonIgnore] public int MinPaymentsOrDefault => MinPayments is { } n && n >= 1 ? n : DefaultMinPayments;
    [JsonIgnore] public string LookbackDateOrDefault =>
        string.IsNullOrWhiteSpace(LookbackDate) ? LookbackDos : LookbackDate.Trim().ToLowerInvariant();

    /// <summary>The expected-amount method, blank meaning historical_mode.</summary>
    [JsonIgnore]
    public string ExpectedAmountMethodOrDefault =>
        string.IsNullOrWhiteSpace(ExpectedAmountMethod) ? ExpectedHistoricalMode : ExpectedAmountMethod.Trim().ToLowerInvariant();

    [JsonIgnore]
    public int ModeMinPaidLines => ExpectedModeMinPaidLines is { } n && n >= 1 ? n : DefaultModeMinPaidLines;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    /// <summary>Parses a config. Map keys are matched ignoring case, as in the reference engine.</summary>
    public static LabForecastConfig Parse(string json)
    {
        var c = JsonSerializer.Deserialize<LabForecastConfig>(json, JsonOptions) ?? new LabForecastConfig();
        c.StatusMap ??= new(); c.WorkStatusMap ??= new(); c.PayerTypeMap ??= new(); c.PayerAlias ??= new();
        c.Params ??= new(); c.TestCategoryMap ??= new(); c.DenialCodeWorkStatus ??= new();
        return c;
    }

    /// <summary>
    /// Problems that would make the engine reject or misread this config: an as_of that is not a date,
    /// a map value outside the engine's vocabulary, an unknown or malformed parameter, the same key
    /// mapped twice with different case. Empty = valid.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!string.IsNullOrWhiteSpace(AsOf) && !(DateUtil.TryParse(AsOf, out var d) && d is not null))
            errors.Add($"as_of '{AsOf}' is not a date.");

        CheckValues("status_map", StatusMap, CashForecastConstants.Statuses, errors);
        CheckValues("work_status_map", WorkStatusMap, CashForecastConstants.WorkStatuses, errors);
        CheckValues("payer_type_map", PayerTypeMap, CashForecastConstants.PayerTypes, errors);
        CheckValues("denial_code_work_status", DenialCodeWorkStatus, CashForecastConstants.WorkStatuses, errors);
        CheckValues("payer_alias", PayerAlias, null, errors);
        CheckValues("test_category_map", TestCategoryMap, null, errors);
        if (!ExpectedAmountMethods.Contains(ExpectedAmountMethodOrDefault))
            errors.Add($"expected_amount_method '{ExpectedAmountMethod}' is not one of {string.Join(", ", ExpectedAmountMethods)}.");
        if (ExpectedModeMinPaidLines is < 1)
            errors.Add("expected_mode_min_paid_lines must be 1 or more.");
        if (LookbackWeeks is < 1 or > 520) errors.Add("lookback_weeks must be 1 to 520.");
        if (MinPayments is < 1) errors.Add("min_payments must be 1 or more.");
        if (!LookbackDates.Contains(LookbackDateOrDefault))
            errors.Add($"lookback_date '{LookbackDate}' is not one of {string.Join(", ", LookbackDates)}.");
        else if (LookbackDateOrDefault == LookbackReceived)
            errors.Add("lookback_date 'received' is not available yet (the date received is in the LIMS master, which the forecast does not read). Use dos or ingested.");
        if (WriteOffStatuses?.Any(string.IsNullOrWhiteSpace) == true) errors.Add("write_off_statuses: blank value.");
        if (LookbackMonths is < 1 or > 120) errors.Add("lookback_months must be 1 to 120.");
        if (NotCredentialedPayers?.Any(string.IsNullOrWhiteSpace) == true) errors.Add("not_credentialed_payers: blank value.");
        foreach (var (rule, i) in (WorkStatusRules ?? []).Select((r, i) => (r, i + 1)))
        {
            if (rule is null) { errors.Add($"work_status_rules #{i}: empty rule."); continue; }
            if (!WorkStatusRule.Fields.Contains(rule.FieldOrDefault))
                errors.Add($"work_status_rules #{i}: field '{rule.Field}' is not one of {string.Join(", ", WorkStatusRule.Fields)}.");
            if (!WorkStatusRule.Matches.Contains(rule.MatchOrDefault))
                errors.Add($"work_status_rules #{i}: match '{rule.Match}' is not one of {string.Join(", ", WorkStatusRule.Matches)}.");
            if (string.IsNullOrWhiteSpace(rule.Value)) errors.Add($"work_status_rules #{i}: no value.");
            if (!CashForecastConstants.WorkStatuses.Contains(rule.WorkStatus ?? ""))
                errors.Add($"work_status_rules #{i}: work_status '{rule.WorkStatus}' is not one of {string.Join(", ", CashForecastConstants.WorkStatuses)}.");
        }

        foreach (var name in Params.Keys)
            if (!ForecastParams.Names.Contains(name))
                errors.Add($"params: unknown parameter '{name}'.");
        try { ResolveParams(); }
        catch (FormatException ex) { errors.Add($"params: {ex.Message}"); }
        return errors;
    }

    private static void CheckValues(string map, Dictionary<string, string> values, IReadOnlyList<string>? allowed, List<string> errors)
    {
        // The standardiser lower-cases keys and matches them against the trimmed raw value, and uses the
        // value as written: a padded key never matches and "paid" is not "PAID".
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            if (string.IsNullOrWhiteSpace(key)) errors.Add($"{map}: blank key.");
            else if (key != key.Trim()) errors.Add($"{map}: '{key}' has leading or trailing spaces.");
            else if (!seen.Add(key)) errors.Add($"{map}: '{key}' is listed more than once (keys ignore case).");
            if (string.IsNullOrWhiteSpace(value)) errors.Add($"{map}: '{key}' has no value.");
            else if (allowed is not null && !allowed.Contains(value))
                errors.Add($"{map}: '{key}' → '{value}' is not one of {string.Join(", ", allowed)}.");
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>The configured as-of date, or null when blank.</summary>
    public DateOnly? AsOfDate() =>
        string.IsNullOrWhiteSpace(AsOf) ? null
        : DateUtil.TryParse(AsOf, out var d) && d is not null ? d
        : throw new FormatException($"as_of '{AsOf}' is not a date.");

    /// <summary>Default parameters with this configuration's overrides applied.</summary>
    public ForecastParams ResolveParams() => new ForecastParams().With(Params);

    /// <summary>The not-credentialed payers, lower case, for matching (empty when none).</summary>
    [JsonIgnore]
    public IReadOnlySet<string> NotCredentialedKeys =>
        new HashSet<string>((NotCredentialedPayers ?? []).Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => DateUtil.CollapseSpaces(p).ToLowerInvariant()), StringComparer.Ordinal);
}

/// <summary>
/// One work_status_rules entry: when the claim's <see cref="Field"/> (status = the billing Status column, claim_status
/// = ClaimStatus) <see cref="Match"/>es <see cref="Value"/> (ignoring case and outer spaces), its work status is
/// <see cref="WorkStatus"/>.
/// </summary>
public sealed class WorkStatusRule
{
    [JsonPropertyName("field")] public string? Field { get; set; }
    [JsonPropertyName("match")] public string? Match { get; set; }
    [JsonPropertyName("value")] public string? Value { get; set; }
    [JsonPropertyName("work_status")] public string? WorkStatus { get; set; }

    public const string FieldStatus = "status";
    public const string FieldClaimStatus = "claim_status";
    public static readonly IReadOnlyList<string> Fields = [FieldStatus, FieldClaimStatus];
    public const string MatchEquals = "equals";
    public const string MatchStartsWith = "starts_with";
    public const string MatchContains = "contains";
    public static readonly IReadOnlyList<string> Matches = [MatchEquals, MatchStartsWith, MatchContains];

    [JsonIgnore] public string FieldOrDefault => string.IsNullOrWhiteSpace(Field) ? FieldStatus : Field.Trim().ToLowerInvariant();
    [JsonIgnore] public string MatchOrDefault => string.IsNullOrWhiteSpace(Match) ? MatchEquals : Match.Trim().ToLowerInvariant();

    /// <summary>True when <paramref name="status"/> / <paramref name="claimStatus"/> satisfy the rule.</summary>
    public bool IsMatch(string? status, string? claimStatus)
    {
        var text = DateUtil.CollapseSpaces(FieldOrDefault == FieldClaimStatus ? claimStatus : status);
        var v = DateUtil.CollapseSpaces(Value);
        if (text.Length == 0 || v.Length == 0) return false;
        return MatchOrDefault switch
        {
            MatchStartsWith => text.StartsWith(v, StringComparison.OrdinalIgnoreCase),
            MatchContains => text.Contains(v, StringComparison.OrdinalIgnoreCase),
            _ => text.Equals(v, StringComparison.OrdinalIgnoreCase),
        };
    }
}
