using System.Data;
using LabMetricsDashboard.Services.ReportSnapshots;
using LabMetricsDashboard.Services.RevenueAnalysis;
using Microsoft.Data.SqlClient;

namespace LabMetricsDashboard.Services.CashForecast;

/// <summary>One stored weekly Cash Forecast workbook (the latest run of its week).</summary>
public sealed record CashForecastWeeklyRow(
    long SnapshotFileId, long SnapshotRunId, int LabId, string LabName, string RunId, string WeekFolder,
    DateTime SnapshotDate, long SizeBytes, DateTime BuiltOn, CashForecastWeeklyInfo? Info, string BlobPath);

/// <summary>The weekly workbooks LRN.SnapshotGenerator stores (plan Part 13), for the Cash Forecast page.</summary>
public interface ICashForecastWeeklyWorkbooks
{
    /// <summary>The lab's newest <paramref name="weeks"/> workbooks, newest first; empty when there are none or the index is not installed.</summary>
    Task<IReadOnlyList<CashForecastWeeklyRow>> ListAsync(string labKey, string? labDisplayName, int weeks, CancellationToken ct);

    /// <summary>A workbook's index entry and bytes, or null when the id is not a Cash Forecast workbook of this lab (or is gone).</summary>
    Task<(CashForecastWeeklyRow Row, byte[] Bytes)?> ReadAsync(string labKey, string? labDisplayName, long snapshotFileId, CancellationToken ct);
}

/// <summary>Reads LRNMaster's snapshot index (read-only) and the snapshot container through <see cref="IReportSnapshotFileStore"/>.</summary>
public sealed class CashForecastWeeklyWorkbooks : ICashForecastWeeklyWorkbooks
{
    /// <summary>The weekly workbook is a few hundred KB; anything far larger is not one of ours.</summary>
    private const long MaxBytes = 50L * 1024 * 1024;

    private readonly string _connectionString;
    private readonly IReportSnapshotFileStore _store;

    public CashForecastWeeklyWorkbooks(IConfiguration configuration, IReportSnapshotFileStore store)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("DefaultConnection is not configured (LRNMaster).");
        _store = store;
    }

    public async Task<IReadOnlyList<CashForecastWeeklyRow>> ListAsync(string labKey, string? labDisplayName, int weeks, CancellationToken ct)
    {
        var rows = await QueryAsync(null, ct);
        return rows.Where(r => RevenueAnalysisWeeklyPages.LabMatches(r.LabName, labKey, labDisplayName))
            .OrderByDescending(r => r.SnapshotDate).ThenByDescending(r => r.BuiltOn)
            .Take(Math.Max(1, weeks))
            .ToList();
    }

    public async Task<(CashForecastWeeklyRow Row, byte[] Bytes)?> ReadAsync(string labKey, string? labDisplayName, long snapshotFileId, CancellationToken ct)
    {
        var row = (await QueryAsync(snapshotFileId, ct)).FirstOrDefault();
        if (row is null || !RevenueAnalysisWeeklyPages.LabMatches(row.LabName, labKey, labDisplayName) || row.SizeBytes > MaxBytes)
            return null;
        return (row, await _store.ReadAsync(row.BlobPath, ct));
    }

    // The latest run of each week only (a re-run replaces it), as Revenue Analysis lists its pages.
    private async Task<List<CashForecastWeeklyRow>> QueryAsync(long? fileId, CancellationToken ct)
    {
        const string sql = @"
IF OBJECT_ID(N'dbo.ReportSnapshotRun', N'U') IS NULL OR OBJECT_ID(N'dbo.ReportSnapshotFile', N'U') IS NULL
    RETURN;
EXEC sp_executesql N'
WITH runs AS (
    SELECT r.SnapshotRunId, r.LabId, r.LabName, r.RunId, r.WeekFolder, r.SnapshotDate,
           ROW_NUMBER() OVER (PARTITION BY r.LabId, LTRIM(RTRIM(r.WeekFolder)) ORDER BY r.CreatedOn DESC, r.SnapshotRunId DESC) AS RunRank
    FROM dbo.ReportSnapshotRun r)
SELECT f.SnapshotFileId, runs.SnapshotRunId, runs.LabId, runs.LabName, runs.RunId, runs.WeekFolder, runs.SnapshotDate,
       f.SizeBytes, f.CreatedOn, f.SchemaJson, f.BlobPath
FROM runs
JOIN dbo.ReportSnapshotFile f ON f.SnapshotRunId = runs.SnapshotRunId AND f.ReportCode = @Code AND f.ResultSetName = @Set
WHERE runs.RunRank = 1 AND (@FileId IS NULL OR f.SnapshotFileId = @FileId);',
N'@Code varchar(50), @Set nvarchar(100), @FileId bigint', @Code = @Code, @Set = @Set, @FileId = @FileId;";

        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@Code", SqlDbType.VarChar, 50).Value = CashForecastWeeklyInfo.ReportCode;
        cmd.Parameters.Add("@Set", SqlDbType.NVarChar, 100).Value = CashForecastWeeklyInfo.ResultSet;
        cmd.Parameters.Add("@FileId", SqlDbType.BigInt).Value = (object?)fileId ?? DBNull.Value;
        await conn.OpenAsync(ct);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<CashForecastWeeklyRow>();
        while (await r.ReadAsync(ct))
        {
            rows.Add(new CashForecastWeeklyRow(
                r.GetInt64(0), r.GetInt64(1), r.GetInt32(2), r.GetString(3), r.GetString(4).Trim(), r.GetString(5).Trim(),
                r.GetDateTime(6), r.GetInt64(7), r.GetDateTime(8), CashForecastWeeklyInfo.Parse(r.IsDBNull(9) ? null : r.GetString(9)), r.GetString(10)));
        }
        return rows;
    }
}
