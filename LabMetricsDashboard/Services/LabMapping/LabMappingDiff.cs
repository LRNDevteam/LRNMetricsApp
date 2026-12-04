using System.Text.Json.Nodes;
using LabMetricsDashboard.Models;

namespace LabMetricsDashboard.Services.LabMapping;

/// <summary>Field-by-field differences between two versions of a mapping. The order of the columns is ignored.</summary>
public static class LabMappingDiff
{
    /// <summary>FieldKey of a change outside Columns, such as HeaderRow.</summary>
    public const string SettingsKey = "(schema settings)";

    public static IReadOnlyList<LabMappingChange> Compare(LabMappingDocument from, LabMappingDocument to)
    {
        var changes = new List<LabMappingChange>();
        AddChanges(changes, "Updated", SettingsKey, from.Settings, to.Settings);

        var before = from.Fields.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);
        var after = to.Fields.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var field in to.Fields)
        {
            if (before.TryGetValue(field.Key, out var old))
                AddChanges(changes, "Updated", field.Key, old.Properties, field.Properties);
            else
                AddChanges(changes, "Added", field.Key, NoProperties, field.Properties);
        }

        foreach (var field in from.Fields.Where(f => !after.ContainsKey(f.Key)))
            AddChanges(changes, "Removed", field.Key, field.Properties, NoProperties);

        return changes;
    }

    private static readonly IReadOnlyDictionary<string, JsonNode?> NoProperties = new Dictionary<string, JsonNode?>();

    private static void AddChanges(List<LabMappingChange> changes, string action, string fieldKey,
        IReadOnlyDictionary<string, JsonNode?> from, IReadOnlyDictionary<string, JsonNode?> to)
    {
        foreach (var name in from.Keys.Union(to.Keys))
        {
            var old = Normalize(from.GetValueOrDefault(name));
            var value = Normalize(to.GetValueOrDefault(name));

            if (!JsonNode.DeepEquals(old, value))
                changes.Add(new LabMappingChange(action, fieldKey, name,
                    old is null ? null : LabMappingDocument.Display(old),
                    value is null ? null : LabMappingDocument.Display(value)));
        }
    }

    /// <summary>The worker reads a missing property, false, "" and [] the same way, so they are not a change.</summary>
    private static JsonNode? Normalize(JsonNode? node) => node switch
    {
        JsonArray { Count: 0 } => null,
        JsonValue value when value.TryGetValue<bool>(out var flag) && !flag => null,
        JsonValue value when value.TryGetValue<string>(out var text) && text.Length == 0 => null,
        _ => node
    };
}
