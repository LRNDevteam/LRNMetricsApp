using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using LabMetricsDashboard.Models;
using LRN.MasterFileProcessorWorker.ExcelValidation;

namespace LabMetricsDashboard.Services.LabMapping;

/// <summary>
/// Which SQL column(s) a mapping field ends up in. LIS names its SQL column itself; a Claim / Line Level
/// header goes through the worker's common schema and then the lab's *FieldMappings.json. Both are
/// embedded from LRN.MasterFileProcessorWorker at build time, and this is for display only: the worker
/// does its own matching.
/// </summary>
public sealed class LabMappingTargetResolver
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly Dictionary<string, List<(string Name, HashSet<string> Headers)>> _common = [];
    private readonly Dictionary<(int LabId, string SchemaType), Dictionary<string, List<string>>> _sqlColumns = [];

    public LabMappingTargetResolver()
    {
        foreach (var schemaType in new[] { LabMappingSchemaTypes.ClaimLevel, LabMappingSchemaTypes.LineLevel })
        {
            var schema = Read<ColumnSchema>($"LabMapping.Common.{schemaType}.schema.json");
            _common[schemaType] = schema.Columns
                .Select(c => (c.Name, (c.Aliases ?? []).Concat(BuiltInSourceAliases.For(c.Name)).Append(c.Name).Select(Norm).ToHashSet()))
                .ToList();
        }

        foreach (var resource in Assembly.GetExecutingAssembly().GetManifestResourceNames().Where(n => n.StartsWith("LabMapping.Lab.")))
        {
            var lab = Read<LabFields>(resource);
            if (lab.LabId is not int labId) continue; // FieldMappings.json, the template

            _sqlColumns[(labId, LabMappingSchemaTypes.ClaimLevel)] = ByHeader(lab.ClaimLevel);
            _sqlColumns[(labId, LabMappingSchemaTypes.LineLevel)] = ByHeader(lab.LineLevel);
        }
    }

    /// <summary>Empty when the column has no SQL column of its own.</summary>
    public IReadOnlyList<string> Resolve(int labId, string schemaType, LabMappingField field)
    {
        if (schemaType == LabMappingSchemaTypes.Lis)
            return [LabMappingDocument.Display(field.Properties.GetValueOrDefault("SQLColName"))];

        if (!_sqlColumns.TryGetValue((labId, schemaType), out var sqlColumns))
            return [];

        // "[Last Name], [First Name] {Referral Name}" fills the common column named in the braces.
        var composite = Regex.Match(field.SourceHeader, @"\{([^{}]+)\}\s*$");
        var headers = composite.Success
            ? [Norm(composite.Groups[1].Value)]
            : field.Aliases.Append(field.SourceHeader).Select(Norm).ToList();

        var csvHeaders = _common[schemaType].Where(c => headers.Any(c.Headers.Contains)).Select(c => c.Name).ToList();

        // Not a common column, or asked to be kept as well: it stays in the CSV under its own name.
        if (csvHeaders.Count == 0 || field.KeepRaw)
            csvHeaders.Add(field.SourceHeader);

        return csvHeaders.SelectMany(h => sqlColumns.GetValueOrDefault(Norm(h)) ?? []).Distinct().ToList();
    }

    private static Dictionary<string, List<string>> ByHeader(LevelFields? level) =>
        (level?.Fields ?? []).GroupBy(f => Norm(f.CsvHeader)).ToDictionary(g => g.Key, g => g.Select(f => f.SqlColumn).ToList());

    /// <summary>The worker's header comparison: letters and digits only, ignoring case.</summary>
    private static string Norm(string value) => Regex.Replace(value.ToLowerInvariant(), "[^a-z0-9]+", "");

    private static T Read<T>(string resource)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Embedded resource {resource} is missing.");
        return JsonSerializer.Deserialize<T>(stream, JsonOptions)!;
    }

    private sealed record LabFields(int? LabId, LevelFields? ClaimLevel, LevelFields? LineLevel);
    private sealed record LevelFields(List<LoadField>? Fields);
    private sealed record LoadField(string CsvHeader, string SqlColumn);
}
