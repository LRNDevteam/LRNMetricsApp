using System.Data;
using LabMetricsDashboard.Services.RevenueAnalysis;
using Microsoft.Data.SqlClient;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>A week's master data snapshot that the weekly Revenue Analysis build can read.</summary>
/// <param name="PageBuiltOnUtc">When its REVENUEANALYSIS page was indexed; null = not built yet.</param>
/// <param name="PageAiInsights">That page's AI Key Insights outcome (ok / partial / none); null when not built or not recorded.</param>
public sealed record RevenueAnalysisWeek(
    long SnapshotRunId, int LabId, string LabName, string RunId, string WeekFolder, DateTime SnapshotDate, string? BlobPrefix,
    string ClaimPath, long ClaimBytes, string LinePath, long LineBytes, DateTime? PageBuiltOnUtc, string? PageAiInsights = null);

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

        const string sql = @"
WITH runs AS (
    SELECT r.SnapshotRunId, r.LabId, r.LabName, r.RunId, r.WeekFolder, r.SnapshotDate, r.BlobPrefix, r.Status,
           ROW_NUMBER() OVER (PARTITION BY r.LabId, LTRIM(RTRIM(r.WeekFolder))
                              ORDER BY r.CreatedOn DESC, r.SnapshotRunId DESC) AS rn
    FROM dbo.ReportSnapshotRun r
    WHERE r.LabId IN (SELECT TRY_CAST(value AS int) FROM STRING_SPLIT(@LabIds, ','))
      AND r.SnapshotDate >= DATEADD(DAY, -@LookbackDays, CAST(SYSUTCDATETIME() AS date))
)
SELECT runs.SnapshotRunId, runs.LabId, runs.LabName, runs.RunId, runs.WeekFolder, runs.SnapshotDate, runs.BlobPrefix,
       c.BlobPath, c.SizeBytes, l.BlobPath, l.SizeBytes, p.CreatedOn, JSON_VALUE(p.SchemaJson, '$.AiInsights')
FROM runs
JOIN dbo.ReportSnapshotFile c ON c.SnapshotRunId = runs.SnapshotRunId AND c.ReportCode = 'CLAIMLEVEL' AND c.ResultSetName = 'Data'
JOIN dbo.ReportSnapshotFile l ON l.SnapshotRunId = runs.SnapshotRunId AND l.ReportCode = 'LINELEVEL' AND l.ResultSetName = 'Data'
LEFT JOIN dbo.ReportSnapshotFile p ON p.SnapshotRunId = runs.SnapshotRunId AND p.ReportCode = @PageCode AND p.ResultSetName = @PageSet
WHERE runs.rn = 1 AND runs.Status <> 'InProgress'
ORDER BY runs.SnapshotDate DESC, runs.LabId;";

        await using var conn = new SqlConnection(_masterConnectionString);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.Add("@LabIds", SqlDbType.NVarChar, 4000).Value = string.Join(",", labIds);
        cmd.Parameters.Add("@LookbackDays", SqlDbType.Int).Value = Math.Max(1, lookbackDays);
        cmd.Parameters.Add("@PageCode", SqlDbType.VarChar, 50).Value = RevenueAnalysisWeeklyInfo.ReportCode;
        cmd.Parameters.Add("@PageSet", SqlDbType.NVarChar, 100).Value = RevenueAnalysisWeeklyInfo.PageResultSet;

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
                r.IsDBNull(12) ? null : r.GetString(12)));
        }
        return weeks;
    }
}