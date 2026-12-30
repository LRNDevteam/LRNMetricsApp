using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LabMetricsDashboard.Models;
using LRN.MasterFileProcessorWorker.ExcelValidation;

namespace LabMetricsDashboard.Services.LabMapping;

public sealed record LabMappingValidation(IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>Applies the grid's edits to a saved mapping, and checks a mapping before it is saved.</summary>
public static class LabMappingEditor
{
    /// <summary>The data types the worker reads (ColumnSpec.DataType).</summary>
    public static readonly IReadOnlyList<string> DataTypes = ["string", "date", "datetime", "decimal", "int", "bool"];

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    // As the worker's JsonColumnSchemaLoader reads a schema file.
    private static readonly JsonSerializerOptions WorkerOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// The base JSON with the edits applied. Every property the grid does not show is kept as it was.
    /// <para>
    /// Claim / Line Level: the worker picks a column's common column and SQL column by its Name, so a
    /// changed Excel header is added to Aliases (first) and Name is kept. Changing Name itself could load
    /// the column blank. LIS: ExcelColName is the header and is replaced.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentException">An edit names a column that is not in the base version.</exception>
    public static string Apply(string schemaType, string baseJson, IEnumerable<LabMappingFieldEdit> edits)
    {
        var root = JsonNode.Parse(baseJson)!.AsObject();
        var isLis = schemaType == LabMappingSchemaTypes.Lis;
        var document = LabMappingDocument.Parse(schemaType, baseJson);
        var columns = root["Columns"]?.AsArray().OfType<JsonObject>().ToList() ?? [];

        // Parse reads the same objects in the same order, so the n-th field is the n-th column.
        var byKey = document.Fields.Select((f, i) => (f.Key, Column: columns[i]))
            .ToDictionary(x => x.Key, x => x.Column, StringComparer.OrdinalIgnoreCase);

        foreach (var edit in edits)
        {
            if (!byKey.TryGetValue(edit.Key ?? "", out var column))
                throw new ArgumentException($"The column '{edit.Key}' is not in this version. Reload the page.");

            var header = (edit.SourceHeader ?? "").Trim();
            var aliases = (edit.Aliases ?? []).Select(a => (a ?? "").Trim()).Where(a => a.Length > 0).ToList();
            var headerProperty = isLis ? "ExcelColName" : "Name";
            var current = LabMappingDocument.Display(column[headerProperty]);

            if (isLis || current.Trim().Length == 0)
                column[headerProperty] = header;
            else if (!string.Equals(header, current.Trim(), StringComparison.Ordinal) && header.Length > 0)
                aliases.Insert(0, header);

            // Each spelling once; the column's own header is not repeated as an alias.
            var own = LabMappingDocument.Display(column[headerProperty]).Trim();
            aliases = aliases.Where(a => !string.Equals(a, own, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            if (aliases.Count > 0) column["Aliases"] = new JsonArray(aliases.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
            else column.Remove("Aliases");

            var dataType = (edit.DataType ?? "").Trim();
            if (dataType.Length > 0) column["DataType"] = dataType;

            // Missing and false read the same; keep the file as it was written where that is all that differs.
            if (edit.Required || column.ContainsKey("Required")) column["Required"] = edit.Required;
        }

        return root.ToJsonString(Indented);
    }

    /// <summary>
    /// Checks a mapping before it is saved. Errors block the save; warnings are shown and allowed.
    /// A duplicate header that the base version already had is a warning, so an old one does not block an
    /// unrelated fix; a new one is an error.
    /// </summary>
    public static LabMappingValidation Validate(string schemaType, string json, string? baseJson)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        LabMappingDocument document;
        try
        {
            document = LabMappingDocument.Parse(schemaType, json);
            if (schemaType != LabMappingSchemaTypes.Lis)
                _ = JsonSerializer.Deserialize<ColumnSchema>(json, WorkerOptions) ?? throw new JsonException("The mapping is empty.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or FormatException)
        {
            return new LabMappingValidation([$"The mapping cannot be read by the import: {ex.Message}"], []);
        }

        if (document.Fields.Count == 0) errors.Add("The mapping has no columns.");

        var isLis = schemaType == LabMappingSchemaTypes.Lis;
        foreach (var field in document.Fields)
        {
            if (field.SourceHeader.Trim().Length == 0)
                errors.Add(isLis ? $"{field.Key}: the Excel column is blank." : "A column has a blank Excel column name.");
            if (isLis && LabMappingDocument.Display(field.Properties.GetValueOrDefault("SQLColName")).Trim().Length == 0)
                errors.Add($"Excel column '{field.SourceHeader}' has no database column.");
            // "[Header] {Target}" is a formula, not a header: the import's required check would fail on every file.
            if (!isLis && field.Required && Regex.IsMatch(field.SourceHeader, @"\{[^{}]+\}\s*$"))
                errors.Add($"{field.Key} is a formula, not an Excel column, so it cannot be Required. Mark the column it reads as Required instead.");
            if (field.DataType.Length > 0 && !DataTypes.Contains(field.DataType, StringComparer.OrdinalIgnoreCase))
                errors.Add($"{field.Key}: '{field.DataType}' is not a data type the import knows ({string.Join(", ", DataTypes)}).");
        }

        var oldDuplicates = baseJson is null ? [] : Duplicates(LabMappingDocument.Parse(schemaType, baseJson)).Select(d => d.Header).ToHashSet();
        foreach (var (header, shown, keys) in Duplicates(document))
        {
            var message = $"The Excel column '{shown}' is used by more than one column: {string.Join(", ", keys)}.";
            if (oldDuplicates.Contains(header)) warnings.Add(message + " This was already the case before your change.");
            else errors.Add(message);
        }

        if (baseJson is not null)
        {
            var now = document.Fields.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var required in LabMappingDocument.Parse(schemaType, baseJson).Fields.Where(f => f.Required))
            {
                if (!now.TryGetValue(required.Key, out var field) || field.SourceHeader.Trim().Length == 0)
                    errors.Add($"{required.Key} is required and must stay mapped.");
                else if (!field.Required)
                    warnings.Add($"{required.Key} is no longer required: files without it will now be accepted.");
            }
        }

        return new LabMappingValidation(errors, warnings);
    }

    /// <summary>Every header one column accepts, as the worker compares them.</summary>
    public static IEnumerable<string> Headers(LabMappingField field) =>
        field.Aliases.Prepend(field.SourceHeader).Where(h => Norm(h).Length > 0);

    /// <summary>The worker's header comparison: letters and digits only, ignoring case.</summary>
    public static string Norm(string? value) => Regex.Replace((value ?? "").ToLowerInvariant(), "[^a-z0-9]+", "");

    /// <summary>Headers accepted by more than one column (compared as the worker does), with those columns.</summary>
    private static IEnumerable<(string Header, string Shown, IReadOnlyList<string> Keys)> Duplicates(LabMappingDocument document) =>
        document.Fields
            .SelectMany(f => Headers(f).GroupBy(Norm).Select(h => (Header: h.Key, f.Key, Shown: h.First().Trim())))
            .GroupBy(x => x.Header)
            .Where(g => g.Count() > 1)
            .Select(g => (g.Key, g.First().Shown, (IReadOnlyList<string>)g.Select(x => x.Key).ToList()));
}
