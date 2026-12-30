using System.Data;
using LabMetricsDashboard.Services.CashForecast;
using Microsoft.Data.SqlClient;

namespace LRN.SnapshotGenerator.CashForecast;

/// <summary>The snapshot run of the week a lab's database holds, and whether its Cash Forecast workbook is stored.</summary>
/// <param name="Status">InProgress | Success | Failed: the master file processor's snapshot of the run.</param>
/// <param name="WorkbookBuiltOnUtc">When its CASHFORECAST workbook was indexed; null = not built yet.</param>
public sealed record CashForecastWeek(
    long SnapshotRunId, int LabId, string LabName, string RunId, string WeekFolder, DateTime SnapshotDate,
    string? BlobPrefix, string Status, DateTime? WorkbookBuiltOnUtc);

/// <summary>The LRNMaster snapshot index read of the weekly Cash Forecast build (read-only).</summary>
public sealed class CashForecastWeeklyIndex
{
    private readonly string _masterConnectionString;

    public CashForecastWeeklyIndex(IConfiguration configuration)
    {
        _masterConnectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Missing DefaultConnection connection string (LRNMaster). Add the Key Vault secret ConnectionStrings--DefaultConnection.");
    }

    /// <summary>
    /// The snapshot run of <paramref name="labId"/> with <paramref name="runId"/> (unique per lab: a re-run of the same RunId
    /// replaces its row), or null when the master file processor has not indexed that run yet.
    /// </summary>
    public async Task<CashForecastWeek?> FindRunAsync(int labId, string runId, CancellationToken ct)
    {
        const string sql = @"
SELECT TOP 1 r.SnapshotRunId, r.LabId, r.LabName, r.RunId, r.WeekFolder, r.SnapshotDate, r.BlobPrefix, r.Status,
       (SELECT MAX(f.CreatedOn) FROM dbo.ReportSnapshotFile f
        WHERE f.SnapshotRunId = r.SnapshotRunId AND f.ReportCode = @Code AND f.ResultSetName = @Set)
FROM dbo.ReportSnapshotRun r
WHERE r.LabId = @LabId AND r.RunId = @RunId
ORDER BY r.CreatedOn DESC, r.SnapshotRunId DESC;";

        await using var conn = new SqlConnection(_masterConnectionString);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@LabId", SqlDbType.Int).Value = labId;
        cmd.Parameters.Add("@RunId", SqlDbType.NVarChar, 64).Value = runId.Trim();
        cmd.Parameters.Add("@Code", SqlDbType.VarChar, 50).Value = CashForecastWeeklyInfo.ReportCode;
        cmd.Parameters.Add("@Set", SqlDbType.NVarChar, 100).Value = CashForecastWeeklyInfo.ResultSet;
        await conn.OpenAsync(ct);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new CashForecastWeek(
            r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetString(3).Trim(), r.GetString(4).Trim(), r.GetDateTime(5),
            r.IsDBNull(6) ? null : r.GetString(6), r.GetString(7),
            r.IsDBNull(8) ? null : DateTime.SpecifyKind(r.GetDateTime(8), DateTimeKind.Utc));
    }
}
