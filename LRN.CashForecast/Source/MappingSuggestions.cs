namespace LRN.CashForecast.Source;

/// <summary>
/// Proposed mappings for the values a review shows as unmapped. Only proposals: the config screen fills
/// them in for the admin to check before saving, and never overwrites a value that is already mapped.
/// </summary>
public static class MappingSuggestions
{
    /// <summary>
    /// AR Workbench queue (dbo.ARWB_ArQueue, 2_RUN_IN_EACH_LAB_DB_ARWB_Setup.sql) → work status. Only open
    /// claims use a work status, so the paid / closed queues map to NONE and the claim's status decides.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ArwbQueues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["submittedqa"] = "DENIAL_WORKING",
        ["statusverify"] = "DENIAL_WORKING",
        ["qarejected"] = "DENIAL_WORKING",
        ["autoadj"] = "HARD_DENIAL",
        ["autoadj_system"] = "HARD_DENIAL",
        ["autoadj_writeoff"] = "HARD_DENIAL",
        ["cipresponse"] = "DENIAL_WORKING",
        ["escalation"] = "ON_HOLD",                 // waiting on the client (CIP)
        ["refollowup"] = "DENIAL_WORKING",
        ["refollowup_unresolved"] = "DENIAL_WORKING",
        ["refollowup_newdenials"] = "DENIAL_WORKING",
        ["denied"] = "DENIAL_WORKING",
        ["denied_collectible"] = "DENIAL_WORKING",
        ["denied_noncollectible"] = "HARD_DENIAL",
        ["partial"] = "NONE",
        ["partial_collectible"] = "NONE",
        ["partial_noncollectible"] = "HARD_DENIAL",
        ["partialadj"] = "NONE",
        ["partialadj_collectible"] = "NONE",
        ["nonresponded"] = "NONE",
        ["nonresponded_collectible"] = "NONE",
        ["unbilled"] = "NONE",
        ["patientar"] = "PATIENT_RESP",
        ["completed"] = "NONE",
        ["closed"] = "NONE",
        ["closed_paid"] = "NONE",
        ["closed_adjusted"] = "NONE",
    };

    /// <summary>Patient-responsibility CARC codes (deductible, coinsurance, co-payment) under group PR.</summary>
    private static readonly HashSet<string> PatientResponsibilityCodes = ["1", "2", "3"];

    /// <summary>section key → (raw value → proposed value), for the review's unmapped rows only.</summary>
    /// <param name="nonCollectibleCodes">LRNMaster.dbo.NonCollectibleDenialMaster codes, as written.</param>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> For(MappingReviewResult review, IEnumerable<string> nonCollectibleCodes)
    {
        var nonCollectible = new HashSet<string>(StringComparer.Ordinal);
        foreach (var code in nonCollectibleCodes)
            if (DenialCodes.Normalize(code) is { } p) { nonCollectible.Add(p.Full); nonCollectible.Add(p.Code); }

        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>();
        foreach (var s in review.Sections)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in s.Rows.Where(r => r.State == MappingState.Unmapped && r.MapKey is not null))
            {
                var v = s.Key switch
                {
                    MappingReview.StatusMap => Status(row.RawValue),
                    MappingReview.PayerTypeMap => PayerType(row.RawValue),
                    MappingReview.WorkStatusMap => Queue(row.RawValue),
                    MappingReview.DenialCodeMap => Denial(row.RawValue, nonCollectible),
                    _ => null,
                };
                if (v is not null) d[row.MapKey!] = v;
            }
            if (d.Count > 0) result[s.Key] = d;
        }
        return result;
    }

    /// <summary>A claim status word → standard status, by keyword. Null when there is no safe guess.</summary>
    public static string? Status(string raw)
    {
        var s = " " + DateUtil.CollapseSpaces(raw).ToLowerInvariant().Replace('-', ' ').Replace('_', ' ') + " ";
        bool Has(params string[] words) => words.Any(w => s.Contains(w, StringComparison.Ordinal));
        if (Has("partial") && Has("paid", " pay ")) return "PARTIAL_PAID";
        if (Has("patient", " pt resp", "self pay", "pr balance")) return "PATIENT_RESP";
        if (Has("adjust", "write off", "writeoff", "written off", "w/o", "void", "cancel", "closed")) return "ADJUSTED";
        if (Has("unpaid", "not paid", "no pay")) return "OPEN";
        if (Has(" paid ", "fully paid", "paid in full", "payment received")) return "PAID";
        if (Has("no response", "denied", "denial", " open ", "pending", "submitted", "billed", "rejected", "hold",
                "appeal", "in process", "reprocess", "resubmit", "review")) return "OPEN";
        return null;
    }

    /// <summary>A financial class or payer type → insurance / self_pay / client_bill.</summary>
    public static string PayerType(string raw)
    {
        var s = DateUtil.CollapseSpaces(raw).ToLowerInvariant();
        if (s.Contains("self") || s.Contains("patient") || s.Contains("private pay") || s.Contains("cash")) return "self_pay";
        if (s.Contains("client") || s.Contains("facility") || s.Contains("lab bill") || s.Contains("account bill")) return "client_bill";
        return "insurance";
    }

    /// <summary>"ARWB:&lt;queue&gt;" → work status, from <see cref="ArwbQueues"/>.</summary>
    public static string? Queue(string key)
    {
        var q = key.StartsWith(SourceMapper.ArwbPrefix, StringComparison.OrdinalIgnoreCase) ? key[SourceMapper.ArwbPrefix.Length..] : key;
        return ArwbQueues.TryGetValue(q, out var v) ? v : null;
    }

    /// <summary>PR-1/2/3 → PATIENT_RESP; a code on the Non-Collectible master → HARD_DENIAL; otherwise no guess.</summary>
    public static string? Denial(string raw, IReadOnlySet<string> nonCollectible)
    {
        if (DenialCodes.Normalize(raw) is not { } c) return null;
        if (c.Group == "PR" && PatientResponsibilityCodes.Contains(c.Code)) return "PATIENT_RESP";
        if (nonCollectible.Contains(c.Full) || nonCollectible.Contains(c.Code)) return "HARD_DENIAL";
        return null;
    }
}
