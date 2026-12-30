using LRN.CashForecast;
using Microsoft.Data.SqlClient;

namespace LabMetricsDashboard.Services.CashForecast;

/// <summary>A lab's Cash Forecast configuration as stored, with the version to save against.</summary>
public sealed record CashForecastConfigRecord(
    string LabName,
    LabForecastConfig Config,
    bool IsEnabled,
    int Version,
    DateTime UpdatedOn,
    string? UpdatedBy);

/// <summary>One saved version of a lab's configuration.</summary>
public sealed record CashForecastConfigHistoryRow(
    long HistoryId,
    string LabName,
    int Version,
    string Action,
    bool IsEnabled,
    string ConfigJson,
    DateTime ChangedOn,
    string? ChangedBy);

/// <summary>Someone else saved the lab's configuration after it was read; nothing was written.</summary>
public sealed class CashForecastConfigConflictException(string labName, int? expected, int? actual)
    : Exception(actual is null
        ? $"The Cash Forecast configuration for {labName} no longer exists."
        : expected is null
            ? $"A Cash Forecast configuration for {labName} already exists (version {actual})."
            : $"The Cash Forecast configuration for {labName} was changed by someone else (now version {actual}, you edited version {expected}).")
{
    public string LabName { get; } = labName;
    public int? ExpectedVersion { get; } = expected;
    public int? ActualVersion { get; } = actual;
}

/// <summary>The configuration failed <see cref="LabForecastConfig.Validate"/>; nothing was written.</summary>
public sealed class CashForecastConfigInvalidException(IReadOnlyList<string> errors)
    : Exception("The Cash Forecast configuration is not valid: " + string.Join(" ", errors))
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

public interface ICashForecastConfigRepository
{
    /// <summary>The lab's configuration, or null when it has none yet.</summary>
    Task<CashForecastConfigRecord?> GetAsync(string labName, CancellationToken ct);

    Task<IReadOnlyList<CashForecastConfigRecord>> ListAsync(CancellationToken ct);

    /// <summary>
    /// Saves the configuration and records it in the history, in one transaction. Pass the version that
    /// was read (<paramref name="expectedVersion"/>), or null to create the lab's first configuration.
    /// Returns the new version.
    /// </summary>
    /// <exception cref="CashForecastConfigInvalidException">The configuration does not validate.</exception>
    /// <exception cref="CashForecastConfigConflictException">The stored version is not <paramref name="expectedVersion"/>.</exception>
    Task<int> SaveAsync(string labName, LabForecastConfig config, bool isEnabled, int? expectedVersion, string? user, CancellationToken ct);

    /// <summary>The lab's saved versions, newest first.</summary>
    Task<IReadOnlyList<CashForecastConfigHistoryRow>> GetHistoryAsync(string labName, int top, CancellationToken ct);
}

/// <summary>
/// LRNMaster.dbo.CashForecastLabConfig and …History (Database/CashForecast/LRNMaster/01_CashForecast_LabConfig.sql).
/// </summary>
public sealed class SqlCashForecastConfigRepository : ICashForecastConfigRepository
{
    private const int MaxLabName = 100, MaxUser = 256;
    private readonly string _connectionString;

    public SqlCashForecastConfigRepository(IConfiguration configuration)
        : this(configuration.GetConnectionString("DefaultConnection")
               ?? throw new InvalidOperationException("DefaultConnection is not configured (LRNMaster)."))
    {
    }

    internal SqlCashForecastConfigRepository(string connectionString) => _connectionString = connectionString;

    public async Task<CashForecastConfigRecord?> GetAsync(string labName, CancellationToken ct)
    {
        const string sql = @"
SELECT LabName, ConfigJson, IsEnabled, Version, UpdatedOn, UpdatedBy
FROM   dbo.CashForecastLabConfig
WHERE  LabName = @LabName;";
        var rows = await QueryAsync(sql, ct, new SqlParameter("@LabName", System.Data.SqlDbType.NVarChar, MaxLabName) { Value = LabKey(labName) });
        return rows.Count == 0 ? null : rows[0];
    }

    public Task<IReadOnlyList<CashForecastConfigRecord>> ListAsync(CancellationToken ct) => QueryAsync(@"
SELECT LabName, ConfigJson, IsEnabled, Version, UpdatedOn, UpdatedBy
FROM   dbo.CashForecastLabConfig
ORDER  BY LabName;", ct);

    public async Task<int> SaveAsync(string labName, LabForecastConfig config, bool isEnabled, int? expectedVersion, string? user, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        var lab = LabKey(labName);
        var errors = config.Validate();
        if (errors.Count > 0) throw new CashForecastConfigInvalidException(errors);

        var json = config.ToJson();
        var by = string.IsNullOrWhiteSpace(user) ? null : user.Length <= MaxUser ? user : user[..MaxUser];

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        try
        {
            int newVersion;
            if (expectedVersion is null)
            {
                const string insert = @"
IF EXISTS (SELECT 1 FROM dbo.CashForecastLabConfig WITH (UPDLOCK, HOLDLOCK) WHERE LabName = @LabName)
    SELECT CAST(NULL AS INT);
ELSE
BEGIN
    INSERT INTO dbo.CashForecastLabConfig (LabName, ConfigJson, IsEnabled, Version, CreatedBy, UpdatedBy)
    VALUES (@LabName, @ConfigJson, @IsEnabled, 1, @By, @By);
    SELECT 1;
END";
                var r = await ScalarAsync(insert, conn, tx, ct, lab, json, isEnabled, by, null);
                if (r is null) throw new CashForecastConfigConflictException(lab, null, await CurrentVersionAsync(conn, tx, lab, ct));
                newVersion = 1;
            }
            else
            {
                const string update = @"
UPDATE dbo.CashForecastLabConfig
SET    ConfigJson = @ConfigJson, IsEnabled = @IsEnabled, Version = Version + 1,
       UpdatedOn = SYSUTCDATETIME(), UpdatedBy = @By
OUTPUT inserted.Version
WHERE  LabName = @LabName AND Version = @Expected;";
                var r = await ScalarAsync(update, conn, tx, ct, lab, json, isEnabled, by, expectedVersion);
                if (r is null) throw new CashForecastConfigConflictException(lab, expectedVersion, await CurrentVersionAsync(conn, tx, lab, ct));
                newVersion = r.Value;
            }

            const string history = @"
INSERT INTO dbo.CashForecastLabConfigHistory (LabName, Version, Action, ConfigJson, IsEnabled, ChangedBy)
VALUES (@LabName, @Version, @Action, @ConfigJson, @IsEnabled, @By);";
            await using (var h = new SqlCommand(history, conn, tx) { CommandTimeout = 30 })
            {
                h.Parameters.Add(new SqlParameter("@LabName", System.Data.SqlDbType.NVarChar, MaxLabName) { Value = lab });
                h.Parameters.Add(new SqlParameter("@Version", System.Data.SqlDbType.Int) { Value = newVersion });
                h.Parameters.Add(new SqlParameter("@Action", System.Data.SqlDbType.VarChar, 10) { Value = expectedVersion is null ? "CREATE" : "UPDATE" });
                h.Parameters.Add(new SqlParameter("@ConfigJson", System.Data.SqlDbType.NVarChar, -1) { Value = json });
                h.Parameters.Add(new SqlParameter("@IsEnabled", System.Data.SqlDbType.Bit) { Value = isEnabled });
                h.Parameters.Add(new SqlParameter("@By", System.Data.SqlDbType.NVarChar, MaxUser) { Value = (object?)by ?? DBNull.Value });
                await h.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return newVersion;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<IReadOnlyList<CashForecastConfigHistoryRow>> GetHistoryAsync(string labName, int top, CancellationToken ct)
    {
        const string sql = @"
SELECT TOP (@Top) HistoryId, LabName, Version, Action, IsEnabled, ConfigJson, ChangedOn, ChangedBy
FROM   dbo.CashForecastLabConfigHistory
WHERE  LabName = @LabName
ORDER  BY Version DESC;";
        var rows = new List<CashForecastConfigHistoryRow>();
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 30 };
        cmd.Parameters.Add(new SqlParameter("@Top", System.Data.SqlDbType.Int) { Value = Math.Clamp(top, 1, 1000) });
        cmd.Parameters.Add(new SqlParameter("@LabName", System.Data.SqlDbType.NVarChar, MaxLabName) { Value = LabKey(labName) });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(new CashForecastConfigHistoryRow(r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetString(3),
                r.GetBoolean(4), r.GetString(5), r.GetDateTime(6), r.IsDBNull(7) ? null : r.GetString(7)));
        return rows;
    }

    private async Task<IReadOnlyList<CashForecastConfigRecord>> QueryAsync(string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        var rows = new List<CashForecastConfigRecord>();
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 30 };
        cmd.Parameters.AddRange(parameters);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(new CashForecastConfigRecord(r.GetString(0), LabForecastConfig.Parse(r.GetString(1)), r.GetBoolean(2),
                r.GetInt32(3), r.GetDateTime(4), r.IsDBNull(5) ? null : r.GetString(5)));
        return rows;
    }

    private static async Task<int?> ScalarAsync(string sql, SqlConnection conn, SqlTransaction tx, CancellationToken ct,
        string lab, string json, bool isEnabled, string? by, int? expected)
    {
        await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 30 };
        cmd.Parameters.Add(new SqlParameter("@LabName", System.Data.SqlDbType.NVarChar, MaxLabName) { Value = lab });
        cmd.Parameters.Add(new SqlParameter("@ConfigJson", System.Data.SqlDbType.NVarChar, -1) { Value = json });
        cmd.Parameters.Add(new SqlParameter("@IsEnabled", System.Data.SqlDbType.Bit) { Value = isEnabled });
        cmd.Parameters.Add(new SqlParameter("@By", System.Data.SqlDbType.NVarChar, MaxUser) { Value = (object?)by ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@Expected", System.Data.SqlDbType.Int) { Value = (object?)expected ?? DBNull.Value });
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is null or DBNull ? null : Convert.ToInt32(v);
    }

    private static async Task<int?> CurrentVersionAsync(SqlConnection conn, SqlTransaction tx, string lab, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT Version FROM dbo.CashForecastLabConfig WHERE LabName = @LabName;", conn, tx) { CommandTimeout = 30 };
        cmd.Parameters.Add(new SqlParameter("@LabName", System.Data.SqlDbType.NVarChar, MaxLabName) { Value = lab });
        var v = await cmd.ExecuteScalarAsync(ct);
        return v is null or DBNull ? null : Convert.ToInt32(v);
    }

    private static string LabKey(string labName)
    {
        var lab = labName?.Trim() ?? "";
        if (lab.Length is 0 or > MaxLabName) throw new ArgumentException($"Lab name must be 1–{MaxLabName} characters.", nameof(labName));
        return lab;
    }
}
