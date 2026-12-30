namespace LRN.CashForecast;

/// <summary>Fixed vocabulary of the model (cf_engine.py module constants).</summary>
public static class CashForecastConstants
{
    public const string NotSet = "(not set)";
    public const string Pooled = "All other paying payers";
    public const string NonPayingGroup = "Payers that do not pay";
    public const string NoLineDetail = "(no line detail)";
    public const string DefaultTestCategory = "All";

    public static readonly IReadOnlyList<string> Statuses = ["OPEN", "PAID", "PARTIAL_PAID", "ADJUSTED", "PATIENT_RESP"];

    public static readonly IReadOnlyList<string> WorkStatuses =
        ["NONE", "DENIAL_WORKING", "HARD_DENIAL", "PATIENT_RESP", "ON_HOLD", "PAID_NOT_POSTED"];

    public static readonly IReadOnlyList<string> PayerTypes = ["insurance", "self_pay", "client_bill"];

    /// <summary>Performance dimensions, in the reference order.</summary>
    public static readonly IReadOnlyList<string> Dimensions =
        ["sales_rep", "clinic", "referring_provider", "payer", "panel", "test_category", "cpt"];

    /// <summary>Forecast classes of an open claim, in rule order (index = CLASSES[i] in the reference).</summary>
    public static readonly IReadOnlyList<string> Classes =
    [
        "In forecast",                              // 0
        "Denial being worked",                      // 1
        "Paid per billing company, not posted",     // 2
        "Excluded: payer does not pay",             // 3
        "Excluded: no expected amount",             // 4
        "Excluded: past timely filing",             // 5
        "Excluded: hard denial",                    // 6
        "Excluded: patient responsibility",         // 7
        "Excluded: on hold",                        // 8
        // LRN additions (the reporting team's collectability rules). Listed in OpenClaimClasses only when used,
        // so a lab without them reports the reference's nine classes.
        "Excluded: written off",                    // 9
        "Excluded: payer not credentialed",         // 10
    ];

    public const int ClassInForecast = 0, ClassDenialWorking = 1, ClassPaidNotPosted = 2, ClassNonPaying = 3,
        ClassNoExpected = 4, ClassTimelyFiling = 5, ClassHardDenial = 6, ClassPatientResp = 7, ClassOnHold = 8,
        ClassWrittenOff = 9, ClassNotCredentialed = 10;

    /// <summary>The reference engine's classes (0..8): always listed; later ones only when a claim is in them.</summary>
    public const int ReferenceClassCount = 9;

    public static bool IsExcluded(string forecastClass) => forecastClass.StartsWith("Excluded", StringComparison.Ordinal);

    /// <summary>Age buckets in weeks since DOS: 0..12 one week each, then 13-17, 18-26, 27-39, 40-52, 53+ (cap 600).</summary>
    public static readonly IReadOnlyList<(int From, int To)> Buckets = BuildBuckets();

    public const int MaxBucketWeek = 600;

    public static readonly IReadOnlyList<string> BucketLabels =
        Buckets.Select(b => b.From == b.To ? $"{b.From}" : b.To >= MaxBucketWeek ? $"{b.From}+" : $"{b.From}-{b.To}").ToArray();

    private static (int, int)[] BuildBuckets()
    {
        var list = new List<(int, int)>();
        for (int w = 0; w < 13; w++) list.Add((w, w));
        list.AddRange([(13, 17), (18, 26), (27, 39), (40, 52), (53, MaxBucketWeek)]);
        return list.ToArray();
    }
}
