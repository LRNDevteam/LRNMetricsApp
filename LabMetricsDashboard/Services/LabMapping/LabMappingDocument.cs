using System.Text.Json.Nodes;
using LabMetricsDashboard.Models;

namespace LabMetricsDashboard.Services.LabMapping;

/// <summary>One entry of a mapping's Columns array.</summary>
/// <param name="Key">
/// Identifies the field across versions: the column's Name (Claim / Line Level) or SQLColName (LIS).
/// A repeated key gets " (2)", " (3)".
/// </param>
/// <param name="SourceHeader">The Excel header the column is read from.</param>
/// <param name="Aliases">Other Excel headers accepted for the same column.</param>
public sealed record LabMappingField(
    string Key, string SourceHeader, IReadOnlyList<string> Aliases, string DataType, bool Required, bool KeepRaw,
    IReadOnlyDictionary<string, JsonNode?> Properties);

/// <summary>A saved mapping JSON, read into fields. Any property found in the JSON is kept, known or not.</summary>
public sealed class LabMappingDocument
{
    private LabMappingDocument(IReadOnlyList<LabMappingField> fields, IReadOnlyDictionary<string, JsonNode?> settings)
    {
        Fields = fields;
        Settings = settings;
    }

    public IReadOnlyList<LabMappingField> Fields { get; }

    /// <summary>Everything beside Columns: SchemaName, HeaderRow, SheetName, notes.</summary>
    public IReadOnlyDictionary<string, JsonNode?> Settings { get; }

    public static LabMappingDocument Parse(string schemaType, string json)
    {
        var root = JsonNode.Parse(json)?.AsObject() ?? throw new InvalidDataException("The mapping is not a JSON object.");
        var isLis = schemaType == LabMappingSchemaTypes.Lis;

        var fields = new List<LabMappingField>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var column in root["Columns"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            var key = Text(column, isLis ? "SQLColName" : "Name");
            var count = seen[key] = seen.GetValueOrDefault(key) + 1;

            fields.Add(new LabMappingField(
                count == 1 ? key : $"{key} ({count})",
                Text(column, isLis ? "ExcelColName" : "Name"),
                column["Aliases"] is JsonArray aliases ? aliases.Select(Display).ToList() : [],
                Text(column, "DataType"),
                Flag(column, "Required"),
                Flag(column, "KeepRaw"),
                column.ToDictionary(p => p.Key, p => p.Value)));
        }

        return new LabMappingDocument(fields, root.Where(p => p.Key != "Columns").ToDictionary(p => p.Key, p => p.Value));
    }

    /// <summary>A property as people read it: lists are separated by " | ", because headers can contain commas.</summary>
    public static string Display(JsonNode? node) => node switch
    {
        null => "",
        JsonArray list => string.Join(" | ", list.Select(Display)),
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        _ => node.ToJsonString()
    };

    private static string Text(JsonObject column, string name) => Display(column[name]);

    private static bool Flag(JsonObject column, string name) =>
        column[name] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
}
