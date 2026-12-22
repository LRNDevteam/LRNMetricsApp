using System.Data;
using LRN.Foundry.Shared;
using Microsoft.Data.SqlClient;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>
/// One AI call of the weekly Revenue Analysis Key Insights (one row in <c>LRNMaster.dbo.RevenueInsightRun</c>).
/// Status: <c>ok</c> (passed the checks), <c>retry</c> (failed them, asked again), <c>fallback</c> (failed them on the
/// last try: the page keeps its own insights), <c>error</c> (the call failed), <c>skipped</c> (not called).
/// <see cref="ErrorText"/> holds failure kinds and counts only, never figures or model text.
/// </summary>
public sealed record RevenueInsightRunRow(
    long? SnapshotRunId, string LabName, string WeekFolder, string PageId, int Attempt, string Status,
    string Model, string PromptVersion, FoundryUsage Usage, long DurationMs, string? ErrorText);

public interface IRevenueInsightRunLog
{
    Task WriteAsync(RevenueInsightRunRow row, CancellationToken ct);

    /// <summary>Tokens (prompt + completion) logged since <paramref name="sinceUtc"/>, for the weekly budget (step 9).</summary>
    Task<long> TokensSinceAsync(DateTime sinceUtc, CancellationToken ct);
}

/// <summary>Writes the rows to LRNMaster (script: Database/LRN.SnapshotGenerator/Create_RevenueInsightRun.sql).</summary>
public sealed class SqlRevenueInsightRunLog : IRevenueInsightRunLog
{
    private readonly string _connectionString;

    public SqlRevenueInsightRunLog(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Missing DefaultConnection connection string (LRNMaster). Add the Key Vault secret ConnectionStrings--DefaultConnection.");
    }

    public async Task WriteAsync(RevenueInsightRunRow row, CancellationToken ct)
    {
        const string sql = @"
INSERT INTO dbo.RevenueInsightRun
    (SnapshotRunId, LabName, WeekFolder, PageId, Attempt, Status, Model, PromptVersion,
     PromptTokens, CachedPromptTokens, CompletionTokens, ReasoningTokens, DurationMs, ErrorText)
VALUES
    (@SnapshotRunId, @LabName, @WeekFolder, @PageId, @Attempt, @Status, @Model, @PromptVersion,
     @PromptTokens, @CachedPromptTokens, @CompletionTokens, @ReasoningTokens, @DurationMs, @ErrorText);";

        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@SnapshotRunId", SqlDbType.BigInt).Value = (object?)row.SnapshotRunId ?? DBNull.Value;
        cmd.Parameters.Add("@LabName", SqlDbType.NVarChar, 100).Value = Cut(row.LabName, 100);
        cmd.Parameters.Add("@WeekFolder", SqlDbType.NVarChar, 100).Value = Cut(row.WeekFolder, 100);
        cmd.Parameters.Add("@PageId", SqlDbType.VarChar, 40).Value = Cut(row.PageId, 40);
        cmd.Parameters.Add("@Attempt", SqlDbType.Int).Value = row.Attempt;
        cmd.Parameters.Add("@Status", SqlDbType.VarChar, 20).Value = Cut(row.Status, 20);
        cmd.Parameters.Add("@Model", SqlDbType.NVarChar, 100).Value = Cut(row.Model, 100);
        cmd.Parameters.Add("@PromptVersion", SqlDbType.VarChar, 40).Value = Cut(row.PromptVersion, 40);
        cmd.Parameters.Add("@PromptTokens", SqlDbType.Int).Value = row.Usage.PromptTokens;
        cmd.Parameters.Add("@CachedPromptTokens", SqlDbType.Int).Value = row.Usage.CachedPromptTokens;
        cmd.Parameters.Add("@CompletionTokens", SqlDbType.Int).Value = row.Usage.CompletionTokens;
        cmd.Parameters.Add("@ReasoningTokens", SqlDbType.Int).Value = row.Usage.ReasoningTokens;
        cmd.Parameters.Add("@DurationMs", SqlDbType.BigInt).Value = row.DurationMs;
        cmd.Parameters.Add("@ErrorText", SqlDbType.NVarChar, 1000).Value = row.ErrorText is null ? DBNull.Value : Cut(row.ErrorText, 1000);
        await conn.OpenAsync(ct);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<long> TokensSinceAsync(DateTime sinceUtc, CancellationToken ct)
    {
        const string sql = "SELECT ISNULL(SUM(CAST(PromptTokens AS bigint) + CompletionTokens), 0) FROM dbo.RevenueInsightRun WHERE CreatedOn >= @Since;";
        await using var conn = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@Since", SqlDbType.DateTime2).Value = sinceUtc;
        await conn.OpenAsync(ct);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
    }

    private static string Cut(string? s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
}
