using LabMetricsDashboard.Models;
using Microsoft.Data.SqlClient;

namespace LabMetricsDashboard.Services.LabMapping;

public interface ILabMappingRepository
{
    /// <summary>Labs that have a mapping.</summary>
    Task<IReadOnlyList<LabMappingLab>> GetLabsAsync(CancellationToken ct);

    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<LabMappingVersionInfo>> GetVersionsAsync(int labId, string schemaType, CancellationToken ct);

    Task<LabMappingVersion?> GetVersionAsync(int versionId, CancellationToken ct);

    /// <summary>Newest first, with the total number of matching rows.</summary>
    Task<(IReadOnlyList<LabMappingAuditRow> Rows, int Total)> GetAuditAsync(LabMappingAuditFilter filter, int skip, int take, CancellationToken ct);
}

/// <summary>
/// LRNMaster.dbo.LabMappingSchema / LabMappingSchemaVersion / LabMappingAuditLog
/// (Database/LabMetricsDashboard/LabMappingManager).
/// </summary>
public sealed class SqlLabMappingRepository : ILabMappingRepository
{
    private const string VersionColumns =
        "v.VersionId, v.LabId, v.SchemaType, v.VersionNo, v.Status, v.ChangeReason, v.CreatedBy, v.CreatedOn, v.ApprovedBy, v.ApprovedOn, v.ReviewComment";

    private readonly string _connectionString;

    public SqlLabMappingRepository(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("DefaultConnection is not configured (LRNMaster).");
    }

    public async Task<IReadOnlyList<LabMappingLab>> GetLabsAsync(CancellationToken ct)
    {
        const string sql = @"
SELECT l.LabId, l.LabName, ISNULL(l.IsActive, 1)
FROM   dbo.Labs l
WHERE  EXISTS (SELECT 1 FROM dbo.LabMappingSchema s WHERE s.LabId = l.LabId)
ORDER  BY l.LabName;";

        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn);
        return await ReadAsync(conn, cmd, r => new LabMappingLab(r.GetInt32(0), r.GetString(1), r.GetBoolean(2)), ct);
    }

    public async Task<IReadOnlyList<LabMappingVersionInfo>> GetVersionsAsync(int labId, string schemaType, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand($@"
SELECT {VersionColumns}
FROM   dbo.LabMappingSchemaVersion v
WHERE  v.LabId = @LabId AND v.SchemaType = @SchemaType
ORDER  BY v.VersionNo DESC;", conn);
        cmd.Parameters.AddWithValue("@LabId", labId);
        cmd.Parameters.AddWithValue("@SchemaType", schemaType);
        return await ReadAsync(conn, cmd, MapVersion, ct);
    }

    public async Task<LabMappingVersion?> GetVersionAsync(int versionId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand($@"
SELECT {VersionColumns}, v.MappingJson
FROM   dbo.LabMappingSchemaVersion v
WHERE  v.VersionId = @VersionId;", conn);
        cmd.Parameters.AddWithValue("@VersionId", versionId);
        return (await ReadAsync(conn, cmd, r => new LabMappingVersion(MapVersion(r), r.GetString(11)), ct)).FirstOrDefault();
    }

    public async Task<(IReadOnlyList<LabMappingAuditRow> Rows, int Total)> GetAuditAsync(
        LabMappingAuditFilter filter, int skip, int take, CancellationToken ct)
    {
        if (filter.AllowedLabIds is { Count: 0 }) return ([], 0);

        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand { Connection = conn, CommandTimeout = 60 };
        var where = new List<string>();

        void Add(string condition, string name, object? value)
        {
            if (value is null) return;
            where.Add(condition);
            cmd.Parameters.AddWithValue(name, value);
        }

        if (filter.AllowedLabIds is { } allowed)
        {
            var names = allowed.Select((id, i) =>
            {
                cmd.Parameters.AddWithValue($"@Allowed{i}", id);
                return $"@Allowed{i}";
            });
            where.Add($"a.LabId IN ({string.Join(",", names)})");
        }

        Add("a.LabId = @LabId", "@LabId", filter.LabId);
        Add("a.SchemaType = @SchemaType", "@SchemaType", filter.SchemaType);
        Add("CHARINDEX(@ChangedBy, a.ChangedBy) > 0", "@ChangedBy", filter.ChangedBy);
        Add("a.ChangedOn >= @FromUtc", "@FromUtc", filter.FromUtc);
        Add("a.ChangedOn < @ToUtc", "@ToUtc", filter.ToUtc);

        var whereSql = where.Count == 0 ? "" : "WHERE " + string.Join(" AND ", where);
        cmd.Parameters.AddWithValue("@Skip", skip);
        cmd.Parameters.AddWithValue("@Take", take);
        cmd.CommandText = $@"
SELECT COUNT(*) FROM dbo.LabMappingAuditLog a {whereSql};

SELECT a.AuditId, a.LabId, ISNULL(l.LabName, CONCAT('Lab ', a.LabId)), a.SchemaType, v.VersionNo, a.Action, a.FieldKey,
       a.PropertyName, a.OldValue, a.NewValue, a.ChangedBy, a.ChangedOn, a.ClientIp
FROM   dbo.LabMappingAuditLog a
JOIN   dbo.LabMappingSchemaVersion v ON v.VersionId = a.VersionId
LEFT JOIN dbo.Labs l ON l.LabId = a.LabId
{whereSql}
ORDER  BY a.ChangedOn DESC, a.AuditId DESC
OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY;";

        await conn.OpenAsync(ct);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        var total = r.GetInt32(0);
        await r.NextResultAsync(ct);

        var rows = new List<LabMappingAuditRow>();
        while (await r.ReadAsync(ct))
        {
            rows.Add(new LabMappingAuditRow(
                r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetString(5), Str(r, 6),
                Str(r, 7), Str(r, 8), Str(r, 9), r.GetString(10), Utc(r, 11), Str(r, 12)));
        }
        return (rows, total);
    }

    private static async Task<List<T>> ReadAsync<T>(SqlConnection conn, SqlCommand cmd, Func<SqlDataReader, T> map, CancellationToken ct)
    {
        await conn.OpenAsync(ct);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await r.ReadAsync(ct)) rows.Add(map(r));
        return rows;
    }

    private static LabMappingVersionInfo MapVersion(SqlDataReader r) => new(
        r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetString(5),
        r.GetString(6), Utc(r, 7), Str(r, 8), r.IsDBNull(9) ? null : Utc(r, 9), Str(r, 10));

    private static string? Str(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    // Marked UTC so the JSON carries a "Z" and the browser shows the user's own time.
    private static DateTime Utc(SqlDataReader r, int i) => DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Utc);
}
