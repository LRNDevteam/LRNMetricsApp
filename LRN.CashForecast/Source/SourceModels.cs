namespace LRN.CashForecast.Source;

/// <summary>
/// One claim as read from a lab database: dbo.ClaimLevelData columns as stored (all text), plus the
/// claim's AR Workbench queue when the lab is on the AR Workbench.
/// </summary>
public sealed record SourceClaim
{
    public string? ClaimId { get; init; }
    public string? PayerName { get; init; }
    public string? PayerNameRaw { get; init; }
    public string? PayerType { get; init; }
    public string? DateOfService { get; init; }
    public string? FirstBilledDate { get; init; }
    public string? ClaimStatus { get; init; }
    public string? InsurancePayment { get; init; }
    public string? CheckDate { get; init; }
    public string? PanelType { get; init; }
    public string? PanelName { get; init; }
    public string? DenialCode { get; init; }
    public string? SalesRep { get; init; }
    public string? Clinic { get; init; }
    public string? ReferringProvider { get; init; }
    /// <summary>The billing system's own claim status (ClaimLevelData.Status, e.g. "Paid (Written Off)"); null when the lab has no such column.</summary>
    public string? Status { get; init; }
    /// <summary>ClaimLevelData.WriteOffReason; null when the lab has no such column.</summary>
    public string? WriteOffReason { get; init; }
    /// <summary>When the claim row was loaded (ClaimLevelData.InsertedDateTime, yyyy-MM-dd): the "ingested" lookback date.</summary>
    public string? IngestedOn { get; init; }

    /// <summary>ARWB_Claim: COALESCE(ArSubQueueId, ArQueueId). Null when the lab or the claim is not on the AR Workbench.</summary>
    public string? ArwbQueue { get; init; }
}

/// <summary>One dbo.LineLevelData row as stored.</summary>
public sealed record SourceLine
{
    public string? ClaimId { get; init; }
    public string? CptCode { get; init; }
    public string? Units { get; init; }
    public string? InsurancePayment { get; init; }
    public string? ChargeAmount { get; init; }
    /// <summary>LineLevelData.Status (billing system status of the line); null when the lab has no such column.</summary>
    public string? Status { get; init; }
    /// <summary>LineLevelData.PaymentPostedDate: breaks ties between equally frequent amounts (most recent wins).</summary>
    public string? PaymentPostedDate { get; init; }
    /// <summary>LineLevelData.CheckDate (group_panel_mode counts a payment checked on or before the as-of date); null = the claim's.</summary>
    public string? CheckDate { get; init; }
}

/// <summary>Where a claim's work_status came from (design §5.1: the first rule that matches wins).</summary>
public enum WorkStatusSource { ArwbQueue, DenialCode, None }

/// <summary>
/// A finding about the lab's data, shown on the data-checks panel. <see cref="Amount"/> is a money
/// total when it means something (e.g. the charge on unpriced lines). <see cref="Top"/> lists the
/// most frequent values behind the count (value → rows), largest first.
/// </summary>
public sealed record SourceCheck(string Key, string Label, int Count, double? Amount, IReadOnlyList<KeyValuePair<string, int>> Top);

/// <summary>
/// Distinct raw values found in the lab's data, with how many claims carry each. The config screen
/// lists these with their current mapping so every value can be mapped.
/// </summary>
public sealed record SourceProfile(
    IReadOnlyDictionary<string, int> Statuses,
    IReadOnlyDictionary<string, int> PayerTypes,
    IReadOnlyDictionary<string, int> Payers,
    IReadOnlyDictionary<string, int> ArwbQueues,
    IReadOnlyDictionary<string, int> DenialCodes,
    /// <summary>Panels whose claims have a blank PanelType (before test_category_map), i.e. the panels the map is for.</summary>
    IReadOnlyDictionary<string, int> PanelsWithoutPanelType,
    /// <summary>PanelType values found in the data: the test categories a panel can be mapped to.</summary>
    IReadOnlyDictionary<string, int> PanelTypes,
    DateOnly? FirstDos,
    DateOnly? LastDos,
    DateOnly? LastCheckDate)
{
    /// <summary>The billing system's claim Status values (ClaimLevelData.Status) with claim counts: the write-off choices.</summary>
    public IReadOnlyDictionary<string, int> BillingStatuses { get; init; } = new Dictionary<string, int>();

    /// <summary>The spec's blank-as_of rule: the latest DOS or payment date in the data.</summary>
    public DateOnly? SuggestedAsOf => LastDos is null ? LastCheckDate : LastCheckDate is null ? LastDos
        : LastDos > LastCheckDate ? LastDos : LastCheckDate;
}

/// <summary>
/// The lab's data in the engine's raw schema, ready for <see cref="Standardiser.Standardise"/> and
/// <see cref="Standardiser.StandardiseLines"/>, with the checks found on the way.
/// </summary>
public sealed record SourceLoad(
    IReadOnlyList<IReadOnlyDictionary<string, string?>> ClaimRows,
    IReadOnlyList<IReadOnlyDictionary<string, string?>> LineRows,
    IReadOnlyList<SourceCheck> Checks,
    SourceProfile Profile,
    bool IsArwbLab);
