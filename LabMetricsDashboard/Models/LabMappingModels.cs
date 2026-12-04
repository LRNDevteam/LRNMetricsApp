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

public sealed class LabMappingPageViewModel
{
    public IReadOnlyList<LabMappingLab> Labs { get; init; } = [];
    public string? SetupError { get; init; }
}
