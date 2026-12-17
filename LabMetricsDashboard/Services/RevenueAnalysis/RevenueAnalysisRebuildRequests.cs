using System.Data;
using Microsoft.Data.SqlClient;

namespace LabMetricsDashboard.Services.RevenueAnalysis;

/// <summary>One row of LRNMaster.dbo.RevenueAnalysisRebuildRequest.</summary>
public sealed record RevenueAnalysisRebuildRequest(
    long RequestId, long SnapshotRunId, int? LabId, string LabName, bool RegenerateInsights, string RequestedBy,
    DateTime RequestedOnUtc, string Status, int Attempts, DateTime? CompletedOnUtc, string? Message)
{
    public const string Pending = "Pending";
    public const string Done = "Done";
    public const string Skipped = "Skipped";
    public const string Failed = "Failed";
}

/// <summary>
/// Admin requests to rebuild one week's Revenue Analysis dashboard (script:
/// Database/LRN.SnapshotGenerator/Create_RevenueAnalysisRebuildRequest.sql). The web app files them, LRN.SnapshotGenerator
/// works them. Shared here so the two cannot drift apart. Every read returns nothing (and a request returns false)
/// before the table exists.
/// </summary>
public interface IRevenueAnalysisRebuildRequests
{
    /// <summary>
    /// Files a request for the week's run, or updates the week's Pending one (new requester; RegenerateInsights is kept
    /// on once asked for). False when the table is not installed.
    /// </summary>
    Task<bool> RequestAsync(long snapshotRunId, int? labId, string labName, bool regenerateInsights, string requestedBy, CancellationToken ct);

    /// <summary>The newest request of each of the given runs.</summary>
    Task<IReadOnlyDictionary<long, RevenueAnalysisRebuildRequest>> LatestAsync(IReadOnlyCollection<long> snapshotRunIds, CancellationToken ct);

    /// <summary>Pending requests, oldest first.</summary>
    Task<IReadOnlyList<RevenueAnalysisRebuildRequest>> PendingAsync(CancellationToken ct);

    /// <summary>Counts a try of a Pending request.</summary>
    Task StartAsync(long requestId, CancellationToken ct);

    /// <summary>Closes a request (Done, Skipped or Failed), or leaves it Pending with a message for the next try.</summary>
    Task FinishAsync(long requestId, string status, string? message, CancellationToken ct);
}

public sealed class SqlRevenueAnalysisRebuildRequests : IRevenueAnalysisRebuildRequests
{
    private const string Installed = "IF OBJECT_ID(N'dbo.RevenueAnalysisRebuildRequest', N'U') IS NULL RETURN;";
    private const string Columns =
        "RequestId, SnapshotRunId, LabId, LabName, RegenerateInsights, RequestedBy, RequestedOn, Status, Attempts, CompletedOn, Message";

    private readonly string _connectionString;

    public SqlRevenueAnalysisRebuildRequests(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("DefaultConnection is not configured (LRNMaster).");
    }

    public async Task<bool> RequestAsync(long snapshotRunId, int? labId, string labName, bool regenerateInsights, string requestedBy, CancellationToken ct)
    {
        const string sql = @"
IF OBJECT_ID(N'dbo.RevenueAnalysisRebuildRequest', N'U') IS NULL BEGIN SELECT CAST(0 AS bit); RETURN; END;
SET XACT_ABORT ON;
BEGIN TRAN;
UPDATE dbo.RevenueAnalysisRebuildRequest WITH (UPDLOCK, HOLDLOCK)
SET RegenerateInsights = CASE WHEN @Regenerate = 1 THEN 1 ELSE RegenerateInsights END,
    RequestedBy = @RequestedBy, RequestedOn = SYSUTCDATETIME()
WHERE SnapshotRunId = @SnapshotRunId AND Status = 'Pending';
IF @@ROWCOUNT = 0
    INSERT dbo.RevenueAnalysisRebuildRequest (SnapshotRunId, LabId, LabName, RegenerateInsights, RequestedBy)
    VALUES (@SnapshotRunId, @LabId, @LabName, @Regenerate, @RequestedBy);
COMMIT;
SELECT CAST(1 AS bit);";
        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@SnapshotRunId", SqlDbType.BigInt).Value = snapshotRunId;
        cmd.Parameters.Add("@LabId", SqlDbType.Int).Value = (object?)labId ?? DBNull.Value;
        cmd.Parameters.Add("@LabName", SqlDbType.NVarChar, 100).Value = Cut(labName, 100);
        cmd.Parameters.Add("@Regenerate", SqlDbType.Bit).Value = regenerateInsights;
        cmd.Parameters.Add("@RequestedBy", SqlDbType.NVarChar, 256).Value = Cut(requestedBy, 256);
        await conn.OpenAsync(ct);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    public async Task<IReadOnlyDictionary<long, RevenueAnalysisRebuildRequest>> LatestAsync(IReadOnlyCollection<long> snapshotRunIds, CancellationToken ct)
    {
        if (snapshotRunIds.Count == 0) return new Dictionary<long, RevenueAnalysisRebuildRequest>();
        var sql = Installed + $@"
SELECT {Columns}
FROM (SELECT *, ROW_NUMBER() OVER (PARTITION BY SnapshotRunId ORDER BY RequestId DESC) AS rn
      FROM dbo.RevenueAnalysisRebuildRequest
      WHERE SnapshotRunId IN (SELECT TRY_CAST(value AS bigint) FROM STRING_SPLIT(@Runs, ','))) q
WHERE rn = 1;";
        var rows = await ReadAsync(sql, cmd => cmd.Parameters.Add("@Runs", SqlDbType.NVarChar, -1).Value = string.Join(",", snapshotRunIds), ct);
        return rows.ToDictionary(r => r.SnapshotRunId);
    }

    public Task<IReadOnlyList<RevenueAnalysisRebuildRequest>> PendingAsync(CancellationToken ct) =>
        ReadAsync(Installed + $" SELECT {Columns} FROM dbo.RevenueAnalysisRebuildRequest WHERE Status = 'Pending' ORDER BY RequestId;", _ => { }, ct);

    public async Task StartAsync(long requestId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(
            "UPDATE dbo.RevenueAnalysisRebuildRequest SET Attempts = Attempts + 1 WHERE RequestId = @Id AND Status = 'Pending';", conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@Id", SqlDbType.BigInt).Value = requestId;
        await conn.OpenAsync(ct);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task FinishAsync(long requestId, string status, string? message, CancellationToken ct)
    {
        const string sql = @"
UPDATE dbo.RevenueAnalysisRebuildRequest
SET Status = @Status, Message = @Message,
    CompletedOn = CASE WHEN @Status = 'Pending' THEN NULL ELSE SYSUTCDATETIME() END
WHERE RequestId = @Id AND Status = 'Pending';";
        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@Id", SqlDbType.BigInt).Value = requestId;
        cmd.Parameters.Add("@Status", SqlDbType.VarChar, 20).Value = status;
        cmd.Parameters.Add("@Message", SqlDbType.NVarChar, 1000).Value = message is null ? DBNull.Value : Cut(message, 1000);
        await conn.OpenAsync(ct);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<IReadOnlyList<RevenueAnalysisRebuildRequest>> ReadAsync(string sql, Action<SqlCommand> parameters, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        parameters(cmd);
        await conn.OpenAsync(ct);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<RevenueAnalysisRebuildRequest>();
        while (await r.ReadAsync(ct))
        {
            rows.Add(new RevenueAnalysisRebuildRequest(
                r.GetInt64(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt32(2), r.GetString(3), r.GetBoolean(4), r.GetString(5),
                DateTime.SpecifyKind(r.GetDateTime(6), DateTimeKind.Utc), r.GetString(7), r.GetInt32(8),
                r.IsDBNull(9) ? null : DateTime.SpecifyKind(r.GetDateTime(9), DateTimeKind.Utc),
                r.IsDBNull(10) ? null : r.GetString(10)));
        }
        return rows;
    }

    private static string Cut(string? s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
}
