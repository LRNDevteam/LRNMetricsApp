using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LRN.MasterFileProcessorWorker.ExcelValidation;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace LRN.MasterFileProcessorWorker.Database;

public enum LabMappingSyncOutcome { UpToDate, Updated, FileChangedByHand, FileMissing, InvalidMapping, Failed }

/// <param name="ArchivedTo">Where the replaced file was kept, when <see cref="Outcome"/> is Updated.</param>
public sealed record LabMappingSyncResult(
    string SchemaType, string FilePath, LabMappingSyncOutcome Outcome, int VersionNo = 0, string? ArchivedTo = null, string? Detail = null);

/// <summary>
/// Brings a lab's schema files up to the Active mapping saved in LRN Metrics (Admin &gt; Lab Mapping
/// Manager, <c>LRNMaster.dbo.LabMappingSchemaVersion</c>), just before the lab runs.
/// <para>
/// A file is only replaced while it still matches a version the Mapping Manager knows. One edited by
/// hand holds changes that no version has, so it is left alone and reported: replacing it would
/// silently undo those changes. The replaced file is kept in an Archive folder next to it.
/// </para>
/// </summary>
public sealed class LabMappingFileSync
{
    private const string Sql = @"
IF OBJECT_ID('dbo.LabMappingSchemaVersion', 'U') IS NOT NULL
    SELECT SchemaType, VersionNo, Status, MappingJson
    FROM   dbo.LabMappingSchemaVersion
    WHERE  LabId = @LabId
    ORDER  BY VersionNo DESC;";

    // The file stays readable: "'" and "&" are not written as ' and &.
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    private readonly string _masterConnectionString;

    public LabMappingFileSync(IConfiguration configuration)
    {
        _masterConnectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Missing DefaultConnection connection string (LRNMaster).");
    }

    /// <param name="files">Schema type (ClaimLevel / LineLevel / LIS) and the full path of the lab's own file.</param>
    public async Task<IReadOnlyList<LabMappingSyncResult>> SyncAsync(
        int labId, IReadOnlyList<(string SchemaType, string Path)> files, CancellationToken ct)
    {
        var versions = new List<(string SchemaType, int VersionNo, string Status, string Json)>();

        await using (var conn = new SqlConnection(_masterConnectionString))
        await using (var cmd = new SqlCommand(Sql, conn) { CommandTimeout = 60 })
        {
            cmd.Parameters.AddWithValue("@LabId", labId);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                versions.Add((reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3)));
        }

        var results = new List<LabMappingSyncResult>();
        foreach (var (schemaType, path) in files)
        {
            var own = versions.Where(v => string.Equals(v.SchemaType, schemaType, StringComparison.OrdinalIgnoreCase)).ToList();
            var active = own.FirstOrDefault(v => v.Status == "Active");
            if (active.Json is null) continue; // not managed in LRN Metrics

            try
            {
                results.Add(Apply(schemaType, path, active.VersionNo, active.Json,
                    own.Where(v => v.VersionNo != active.VersionNo).Select(v => v.Json), DateTime.Now));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                results.Add(new LabMappingSyncResult(schemaType, path, LabMappingSyncOutcome.Failed, active.VersionNo, Detail: ex.Message));
            }
        }
        return results;
    }

    /// <summary>The file work for one mapping; no database.</summary>
    public static LabMappingSyncResult Apply(
        string schemaType, string path, int versionNo, string activeJson, IEnumerable<string> otherVersions, DateTime now)
    {
        if (!File.Exists(path))
            return new LabMappingSyncResult(schemaType, path, LabMappingSyncOutcome.FileMissing, versionNo);

        // Compared as JSON, so layout does not matter; everything else, comments included, does.
        var active = JsonNode.Parse(activeJson);
        var file = JsonNode.Parse(File.ReadAllText(path));
        if (JsonNode.DeepEquals(active, file))
            return new LabMappingSyncResult(schemaType, path, LabMappingSyncOutcome.UpToDate, versionNo);

        if (FindProblem(schemaType, activeJson) is { } problem)
            return new LabMappingSyncResult(schemaType, path, LabMappingSyncOutcome.InvalidMapping, versionNo, Detail: problem);

        if (!otherVersions.Any(json => JsonNode.DeepEquals(JsonNode.Parse(json), file)))
            return new LabMappingSyncResult(schemaType, path, LabMappingSyncOutcome.FileChangedByHand, versionNo);

        var folder = Path.GetDirectoryName(path)!;
        var archiveFolder = Path.Combine(folder, "Archive");
        Directory.CreateDirectory(archiveFolder);
        var archived = Path.Combine(archiveFolder, $"{Path.GetFileNameWithoutExtension(path)}_{now:yyyyMMdd_HHmmssfff}{Path.GetExtension(path)}");

        // Written beside the file and swapped in, so an interrupted write never leaves half a schema.
        var temp = path + ".tmp";
        File.WriteAllText(temp, active!.ToJsonString(Indented));
        File.Copy(path, archived);
        File.Move(temp, path, overwrite: true);

        return new LabMappingSyncResult(schemaType, path, LabMappingSyncOutcome.Updated, versionNo, archived);
    }

    /// <summary>Why the import could not run with this mapping, or null.</summary>
    private static string? FindProblem(string schemaType, string json)
    {
        if (string.Equals(schemaType, "LIS", StringComparison.OrdinalIgnoreCase))
            return JsonNode.Parse(json)?["Columns"] is JsonArray { Count: > 0 } ? null : "it has no columns";

        var schema = JsonSerializer.Deserialize<ColumnSchema>(json, CaseInsensitive);
        if (schema?.Columns is not { Count: > 0 }) return "it has no columns";

        // "[Header] {Target}" is a formula, not a header, so the required-column check can never find it.
        var formula = schema.Columns.FirstOrDefault(c => c.Required && Regex.IsMatch(c.Name ?? "", @"\{[^{}]+\}\s*$"));
        return formula is null ? null : $"'{formula.Name}' is a formula and cannot be Required";
    }
}
