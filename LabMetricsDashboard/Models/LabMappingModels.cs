namespace LabMetricsDashboard.Models;

/// <summary>The three mappings each lab has (dbo.LabMappingSchema.SchemaType).</summary>
public static class LabMappingSchemaTypes
{
    public const string ClaimLevel = "ClaimLevel";
    public const string LineLevel = "LineLevel";
    public const string Lis = "LIS";

    public static readonly IReadOnlyList<(string Value, string Label)> All =
        [(ClaimLevel, "Claim Level"), (LineLevel, "Line Level"), (Lis, "LIS")];

    public static bool IsValid(string? value) => All.Any(t => t.Value == value);
}

public sealed record LabMappingLab(int LabId, string LabName, bool IsActive);

public sealed record LabMappingVersionInfo(
    int VersionId, int LabId, string SchemaType, int VersionNo, string Status, string ChangeReason,
    string CreatedBy, DateTime CreatedOn, string? ApprovedBy, DateTime? ApprovedOn, string? ReviewComment);

public sealed record LabMappingVersion(LabMappingVersionInfo Info, string MappingJson);

/// <summary>One difference between two versions; also the shape of an audit row.</summary>
public sealed record LabMappingChange(string Action, string FieldKey, string PropertyName, string? OldValue, string? NewValue);

public sealed record LabMappingAuditRow(
    long AuditId, int LabId, string LabName, string SchemaType, int VersionNo, string Action, string? FieldKey,
    string? PropertyName, string? OldValue, string? NewValue, string ChangedBy, DateTime ChangedOn, string? ClientIp);

/// <param name="AllowedLabIds">Null = every lab (full admin). Always applied, whatever LabId asks for.</param>
public sealed record LabMappingAuditFilter(
    IReadOnlySet<int>? AllowedLabIds, int? LabId, string? SchemaType, string? ChangedBy, DateTime? FromUtc, DateTime? ToUtc);

/// <summary>dbo.LabMappingSchema: which version is Active, and who changed the mapping last.</summary>
/// <param name="RowVersion">Sent back with a save, so a save made from an out-of-date page is refused.</param>
public sealed record LabMappingSchemaState(int? ActiveVersionId, byte[] RowVersion, string ModifiedBy, DateTime ModifiedOn);

/// <param name="Status">Active (applied at once) or PendingApproval.</param>
public sealed record LabMappingSaveRequest(
    int LabId, string SchemaType, int BaseVersionId, byte[] ExpectedRowVersion, string MappingJson, string Status,
    string ChangeReason, string ChangedBy, string? ClientIp, string? UserAgent, IReadOnlyList<LabMappingChange> Changes);

public enum LabMappingSaveOutcome { Saved, Conflict, PendingExists }

/// <param name="ModifiedBy">On a conflict: who saved the newer change.</param>
public sealed record LabMappingSaveResult(
    LabMappingSaveOutcome Outcome, int? VersionId = null, int? VersionNo = null, string? ModifiedBy = null, DateTime? ModifiedOn = null);

/// <summary>The page's save and preview request body.</summary>
public sealed class LabMappingSaveDto
{
    public int LabId { get; set; }
    public string SchemaType { get; set; } = "";
    public int BaseVersionId { get; set; }
    /// <summary>Base64 of dbo.LabMappingSchema.RowVersion when the page loaded the mapping.</summary>
    public string RowVersion { get; set; } = "";
    public string? ChangeReason { get; set; }
    public List<LabMappingFieldEdit> Fields { get; set; } = [];
}

/// <summary>What the page sends for one column. Columns the user did not touch need not be sent.</summary>
/// <param name="Key">The field's key (Claim / Line: Name; LIS: SQLColName) in the version being edited.</param>
/// <param name="SourceHeader">The Excel header typed in the grid.</param>
/// <param name="Aliases">Other Excel headers accepted for the column.</param>
public sealed record LabMappingFieldEdit(string Key, string? SourceHeader, IReadOnlyList<string>? Aliases, string? DataType, bool Required);

public sealed class LabMappingPageViewModel
{
    public IReadOnlyList<LabMappingLab> Labs { get; init; } = [];
    public string? SetupError { get; init; }

    /// <summary>A save by this user waits for a full admin's approval.</summary>
    public bool SavesNeedApproval { get; init; }
}
