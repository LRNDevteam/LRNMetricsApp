using System.Diagnostics;
using LabMetricsDashboard.Models;
using LRN.CashForecast;
using LRN.CashForecast.Source;
using Microsoft.Data.SqlClient;

namespace LabMetricsDashboard.Services.CashForecast;

/// <summary>
/// A lab's rows as read (before any mapping) plus the fee schedule they are priced with. Cacheable:
/// <see cref="Map"/> applies a configuration in memory, so editing the mapping does not re-read the lab.
/// </summary>
public sealed record CashForecastSourceData(
    string LabName,
    IReadOnlyList<SourceClaim> Claims,
    IReadOnlyList<SourceLine> Lines,
    IReadOnlyDictionary<string, decimal> FeeSchedule,
    bool IsArwbLab,
    DateTime ReadAtUtc,
    long ReadMilliseconds)
{
    /// <param name="groups">The shared payer groups (payer_group_mode only); null = every payer in Other Payers.</param>
    public SourceLoad Map(LabForecastConfig config, PayerGroupMap? groups = null) =>
        SourceMapper.Map(Claims, Lines, FeeSchedule, config, IsArwbLab, groups);

    /// <summary>The distinct payer names in the lab's claims (as stored), for grouping new payers.</summary>
    public IReadOnlyList<string> PayerNames() => Claims
        .Select(c => c.PayerName?.Trim()).Where(n => !string.IsNullOrEmpty(n)).Select(n => n!)
        .Distinct(StringComparer.Ordinal).ToList();
}

public interface ICashForecastSourceRepository
{
    /// <summary>Reads the lab's claims, lines and AR Workbench queues and the fee schedule (read-only).</summary>
    Task<CashForecastSourceData> ReadAsync(string labName, CancellationToken ct);

    /// <summary>
    /// Reads the lab and maps it with <paramref name="config"/>: the engine's raw schema with the data
    /// checks (design §5).
    /// </summary>
    Task<SourceLoad> LoadAsync(string labName, LabForecastConfig config, CancellationToken ct);
}

/// <summary>
/// The lab database's dbo.ClaimLevelData, dbo.LineLevelData and (when present) dbo.ARWB_Claim, priced
/// with LRNMaster.dbo.FeeSchedule. Read-only. The mapping itself is <see cref="SourceMapper"/>.
/// </summary>
public sealed class SqlCashForecastSourceRepository : ICashForecastSourceRepository
{
    private const int CommandTimeoutSeconds = 600;
    private readonly LabSettings _labSettings;
    private readonly IFeeScheduleRepository _feeSchedule;
    private readonly ILogger<SqlCashForecastSourceRepository> _logger;

    public SqlCashForecastSourceRepository(LabSettings labSettings, IFeeScheduleRepository feeSchedule,
        ILogger<SqlCashForecastSourceRepository> logger)
    {
        _labSettings = labSettings;
        _feeSchedule = feeSchedule;
        _logger = logger;
    }

    public async Task<SourceLoad> LoadAsync(string labName, LabForecastConfig config, CancellationToken ct) =>
        (await ReadAsync(labName, ct)).Map(config);

    public async Task<CashForecastSourceData> ReadAsync(string labName, CancellationToken ct)
    {
        if (!_labSettings.Labs.TryGetValue(labName, out var lab))
            throw new InvalidOperationException($"Lab '{labName}' is not configured or is inactive.");
        if (string.IsNullOrWhiteSpace(lab.DbConnectionString))
            throw new InvalidOperationException($"Lab '{labName}' has no DbConnectionString.");

        var sw = Stopwatch.StartNew();
        var feeRows = await _feeSchedule.GetAllAsync(ct);
        var fees = ToFeeMap(feeRows.Select(r => (r.Hcpcs, r.Rate)));
        var data = await ReadLabAsync(lab.DbConnectionString, ct);

        _logger.LogInformation(
            "Cash forecast source for {Lab}: {Claims} claims, {Lines} lines, {Queues} AR Workbench queues, {Fees} fee-schedule rates in {Ms} ms.",
            labName, data.Claims.Count, data.Lines.Count, data.QueueCount, fees.Count, sw.ElapsedMilliseconds);
        return new CashForecastSourceData(labName, data.Claims, data.Lines, fees, data.IsArwbLab, DateTime.UtcNow, sw.ElapsedMilliseconds);
    }

    internal static IReadOnlyDictionary<string, decimal> ToFeeMap(IEnumerable<(string Hcpcs, decimal Rate)> rows)
    {
        var d = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hcpcs, rate) in rows)
            if (!string.IsNullOrWhiteSpace(hcpcs)) d[hcpcs.Trim().ToUpperInvariant()] = rate;
        return d;
    }

    internal sealed record LabData(List<SourceClaim> Claims, List<SourceLine> Lines, bool IsArwbLab, int QueueCount);

    /// <summary>Reads one lab database. Claims come latest first so <see cref="SourceMapper"/> keeps the latest row of a repeated ClaimID.</summary>
    internal static async Task<LabData> ReadLabAsync(string connectionString, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        // 1. AR Workbench queue per claim, when the lab is on the AR Workbench.
        var queues = new Dictionary<string, string>(StringComparer.Ordinal);
        bool isArwb;
        await using (var probe = new SqlCommand(@"
SELECT CASE WHEN OBJECT_ID(N'dbo.ARWB_Claim', N'U') IS NOT NULL
             AND COL_LENGTH(N'dbo.ARWB_Claim', N'ArQueueId') IS NOT NULL
             AND COL_LENGTH(N'dbo.ARWB_Claim', N'ArSubQueueId') IS NOT NULL THEN 1 ELSE 0 END;", conn))
            isArwb = Convert.ToInt32(await probe.ExecuteScalarAsync(ct)) == 1;

        if (isArwb)
        {
            // ClaimID is unique in ARWB_Claim (UX_ARWB_Claim_ClaimID): one queue per claim.
            const string sql = @"
SELECT LTRIM(RTRIM(ClaimID)) AS ClaimID, COALESCE(ArSubQueueId, ArQueueId) AS QueueKey
FROM   dbo.ARWB_Claim
WHERE  COALESCE(ArSubQueueId, ArQueueId) IS NOT NULL;";
            await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = CommandTimeoutSeconds };
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                queues[r.GetString(0)] = r.GetString(1);
        }

        // Optional columns: not every lab has them (PNC has no PanelType). A missing one reads as NULL.
        var has = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var probe = new SqlCommand(@"
SELECT t.name + N'.' + c.name
FROM   sys.columns c JOIN sys.tables t ON t.object_id = c.object_id
WHERE  SCHEMA_NAME(t.schema_id) = N'dbo' AND t.name IN (N'ClaimLevelData', N'LineLevelData')
  AND  c.name IN (N'PanelType', N'Status', N'WriteOffReason', N'InsertedDateTime', N'PaymentPostedDate', N'CheckDate');", conn))
        await using (var r = await probe.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) has.Add(r.GetString(0));

        // 2. Claims.
        var claims = new List<SourceClaim>();
        var claimSql = ClaimSql(has);
        await using (var cmd = new SqlCommand(claimSql, conn) { CommandTimeout = CommandTimeoutSeconds })
        await using (var r = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct))
        {
            while (await r.ReadAsync(ct))
            {
                var id = Str(r, 0);
                claims.Add(new SourceClaim
                {
                    ClaimId = id,
                    PayerName = Str(r, 1),
                    PayerNameRaw = Str(r, 2),
                    PayerType = Str(r, 3),
                    DateOfService = Str(r, 4),
                    FirstBilledDate = Str(r, 5),
                    ClaimStatus = Str(r, 6),
                    InsurancePayment = Str(r, 7),
                    CheckDate = Str(r, 8),
                    PanelType = Str(r, 9),
                    PanelName = Str(r, 10),
                    DenialCode = Str(r, 11),
                    SalesRep = Str(r, 12),
                    Clinic = Str(r, 13),
                    ReferringProvider = Str(r, 14),
                    Status = Str(r, 15),
                    WriteOffReason = Str(r, 16),
                    IngestedOn = Str(r, 17),
                    ArwbQueue = id is not null && queues.TryGetValue(id.Trim(), out var q) ? q : null,
                });
            }
        }

        // 3. Lines.
        var lines = new List<SourceLine>();
        var lineSql = LineSql(has);
        await using (var cmd = new SqlCommand(lineSql, conn) { CommandTimeout = CommandTimeoutSeconds })
        await using (var r = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, ct))
        {
            while (await r.ReadAsync(ct))
                lines.Add(new SourceLine
                {
                    ClaimId = Str(r, 0), CptCode = Str(r, 1), Units = Str(r, 2), InsurancePayment = Str(r, 3), ChargeAmount = Str(r, 4),
                    Status = Str(r, 5), PaymentPostedDate = Str(r, 6), CheckDate = Str(r, 7),
                });
        }

        return new LabData(claims, lines, isArwb, queues.Count);
    }

    /// <summary>
    /// A column of <paramref name="table"/> as text, or NULL when the lab does not have it. Style 23 turns a
    /// date / datetime column into yyyy-MM-dd and leaves a text column as stored.
    /// </summary>
    private static string Opt(ISet<string> has, string table, string column, bool date = false) =>
        has.Contains(table + "." + column)
            ? date ? $"CONVERT(nvarchar(30), {column}, 23) AS {column}" : $"CAST({column} AS nvarchar(max)) AS {column}"
            : $"CAST(NULL AS nvarchar(1)) AS {column}";

    /// <summary>Claims, latest row first (InsertedDateTime when the lab has it, then RecordId).</summary>
    internal static string ClaimSql(ISet<string> has) => $@"
SELECT ClaimID, PayerName, PayerName_Raw, PayerType, DateofService, FirstBilledDate, ClaimStatus,
       InsurancePayment, CheckDate, {Opt(has, "ClaimLevelData", "PanelType")}, Panelname, DenialCode, SalesRepname, ClinicName, ReferringProvider,
       {Opt(has, "ClaimLevelData", "Status")}, {Opt(has, "ClaimLevelData", "WriteOffReason")}, {Opt(has, "ClaimLevelData", "InsertedDateTime", date: true)}
FROM   dbo.ClaimLevelData
ORDER  BY {(has.Contains("ClaimLevelData.InsertedDateTime") ? "dbo.ClaimLevelData.InsertedDateTime DESC, " : "")}RecordId DESC;";

    internal static string LineSql(ISet<string> has) => $@"
SELECT ClaimID, CPTCode, Units, InsurancePayment, ChargeAmount,
       {Opt(has, "LineLevelData", "Status")}, {Opt(has, "LineLevelData", "PaymentPostedDate", date: true)}, {Opt(has, "LineLevelData", "CheckDate")}
FROM   dbo.LineLevelData;";

    private static string? Str(SqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
