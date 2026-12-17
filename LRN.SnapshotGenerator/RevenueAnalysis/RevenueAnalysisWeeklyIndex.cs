using System.Data;
using LabMetricsDashboard.Services.RevenueAnalysis;
using Microsoft.Data.SqlClient;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>A week's master data snapshot that the weekly Revenue Analysis build can read.</summary>
/// <param name="PageBuiltOnUtc">When its REVENUEANALYSIS page was indexed; null = not built yet.</param>
/// <param name="InsightsPath">Its stored REVENUEINSIGHTS.json (AI Key Insights), or null.</param>
/// <param name="IsLatest">Whether it is the latest run of its week (an older one was replaced by a re-run).</param>
public sealed record RevenueAnalysisWeek(
    long SnapshotRunId, int LabId, string LabName, string RunId, string WeekFolder, DateTime SnapshotDate, string? BlobPrefix,
    string ClaimPath, long ClaimBytes, string LinePath, long LineBytes, DateTime? PageBuiltOnUtc,
    string? InsightsPath = null, bool IsLatest = true);

/// <summary>The LRNMaster snapshot index reads of the weekly Revenue Analysis build.</summary>
public sealed class RevenueAnalysisWeeklyIndex
{
    private readonly string _masterConnectionString;

    public RevenueAnalysisWeeklyIndex(IConfiguration configuration)
    {
        _masterConnectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Missing DefaultConnection connection string (LRNMaster). Add the Key Vault secret ConnectionStrings--DefaultConnection.");
    }

    /// <summary>
    /// The latest run of each week of the given labs whose week ended within <paramref name="lookbackDays"/> days,
    /// when that run holds both a CLAIMLEVEL and a LINELEVEL Data file and no writer still has it InProgress.
    /// An older run of a week (replaced by a re-run) is never returned: retention deletes it. Newest week first.
    /// </summary>
    public async Task<IReadOnlyList<RevenueAnalysisWeek>> GetWeeksAsync(IReadOnlyCollection<int> labIds, int lookbackDays, CancellationToken ct)
    {
        if (labIds.Count == 0) return [];

        var sql = Query(@"r.LabId IN (SELECT TRY_CAST(value AS int) FROM STRING_SPLIT(@LabIds, ','))
      AND r.SnapshotDate >= DATEADD(DAY, -@LookbackDays, CAST(SYSUTCDATETIME() AS date))",
            "runs.rn = 1 AND runs.Status <> 'InProgress'");
        return await ReadAsync(sql, cmd =>
        {
            cmd.Parameters.Add("@LabIds", SqlDbType.NVarChar, 4000).Value = string.Join(",", labIds);
            cmd.Parameters.Add("@LookbackDays", SqlDbType.Int).Value = Math.Max(1, lookbackDays);
        }, ct);
    }

    /// <summary>
    /// One run's week, whatever its age (an admin rebuild), with <see cref="RevenueAnalysisWeek.IsLatest"/> saying whether
    /// a re-run replaced it. Null when the run is gone, still InProgress, or lacks its CLAIMLEVEL / LINELEVEL file.
    /// </summary>
    public async Task<RevenueAnalysisWeek?> GetWeekAsync(long snapshotRunId, CancellationToken ct)
    {
        var sql = Query(@"EXISTS (SELECT 1 FROM dbo.ReportSnapshotRun x WHERE x.SnapshotRunId = @RunId
                     AND x.LabId = r.LabId AND LTRIM(RTRIM(x.WeekFolder)) = LTRIM(RTRIM(r.WeekFolder)))",
            "runs.SnapshotRunId = @RunId AND runs.Status <> 'InProgress'");
        var weeks = await ReadAsync(sql, cmd => cmd.Parameters.Add("@RunId", SqlDbType.BigInt).Value = snapshotRunId, ct);
        return weeks.FirstOrDefault();
    }

    /// <summary>The runs of the weeks matching <paramref name="runFilter"/>, ranked within each lab + week (rn 1 = latest).</summary>
    private static string Query(string runFilter, string where) => $@"
WITH runs AS (
    SELECT r.SnapshotRunId, r.LabId, r.LabName, r.RunId, r.WeekFolder, r.SnapshotDate, r.BlobPrefix, r.Status,
           ROW_NUMBER() OVER (PARTITION BY r.LabId, LTRIM(RTRIM(r.WeekFolder))
                              ORDER BY r.CreatedOn DESC, r.SnapshotRunId DESC) AS rn
    FROM dbo.ReportSnapshotRun r
    WHERE {runFilter}
)
SELECT runs.SnapshotRunId, runs.LabId, runs.LabName, runs.RunId, runs.WeekFolder, runs.SnapshotDate, runs.BlobPrefix,
       c.BlobPath, c.SizeBytes, l.BlobPath, l.SizeBytes, p.CreatedOn, i.BlobPath, CAST(CASE WHEN runs.rn = 1 THEN 1 ELSE 0 END AS bit)
FROM runs
JOIN dbo.ReportSnapshotFile c ON c.SnapshotRunId = runs.SnapshotRunId AND c.ReportCode = 'CLAIMLEVEL' AND c.ResultSetName = 'Data'
JOIN dbo.ReportSnapshotFile l ON l.SnapshotRunId = runs.SnapshotRunId AND l.ReportCode = 'LINELEVEL' AND l.ResultSetName = 'Data'
LEFT JOIN dbo.ReportSnapshotFile p ON p.SnapshotRunId = runs.SnapshotRunId AND p.ReportCode = @PageCode AND p.ResultSetName = @PageSet
LEFT JOIN dbo.ReportSnapshotFile i ON i.SnapshotRunId = runs.SnapshotRunId AND i.ReportCode = @InsightsCode AND i.ResultSetName = @InsightsSet
WHERE {where}
ORDER BY runs.SnapshotDate DESC, runs.LabId;";

    private async Task<IReadOnlyList<RevenueAnalysisWeek>> ReadAsync(string sql, Action<SqlCommand> parameters, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_masterConnectionString);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        parameters(cmd);
        cmd.Parameters.Add("@PageCode", SqlDbType.VarChar, 50).Value = RevenueAnalysisWeeklyInfo.ReportCode;
        cmd.Parameters.Add("@PageSet", SqlDbType.NVarChar, 100).Value = RevenueAnalysisWeeklyInfo.PageResultSet;
        cmd.Parameters.Add("@InsightsCode", SqlDbType.VarChar, 50).Value = RevenueAnalysisWeeklyInfo.InsightsReportCode;
        cmd.Parameters.Add("@InsightsSet", SqlDbType.NVarChar, 100).Value = RevenueAnalysisWeeklyInfo.InsightsResultSet;

        await conn.OpenAsync(ct);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var weeks = new List<RevenueAnalysisWeek>();
        while (await r.ReadAsync(ct))
        {
            weeks.Add(new RevenueAnalysisWeek(
                r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3).Trim(), r.GetString(4).Trim(), r.GetDateTime(5),
                r.IsDBNull(6) ? null : r.GetString(6),
                r.GetString(7), r.GetInt64(8), r.GetString(9), r.GetInt64(10),
                r.IsDBNull(11) ? null : DateTime.SpecifyKind(r.GetDateTime(11), DateTimeKind.Utc),
                r.IsDBNull(12) ? null : r.GetString(12),
                r.GetBoolean(13)));
        }
        return weeks;
    }
}
