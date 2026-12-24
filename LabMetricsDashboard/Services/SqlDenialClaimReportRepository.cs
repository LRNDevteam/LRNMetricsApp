using System.Data;
using System.Globalization;
using LabMetricsDashboard.Models;
using Microsoft.Data.SqlClient;

namespace LabMetricsDashboard.Services;

/// <summary>
/// How far a lab's <c>ClaimLevelData</c> is loaded: the newest WeekFolder as stored
/// ("09.09.2026 - 09.15.2026"), its parsed end date, and the run that loaded it.
/// </summary>
public sealed record ClaimDataWeekRange(string? WeekFolder, DateTime? LoadedThrough, string? RunId = null)
{
    public static readonly ClaimDataWeekRange None = new(null, null, null);

    public bool HasRange => !string.IsNullOrWhiteSpace(WeekFolder);
}

public interface IDenialClaimReportRepository
{
    /// <summary>
    /// The aggregated denial groups the Monthly and Weekly summaries are built from, straight out
    /// of the lab's own dbo.ClaimLevelData.
    /// </summary>
    /// <param name="dateColumn">
    /// The ClaimLevelData column that dates each claim (LabConfig:DenialSummaryDateColumn, e.g.
    /// CheckDate for Beech Tree). Null, or a column the table does not have, uses the Denial Date.
    /// </param>
    /// <param name="balanceColumn">
    /// The ClaimLevelData column the balance is read from (LabConfig:DenialSummaryBalanceColumn, e.g.
    /// TotalInsuranceBalance for Analyze Pathology). Null, or a column the table does not have, uses
    /// InsuranceBalance.
    /// </param>
    Task<IReadOnlyList<DenialSummaryGroup>> GetDenialSummaryAsync(string connectionString, string? dateColumn, string? balanceColumn, CancellationToken ct);

    /// <summary>
    /// How far the lab's claim data is loaded: the newest <c>ClaimLevelData.WeekFolder</c> as it is
    /// stored, and its parsed range end. Both null when the column is absent or unparseable.
    /// </summary>
    /// <remarks>
    /// The weekly summary picks its columns from the newest week-starts present in the DENIAL
    /// dates, which runs ahead of the load: a single denial stamped inside the current week opens a
    /// column for a week nothing was loaded for, and pushes the oldest real week off the other end.
    /// Clamping to the loaded-through date is what keeps the four columns on the four weeks the data
    /// covers. The raw folder text is kept so the page can show the range it is reporting on.
    /// </remarks>
    Task<ClaimDataWeekRange> GetClaimDataWeekRangeAsync(string connectionString, CancellationToken ct);

    /// <summary>
    /// A page of denied claims for the Claim Level tab, filtered to a denial code and optionally an
    /// insurance.
    /// </summary>
    Task<DenialClaimPage> GetClaimRowsAsync(string connectionString, IReadOnlyList<string> columns,
        string? denialCode, string? payerName, int page, int pageSize, string? balanceColumn, CancellationToken ct);

    /// <summary>
    /// The SELECT behind the download's Denial Claim Level sheet: every denied claim with an
    /// insurance balance outstanding, carrying the lab's claim-level columns. Null when the lab
    /// has no claim-level table or no DenialCode column.
    /// </summary>
    Task<DeniedClaimExportQuery?> BuildDeniedClaimExportQueryAsync(
        string connectionString, IReadOnlyList<string> columns, string? balanceColumn, CancellationToken ct);

    /// <summary>Runs <paramref name="query"/> into memory - for the page's direct download only.</summary>
    Task<DataTable> ReadDeniedClaimsAsync(string connectionString, DeniedClaimExportQuery query, CancellationToken ct);

    /// <summary>The insight rows on one tab - Current or Previous.</summary>
    Task<IReadOnlyList<DenialInsightRow>> GetInsightsAsync(string connectionString, string bucket, CancellationToken ct);

    /// <summary>Row counts per tab, without loading the rows.</summary>
    Task<IReadOnlyDictionary<string, int>> GetInsightCountsAsync(string connectionString, CancellationToken ct);

    /// <summary>
    /// Every Category value already stored for the lab, across all tabs and Archive, for the edit
    /// dropdown. Distinct ignoring case, blanks excluded, sorted.
    /// </summary>
    Task<IReadOnlyList<string>> GetInsightCategoriesAsync(string connectionString, CancellationToken ct);

    /// <summary>
    /// Upsert by (Bucket, WeekStart, DenialCode, PayerName) - a template row's identity. An import
    /// passes <paramref name="importBatchId"/>, which is stamped on every row it inserts or refreshes
    /// so <see cref="DeleteInsightImportAsync"/> can take that upload back out.
    /// </summary>
    Task<DenialInsightUploadResult> SaveInsightsAsync(string connectionString, IReadOnlyList<DenialInsightRow> rows, string userName, CancellationToken ct, Guid? importBatchId = null);

    /// <summary>Logs one workbook import, so it can be listed and undone later.</summary>
    Task RecordInsightImportAsync(string connectionString, DenialInsightImportInfo import, CancellationToken ct);

    /// <summary>
    /// The newest import into <paramref name="bucket"/> that has not been undone, with how many of its
    /// rows are still on that tab. Null when there is none.
    /// </summary>
    Task<DenialInsightImportInfo?> GetLastInsightImportAsync(string connectionString, string bucket, CancellationToken ct);

    /// <summary>
    /// Deletes the rows one import wrote that are still on <paramref name="bucket"/>, and marks the import
    /// undone. Refuses (returns null) unless <paramref name="batchId"/> is still the newest import on
    /// that tab, so a stale page cannot delete an older upload than the one it showed.
    /// </summary>
    Task<int?> DeleteInsightImportAsync(string connectionString, string bucket, Guid batchId, string userName, CancellationToken ct);

    /// <summary>Deletes one insight row by its id. Returns false when the row was already gone.</summary>
    Task<bool> DeleteInsightAsync(string connectionString, long id, CancellationToken ct);

    /// <summary>Replaces a whole tab's rows - used by an import, which is a full replace of that week.</summary>
    Task<int> ClearBucketAsync(string connectionString, string bucket, CancellationToken ct);

    /// <summary>Copies Current Week onto Previous Week, replacing whatever Previous held.</summary>
    Task<int> CopyCurrentToPreviousAsync(string connectionString, string userName, CancellationToken ct);

    /// <summary>
    /// Rolls the existing Current Week into Previous Week and archives anything beyond the retained
    /// weeks. Used by an import that is NOT replacing the current week.
    /// </summary>
    Task<DenialInsightRollResult> RollCurrentToPreviousAsync(string connectionString, string userName, CancellationToken ct);
}

/// <summary>A ready-to-run SELECT and the columns it returns, in order.</summary>
public sealed record DeniedClaimExportQuery(string Sql, IReadOnlyList<string> Columns);

/// <summary>What an import's roll-forward moved, reported back on the page.</summary>
public sealed record DenialInsightRollResult(int RolledToPrevious, int Archived);

/// <summary>One Denial Insight workbook import (dbo.DenialClaimLevelInsightImport).</summary>
public sealed record DenialInsightImportInfo(
    Guid BatchId,
    string Bucket,
    DateTime WeekStart,
    string Mode,
    string? FileName,
    int RowCount,
    string? ImportedBy,
    DateTime ImportedOn)
{
    /// <summary>Rows of this import still on its tab - what an undo would delete now.</summary>
    public int LiveRowCount { get; init; }
}

/// <summary>
/// One page of claim rows, as name/value pairs keyed by the column the catalog asked for. Kept
/// untyped because the column set is per-lab configuration, not a fixed shape.
/// </summary>
public sealed record DenialClaimPage(
    IReadOnlyList<IReadOnlyDictionary<string, string>> Rows,
    IReadOnlyList<string> Columns,
    int TotalFiltered,
    int TotalAll)
{
    /// <summary>
    /// Why a filtered result came back empty, worked out only when it does. Each filter is counted
    /// on its own, so the page can say which one eliminated everything instead of leaving the user
    /// to guess - the failure this was written for looked identical whichever filter was at fault.
    /// </summary>
    public DenialClaimDiagnosis? Diagnosis { get; init; }
}

/// <param name="MatchingCode">Denied rows matching the denial code alone.</param>
/// <param name="MatchingPayer">Denied rows matching the insurance alone.</param>
/// <param name="NormalizedPopulated">
/// Denied rows that actually carry a DenialCodeNormalized value. Zero means the column exists but
/// the claim-level import has not run since it was added.
/// </param>
/// <param name="SamplePayers">Insurance names present on rows matching the code, to compare against.</param>
public sealed record DenialClaimDiagnosis(
    int MatchingCode,
    int MatchingPayer,
    int NormalizedPopulated,
    IReadOnlyList<string> SamplePayers);

/// <summary>
/// Denial Claim Report data access, straight against each lab's own database.
///
/// <para>Reads <c>dbo.ClaimLevelData</c> for the denial summaries, and owns
/// <c>dbo.DenialClaimLevelInsight</c>, the per-lab table holding the insight rows a client imports
/// and edits. The two stay distinct by design: importing insights never writes to, or recalculates,
/// claim-level data.</para>
///
/// <para>Column selection is probed rather than assumed - lab databases differ in which optional
/// ClaimLevelData columns they carry, so a lab missing one gets a blank for it instead of a failed
/// query.</para>
/// </summary>
public sealed class SqlDenialClaimReportRepository : IDenialClaimReportRepository
{
    private readonly ILogger<SqlDenialClaimReportRepository> _logger;

    public SqlDenialClaimReportRepository(ILogger<SqlDenialClaimReportRepository> logger) => _logger = logger;

    // ── Denial summary ────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<DenialSummaryGroup>> GetDenialSummaryAsync(string connectionString, string? dateColumn, string? balanceColumn, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        if (!await TableExistsAsync(conn, "ClaimLevelData", ct)) return Array.Empty<DenialSummaryGroup>();

        var cols = await GetColumnsAsync(conn, "ClaimLevelData", ct);
        if (!cols.Contains("DenialCode")) return Array.Empty<DenialSummaryGroup>();

        var balanceExpr = BalanceExpr(cols, balanceColumn);
        if (!string.IsNullOrWhiteSpace(balanceColumn) && ResolveBalanceColumn(cols, balanceColumn) is null)
        {
            _logger.LogWarning(
                "Denial summary: configured balance column '{Column}' is not on ClaimLevelData; using InsuranceBalance.",
                balanceColumn);
        }

        // PayerName_Raw is the payer as the lab billed it, and it is the column the requirements
        // name for the Top Insurance rows. PayerName is the mapped/cleaned variant and is only a
        // fallback, for a lab whose claim-level table does not carry the raw one.
        var payerCol = FirstPresent(cols, "PayerName_Raw", "PayerName") ?? "DenialCode";
        var claimIdCol = FirstPresent(cols, "ClaimID", "ClaimId", "VisitNumber", "AccessionNo");

        // A lab that has not yet run the new claim-level import has neither derived column. The
        // summary still works - it falls back to the raw code and an empty description - rather than
        // showing the lab an error it cannot act on.
        var useNormalized = cols.Contains("DenialCodeNormalized")
            && await HasNormalizedValuesAsync(conn, ct);

        var normalizedExpr = useNormalized
            ? "LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(400), [DenialCodeNormalized]), '')))"
            : "LTRIM(RTRIM(CONVERT(nvarchar(400), [DenialCode])))";

        // Once the Master File Processor has filled DenialCodeNormalized, a denied claim with a
        // blank normalized code is one whose every code was deliberately left out (CO/PR/PI 1, 2,
        // 3, 253, 45), so it is not counted. Before the first fill the raw code stands in instead.
        var normalizedFilter = useNormalized
            ? "AND   LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(400), [DenialCodeNormalized]), ''))) <> ''"
            : string.Empty;

        var descriptionExpr = cols.Contains("DenialDescription")
            ? "ISNULL(CONVERT(nvarchar(4000), [DenialDescription]), '')"
            : "CAST('' AS nvarchar(4000))";

        // COUNT(DISTINCT ClaimId) needs a claim identifier. Without one, every row is its own claim -
        // which is what COUNT(*) says, and is the honest answer for a table with no claim key.
        var claimKeyExpr = claimIdCol is null
            ? "CAST(NULL AS nvarchar(255))"
            : $"LTRIM(RTRIM(CONVERT(nvarchar(255), [{claimIdCol}])))";
        var claimCountExpr = claimIdCol is null ? "COUNT_BIG(1)" : "COUNT(DISTINCT ClaimKey)";

        // A lab configured to report on its own claim column (Beech Tree: CheckDate) is dated by that
        // column alone. The name is matched against the table's real columns first, so only a column
        // that exists - spelled as the table spells it - ever reaches the SQL.
        var configuredDate = string.IsNullOrWhiteSpace(dateColumn)
            ? null
            : cols.FirstOrDefault(c => string.Equals(c, dateColumn.Trim(), StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrWhiteSpace(dateColumn) && configuredDate is null)
        {
            _logger.LogWarning(
                "Denial summary: configured date column '{Column}' is not on ClaimLevelData; using the Denial Date.",
                dateColumn);
        }

        var (denialDateExpr, lineDateJoin) = configuredDate is not null
            ? ($"TRY_CONVERT(date, cld.[{configuredDate.Replace("]", "]]")}])", string.Empty)
            : await BuildDenialDateSourceAsync(conn, cols, claimIdCol, ct);

        // TRY_CONVERT rather than CAST: a lab whose InsuranceBalance is stored as text with a
        // currency symbol would fail the whole query on CAST. TRY_CONVERT yields NULL, and NULL is
        // excluded by "> 0" - the same rows are kept, without the query ever erroring.
        //
        // The row expressions are worked out once in the inner SELECT and grouped on by name, so the
        // denial date - which may come from a join - is not repeated in the GROUP BY.
        var sql = $@"
SELECT  PayerName, DenialCodeNormalized, DenialDescription, DenialDate,
        {claimCountExpr}      AS ClaimCount,
        SUM(InsuranceBalance) AS InsuranceBalance
FROM (
    SELECT  LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(255), [{payerCol}]), ''))) AS PayerName,
            {normalizedExpr}                                              AS DenialCodeNormalized,
            {descriptionExpr}                                             AS DenialDescription,
            {denialDateExpr}                                              AS DenialDate,
            {claimKeyExpr}                                                AS ClaimKey,
            {balanceExpr}                                                 AS InsuranceBalance
    FROM    dbo.ClaimLevelData AS cld
    {lineDateJoin}
    WHERE   [DenialCode] IS NOT NULL
      AND   LTRIM(RTRIM(CONVERT(nvarchar(255), [DenialCode]))) <> ''
      AND   {balanceExpr} > 0
      {normalizedFilter}
) AS d
GROUP BY PayerName, DenialCodeNormalized, DenialDescription, DenialDate;";

        var rows = new List<DenialSummaryGroup>();
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 300 };
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        while (await reader.ReadAsync(ct))
        {
            rows.Add(new DenialSummaryGroup
            {
                PayerName = reader.GetString(0),
                DenialCodeNormalized = reader.GetString(1),
                DenialDescription = reader.GetString(2),
                DenialDate = reader.IsDBNull(3) ? null : reader.GetDateTime(3),
                ClaimCount = reader.IsDBNull(4) ? 0 : Convert.ToInt32(reader.GetValue(4)),
                InsuranceBalance = reader.IsDBNull(5) ? 0m : reader.GetDecimal(5)
            });
        }

        return rows;
    }

    /// <summary>
    /// Where each denied claim's denial date comes from, which is what places it in a Monthly or
    /// Weekly column: the expression to select, and the join (if any) it needs.
    /// </summary>
    /// <remarks>
    /// <para>Cove's ClaimLevelData carries DenialDate itself, and that stays the first choice. Most
    /// labs' claim tables do not - Augustus, Beech Tree, Certus, NorthWest, PCR Labs of America,
    /// Phi Life and Rising Tides only have it on LineLevelData - and reading the claim column
    /// unconditionally failed the whole summary for them with "Invalid column name 'DenialDate'",
    /// so their Monthly and Weekly tabs never loaded.</para>
    /// <para>So the claim takes the latest DenialDate of its denied lines, joined on the claim id.
    /// It is also the fallback where the claim column exists but a row's value is blank, so a lab
    /// that half-populates the claim column still dates those claims.</para>
    /// </remarks>
    private async Task<(string DateExpr, string Join)> BuildDenialDateSourceAsync(
        SqlConnection conn, HashSet<string> claimCols, string? claimIdCol, CancellationToken ct)
    {
        var claimDate = claimCols.Contains("DenialDate") ? "TRY_CONVERT(date, [DenialDate])" : null;

        string? lineDate = null;
        var join = string.Empty;

        if (claimIdCol is not null && await TableExistsAsync(conn, "LineLevelData", ct))
        {
            var lineCols = await GetColumnsAsync(conn, "LineLevelData", ct);
            var lineIdCol = lineCols.Contains(claimIdCol)
                ? claimIdCol
                : FirstPresent(lineCols, "ClaimID", "ClaimId", "VisitNumber", "AccessionNo");

            if (lineIdCol is not null && lineCols.Contains("DenialDate"))
            {
                // Only lines that were actually denied, where the line table says so.
                var deniedLine = lineCols.Contains("DenialCode")
                    ? "AND LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(255), [DenialCode]), ''))) <> ''"
                    : string.Empty;

                // Aliases named so they cannot collide with a ClaimLevelData column, which the
                // outer query still references unqualified.
                join = $@"LEFT JOIN (
        SELECT  LTRIM(RTRIM(CONVERT(nvarchar(255), [{lineIdCol}]))) AS LineClaimKey,
                MAX(TRY_CONVERT(date, [DenialDate]))                AS LineDenialDate
        FROM    dbo.LineLevelData
        WHERE   TRY_CONVERT(date, [DenialDate]) IS NOT NULL
                {deniedLine}
        GROUP BY LTRIM(RTRIM(CONVERT(nvarchar(255), [{lineIdCol}])))
    ) AS ldd ON ldd.LineClaimKey = LTRIM(RTRIM(CONVERT(nvarchar(255), cld.[{claimIdCol}])))";

                lineDate = "ldd.LineDenialDate";
            }
        }

        var expr = (claimDate, lineDate) switch
        {
            ({ } c, { } l) => $"COALESCE({c}, {l})",
            ({ } c, null) => c,
            (null, { } l) => l,
            _ => "CAST(NULL AS date)"
        };

        if (claimDate is null && lineDate is null)
        {
            // Not an error: every claim lands in Monthly's "Other Periods" and Weekly is empty,
            // which is the truth for a lab with no denial dates anywhere.
            _logger.LogWarning(
                "Denial summary: neither ClaimLevelData nor LineLevelData has a usable DenialDate; "
                + "claims cannot be placed in a month or week.");
        }

        return (expr, join);
    }

    /// <inheritdoc />
    public async Task<ClaimDataWeekRange> GetClaimDataWeekRangeAsync(string connectionString, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        if (!await TableExistsAsync(conn, "ClaimLevelData", ct)) return ClaimDataWeekRange.None;

        var cols = await GetColumnsAsync(conn, "ClaimLevelData", ct);
        if (!cols.Contains("WeekFolder")) return ClaimDataWeekRange.None;

        // WeekFolder is text in "MM.dd.yyyy - MM.dd.yyyy" form, so MAX() on the column would sort
        // lexically and put "12.01.2025" after "09.15.2026". The distinct list is one row per loaded
        // week - a handful - so it is parsed here instead.
        //
        // RunId comes back with it so the header can name the run behind the figures, the way
        // Production Report does. A week can carry more than one run when a load is repeated;
        // MAX picks the newest, because the id is "R<yyyyMMdd><lab><seq>" and so sorts by date.
        // A lab whose table predates the column simply gets no run id rather than a failed query.
        var runIdExpr = cols.Contains("RunId")
            ? "MAX(LTRIM(RTRIM(CONVERT(nvarchar(100), [RunId]))))"
            : "CAST(NULL AS nvarchar(100))";

        var sql = $@"
SELECT  LTRIM(RTRIM(CONVERT(nvarchar(100), [WeekFolder]))) AS WeekFolder,
        {runIdExpr}                                        AS RunId
FROM    dbo.ClaimLevelData
WHERE   [WeekFolder] IS NOT NULL
  AND   LTRIM(RTRIM(CONVERT(nvarchar(100), [WeekFolder]))) <> ''
GROUP BY LTRIM(RTRIM(CONVERT(nvarchar(100), [WeekFolder])));";

        DateTime? latest = null;
        string? latestFolder = null;
        string? latestRunId = null;

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(0)) continue;

            var folder = reader.GetString(0);
            if (AnalysisRangeInfo.TryParseWeekRangeEnd(folder, out var end)
                && (latest is null || end > latest.Value))
            {
                latest = end;
                latestFolder = folder;
                latestRunId = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }

        return new ClaimDataWeekRange(latestFolder, latest, latestRunId);
    }

    // ── Claim Level tab ───────────────────────────────────────────────────────

    /// <summary>
    /// The denied claims behind a denial insight row.
    /// </summary>
    /// <remarks>
    /// <para>Queried here rather than through the Dashboard's claim repository on purpose. That one
    /// routes through <c>usp_GetClaimLevelDetails</c> or a CSV depending on the lab's
    /// <c>LineClaimEnable</c> flag, and matches the denial code with <c>LIKE '%code%'</c> against the
    /// RAW column - so a drill-through on a normalized code could return nothing at all, or return
    /// 145 when asked for 45.</para>
    /// <para>This matches <c>DenialCodeNormalized</c> as a whole token, so "45" finds the claim
    /// whose cell reads "10, 45, 189" and does not find 145. The payer is compared on a stripped,
    /// upper-cased form of BOTH payer columns, because the insight workbook spells the payer the way
    /// the client writes it and the claim table may hold either the raw or the mapped name.</para>
    /// </remarks>
    public async Task<DenialClaimPage> GetClaimRowsAsync(
        string connectionString, IReadOnlyList<string> columns,
        string? denialCode, string? payerName, int page, int pageSize, string? balanceColumn, CancellationToken ct)
    {
        var empty = new DenialClaimPage(Array.Empty<IReadOnlyDictionary<string, string>>(),
                                        Array.Empty<string>(), 0, 0);

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        if (!await TableExistsAsync(conn, "ClaimLevelData", ct)) return empty;

        var present = await GetColumnsAsync(conn, "ClaimLevelData", ct);
        if (!present.Contains("DenialCode")) return empty;

        var balanceExpr = BalanceExpr(present, balanceColumn);
        // CoreBio Denial Summary keeps InsuranceBalance >= 1. Other labs keep balance > 0.
        var balanceFilter = string.Equals(conn.Database, "CoreBio", StringComparison.OrdinalIgnoreCase)
            ? $"{balanceExpr} >= 1"
            : $"{balanceExpr} > 0";

        // Only the catalog columns this lab's table actually carries. A column configured but never
        // loaded would otherwise fail the whole query with "Invalid column name".
        var selected = columns.Where(present.Contains).ToList();
        if (selected.Count == 0) selected.Add("DenialCode");

        var selectList = string.Join(", ", selected.Select(c => $"[{c}]"));

        // Denied, with money still outstanding - the same population every figure on this page is
        // counted from, so a drill-through ties back to the number that was clicked.
        var where = new List<string>
        {
            "[DenialCode] IS NOT NULL",
            "LTRIM(RTRIM(CONVERT(nvarchar(255), [DenialCode]))) <> ''",
            balanceFilter
        };

        var codeMatch = BuildDenialCodeMatch(present);
        if (!string.IsNullOrWhiteSpace(denialCode)) where.Add(codeMatch);

        var payerColumns = new[] { "PayerName_Raw", "PayerName" }.Where(present.Contains).ToList();
        var hasPayerFilter = !string.IsNullOrWhiteSpace(payerName) && payerColumns.Count > 0;

        if (hasPayerFilter)
        {
            // Spacing, punctuation and case drift between the workbook and the claim table, so the
            // comparison strips all three rather than demanding an exact string.
            var comparisons = payerColumns.Select(c =>
                $"REPLACE(REPLACE(REPLACE(UPPER(ISNULL(CONVERT(nvarchar(255), [{c}]), '')), ' ', ''), '.', ''), ',', '') = @Payer");

            where.Add($"({string.Join(" OR ", comparisons)})");
        }

        var filter = string.Join("\n  AND ", where);

        // ORDER BY is required by OFFSET/FETCH. Highest balance first - the claims worth working.
        var orderBy = present.Contains("InsuranceBalance") || ResolveBalanceColumn(present, balanceColumn) is not null
            ? $"ISNULL({balanceExpr}, 0) DESC"
            : "(SELECT NULL)";

        var sql = $@"
SELECT COUNT_BIG(1) FROM dbo.ClaimLevelData
WHERE [DenialCode] IS NOT NULL
  AND LTRIM(RTRIM(CONVERT(nvarchar(255), [DenialCode]))) <> ''
  AND {balanceFilter};

SELECT COUNT_BIG(1) FROM dbo.ClaimLevelData WHERE {filter};

SELECT {selectList}
FROM   dbo.ClaimLevelData
WHERE  {filter}
ORDER BY {orderBy}
OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;";

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 300 };
        cmd.Parameters.Add("@Code", SqlDbType.NVarChar, 400).Value = CodeKey(denialCode);
        cmd.Parameters.Add("@Payer", SqlDbType.NVarChar, 255).Value =
            hasPayerFilter ? PayerKey(payerName!) : (object)DBNull.Value;
        cmd.Parameters.Add("@Offset", SqlDbType.Int).Value = Math.Max(0, (page - 1) * pageSize);
        cmd.Parameters.Add("@PageSize", SqlDbType.Int).Value = pageSize;

        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var totalAll = await reader.ReadAsync(ct) ? Convert.ToInt32(reader.GetValue(0)) : 0;
        await reader.NextResultAsync(ct);
        var totalFiltered = await reader.ReadAsync(ct) ? Convert.ToInt32(reader.GetValue(0)) : 0;
        await reader.NextResultAsync(ct);

        var rows = new List<IReadOnlyDictionary<string, string>>();
        while (await reader.ReadAsync(ct))
        {
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i)
                    ? string.Empty
                    : reader.GetValue(i)?.ToString()?.Trim() ?? string.Empty;
            }
            rows.Add(row);
        }

        var result = new DenialClaimPage(rows, selected, totalFiltered, totalAll);

        // Only when it matters. This is a second pass over the denied rows, which is not worth
        // paying for on a result that already has something in it.
        if (totalFiltered == 0 && (!string.IsNullOrWhiteSpace(denialCode) || hasPayerFilter))
        {
            result = result with
            {
                Diagnosis = await DiagnoseAsync(conn, codeMatch, payerColumns, denialCode, payerName, balanceExpr, ct)
            };
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>The same denied population as the Claim Level tab and the summaries, so the sheet
    /// ties back to the figures beside it. The columns are the lab's claim-level catalog - the
    /// same set the Claim Level report downloads - cut down to what this lab's table actually has,
    /// because a catalog column the table lacks would fail the whole query.</para>
    /// <para>DenialCodeNormalized and DenialDescription are added whenever the table has them,
    /// even for a lab whose catalog does not list them: they are the point of this sheet.</para>
    /// </remarks>
    public async Task<DeniedClaimExportQuery?> BuildDeniedClaimExportQueryAsync(
        string connectionString, IReadOnlyList<string> columns, string? balanceColumn, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        if (!await TableExistsAsync(conn, "ClaimLevelData", ct)) return null;

        var present = await GetColumnsAsync(conn, "ClaimLevelData", ct);
        if (!present.Contains("DenialCode")
            || (!present.Contains("InsuranceBalance") && ResolveBalanceColumn(present, balanceColumn) is null)) return null;

        var balanceExpr = BalanceExpr(present, balanceColumn);
        var balanceFilter = string.Equals(conn.Database, "CoreBio", StringComparison.OrdinalIgnoreCase)
            ? $"{balanceExpr} >= 1"
            : $"{balanceExpr} > 0";

        var selected = columns.Where(present.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        foreach (var derived in new[] { "DenialCodeNormalized", "DenialDescription" })
        {
            if (present.Contains(derived) && !selected.Contains(derived, StringComparer.OrdinalIgnoreCase))
                selected.Add(derived);
        }

        if (selected.Count == 0) selected.Add("DenialCode");

        var sql = $@"
SELECT {LabClaimLineColumnCatalog.ToSqlSelectList(selected, isLineLevel: false)}
FROM   dbo.ClaimLevelData
WHERE  [DenialCode] IS NOT NULL
  AND  LTRIM(RTRIM(CONVERT(nvarchar(255), [DenialCode]))) <> ''
  AND  {balanceFilter}
ORDER BY ISNULL({balanceExpr}, 0) DESC;";

        return new DeniedClaimExportQuery(sql, selected);
    }

    /// <inheritdoc />
    public async Task<DataTable> ReadDeniedClaimsAsync(
        string connectionString, DeniedClaimExportQuery query, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = new SqlCommand(query.Sql, conn) { CommandTimeout = 600 };
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var table = new DataTable("DenialClaimLevel");
        table.Load(reader);
        return table;
    }

    /// <summary>
    /// Counts each filter on its own so an empty result can say which one emptied it.
    /// </summary>
    private static async Task<DenialClaimDiagnosis> DiagnoseAsync(
        SqlConnection conn, string codeMatch, IReadOnlyList<string> payerColumns,
        string? denialCode, string? payerName, string balanceExpr, CancellationToken ct)
    {
        var hasCode = !string.IsNullOrWhiteSpace(denialCode);
        var hasPayer = !string.IsNullOrWhiteSpace(payerName) && payerColumns.Count > 0;

        var payerMatch = hasPayer
            ? "(" + string.Join(" OR ", payerColumns.Select(c =>
                $"REPLACE(REPLACE(REPLACE(UPPER(ISNULL(CONVERT(nvarchar(255), [{c}]), '')), ' ', ''), '.', ''), ',', '') = @Payer")) + ")"
            : "1 = 0";

        var normalizedPopulated = "CASE WHEN "
            + "ISNULL(CONVERT(nvarchar(400), [DenialCodeNormalized]), '') <> '' THEN 1 ELSE 0 END";

        // The column may not exist at all on a lab that has never run the deployment script.
        var hasNormalizedColumn = payerColumns is not null
            && await ColumnExistsAsync(conn, "ClaimLevelData", "DenialCodeNormalized", ct);

        var payerSample = payerColumns.Count > 0 ? payerColumns[0] : null;

        var sql = $@"
SELECT SUM(CASE WHEN {(hasCode ? codeMatch : "1 = 0")} THEN 1 ELSE 0 END),
       SUM(CASE WHEN {payerMatch} THEN 1 ELSE 0 END),
       SUM({(hasNormalizedColumn ? normalizedPopulated : "0")})
FROM   dbo.ClaimLevelData
WHERE  [DenialCode] IS NOT NULL
  AND  LTRIM(RTRIM(CONVERT(nvarchar(255), [DenialCode]))) <> ''
  AND  {balanceExpr} > 0;";

        if (hasCode && payerSample is not null)
        {
            // The insurance names actually on the matching claims - the fastest way to see that the
            // workbook says "HUMANA" and the claim table says something else.
            sql += $@"
SELECT DISTINCT TOP (5) LTRIM(RTRIM(CONVERT(nvarchar(255), [{payerSample}])))
FROM   dbo.ClaimLevelData
WHERE  {codeMatch}
  AND  {balanceExpr} > 0
  AND  ISNULL(CONVERT(nvarchar(255), [{payerSample}]), '') <> '';";
        }

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 300 };
        // Same key the real query uses, or the diagnosis would count a different population from
        // the one that came back empty and send the reader somewhere useless.
        cmd.Parameters.Add("@Code", SqlDbType.NVarChar, 400).Value = CodeKey(denialCode);
        cmd.Parameters.Add("@Payer", SqlDbType.NVarChar, 255).Value =
            hasPayer ? PayerKey(payerName!) : (object)DBNull.Value;

        await using var reader = await cmd.ExecuteReaderAsync(ct);

        int code = 0, payer = 0, normalized = 0;
        if (await reader.ReadAsync(ct))
        {
            code = reader.IsDBNull(0) ? 0 : Convert.ToInt32(reader.GetValue(0));
            payer = reader.IsDBNull(1) ? 0 : Convert.ToInt32(reader.GetValue(1));
            normalized = reader.IsDBNull(2) ? 0 : Convert.ToInt32(reader.GetValue(2));
        }

        var samples = new List<string>();
        if (await reader.NextResultAsync(ct))
        {
            while (await reader.ReadAsync(ct))
                if (!reader.IsDBNull(0)) samples.Add(reader.GetString(0));
        }

        return new DenialClaimDiagnosis(code, payer, normalized, samples);
    }

    /// <summary>
    /// True once any claim row carries a DenialCodeNormalized value - i.e. the claim-level import
    /// has populated the column at least once, rather than the deployment script merely adding it.
    /// </summary>
    private static async Task<bool> HasNormalizedValuesAsync(SqlConnection conn, CancellationToken ct)
    {
        const string sql = @"
SELECT CASE WHEN EXISTS (
    SELECT 1 FROM dbo.ClaimLevelData
    WHERE  LTRIM(RTRIM(ISNULL(CONVERT(nvarchar(400), [DenialCodeNormalized]), ''))) <> ''
) THEN 1 ELSE 0 END;";

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    private static async Task<bool> ColumnExistsAsync(
        SqlConnection conn, string table, string column, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(
            "SELECT CASE WHEN COL_LENGTH('dbo.' + @Table, @Column) IS NULL THEN 0 ELSE 1 END", conn);
        cmd.Parameters.AddWithValue("@Table", table);
        cmd.Parameters.AddWithValue("@Column", column);

        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    /// <summary>
    /// Matches one denial code against a claim row, on the derived column OR the raw one.
    /// </summary>
    /// <remarks>
    /// <para><b>Both, always - never one or the other.</b> An earlier version picked the derived
    /// column whenever it EXISTED, which is not the same as it being POPULATED: the deployment
    /// script adds <c>DenialCodeNormalized</c>, but only a claim-level import fills it. Between
    /// those two events every row held NULL and the filter matched nothing, so the tab came back
    /// empty with no indication why.</para>
    /// <para>The raw side tries the bare code and each group prefix as a whole comma-delimited
    /// token, so "45" finds a cell reading "CO45, CO16" and does not find 145 or CO450. Spaces and
    /// the prefix hyphen are removed first, so "CO-45" and "CO 45" both reduce to "CO45".</para>
    /// </remarks>
    private static string BuildDenialCodeMatch(HashSet<string> present)
    {
        // ",CO45,CO16," - a comma-delimited, punctuation-free form of whichever column.
        static string Tokens(string column) =>
            $"(',' + REPLACE(REPLACE(REPLACE(REPLACE(UPPER(ISNULL(CONVERT(nvarchar(400), [{column}]), '')), ' ', ''), '-', ''), ';', ','), '|', ',') + ',')";

        var clauses = new List<string>();

        if (present.Contains("DenialCodeNormalized"))
            clauses.Add($"{Tokens("DenialCodeNormalized")} LIKE '%,' + @Code + ',%'");

        var raw = Tokens("DenialCode");
        clauses.Add($"{raw} LIKE '%,' + @Code + ',%'");

        // The claim stores the prefixed spelling the payer sent; the filter carries the common code.
        foreach (var prefix in new[] { "CO", "PI", "PR", "OA", "CR" })
            clauses.Add($"{raw} LIKE '%,{prefix}' + @Code + ',%'");

        return "(" + string.Join("\n       OR ", clauses) + ")";
    }

    /// <summary>
    /// The denial code to filter on, reduced to its common form: "CO-204" and "CO204" both become
    /// "204", "COM127" becomes "M127".
    /// </summary>
    /// <remarks>
    /// <para>Two things depend on this. The SQL strips spaces and hyphens out of the column before
    /// comparing, so a parameter still carrying a hyphen could never match a stripped column - that
    /// alone broke every hyphenated code.</para>
    /// <para>And the filter builds the prefixed spellings itself ("CO" + code), so the parameter has
    /// to arrive WITHOUT a prefix or it would look for "COCO-204". The insight table stores the raw
    /// code the client typed, so reducing it here is what lets the same link work whether the
    /// workbook says "CO-204", "CO204" or "204".</para>
    /// </remarks>
    private static object CodeKey(string? denialCode)
    {
        var raw = (denialCode ?? string.Empty).Trim();
        if (raw.Length == 0) return DBNull.Value;

        var normalized = DenialCodeKey.Normalize(raw);

        // Whatever punctuation survives normalization goes too, so the parameter is shaped exactly
        // like the column expression it is compared against.
        var key = new string(normalized.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

        return key.Length == 0 ? DBNull.Value : key;
    }

    /// <summary>
    /// Payer comparison key. Strips exactly what the SQL strips - space, full stop, comma - and
    /// upper-cases. The two have to agree character for character or the filter silently matches
    /// nothing, which is how this went wrong the first time.
    /// </summary>
    private static string PayerKey(string payer) =>
        payer.ToUpperInvariant().Replace(" ", "").Replace(".", "").Replace(",", "");

    // ── Denial insights ───────────────────────────────────────────────────────

    private const string InsightTable = "dbo.DenialClaimLevelInsight";

    public async Task<IReadOnlyList<DenialInsightRow>> GetInsightsAsync(
        string connectionString, string bucket, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureInsightTableAsync(conn, ct);

        var sql = $@"
SELECT Id, Bucket, WeekStart, SortOrder, DenialCode, DenialDescription, PayerName, NoOfDenials,
       TotalBalance, InsuranceNoOfDenials, InsuranceBalance, ImpactPercentage, ImpactPercentageText,
       Observation, Data, ActionCategory, Action, FeedbackResponse, Responsibility, DiscussionDate,
       ETA, ClosedDate, Status, UpdatedOn, UpdatedBy
FROM {InsightTable}
WHERE Bucket = @Bucket
-- Newest week first, then the client's own ranking within the week. Previous Week draws a
-- separator each time WeekStart changes, so the rows have to arrive already grouped by week.
ORDER BY WeekStart DESC, SortOrder, InsuranceBalance DESC, DenialCode;";

        var rows = new List<DenialInsightRow>();
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.Add("@Bucket", SqlDbType.NVarChar, 20).Value = DenialInsightBuckets.Normalize(bucket);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var code = Text(reader, "DenialCode");
            rows.Add(new DenialInsightRow
            {
                Id = reader.GetInt64(reader.GetOrdinal("Id")),
                Bucket = Text(reader, "Bucket"),
                WeekStart = GetDate(reader, "WeekStart") ?? default,
                SortOrder = GetIntOrZero(reader, "SortOrder"),
                DenialCode = code,
                DenialCodeNormalized = DenialCodeKey.Normalize(code),
                DenialDescription = Text(reader, "DenialDescription"),
                PayerName = Text(reader, "PayerName"),
                NoOfDenials = GetIntOrZero(reader, "NoOfDenials"),
                TotalBalance = GetDecimalOrZero(reader, "TotalBalance"),
                InsuranceNoOfDenials = GetIntOrZero(reader, "InsuranceNoOfDenials"),
                InsuranceBalance = GetDecimalOrZero(reader, "InsuranceBalance"),
                // On read, so rows already imported (and copied to Previous Week) show the right figure.
                ImpactPercentage = DenialInsightPercent.DisplayText(ImpactText(reader),
                    GetDecimalOrZero(reader, "InsuranceBalance"), GetDecimalOrZero(reader, "TotalBalance")),
                // Sanitized again on read: a row written directly in SQL must not reach a browser raw.
                ObservationHtml = DenialInsightRichText.Sanitize(Text(reader, "Observation")),
                Data = Text(reader, "Data"),
                ActionCategory = Text(reader, "ActionCategory"),
                ActionHtml = DenialInsightRichText.Sanitize(Text(reader, "Action")),
                FeedbackResponse = Text(reader, "FeedbackResponse"),
                Responsibility = Text(reader, "Responsibility"),
                DiscussionDate = GetDate(reader, "DiscussionDate"),
                Eta = GetDate(reader, "ETA"),
                ClosedDate = GetDate(reader, "ClosedDate"),
                Status = Text(reader, "Status"),
                UpdatedOn = GetDate(reader, "UpdatedOn"),
                UpdatedBy = Text(reader, "UpdatedBy")
            });
        }

        return rows;
    }

    public async Task<IReadOnlyList<string>> GetInsightCategoriesAsync(string connectionString, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureInsightTableAsync(conn, ct);

        var sql = $@"
SELECT DISTINCT LTRIM(RTRIM(ActionCategory))
FROM   {InsightTable}
WHERE  NULLIF(LTRIM(RTRIM(ActionCategory)), '') IS NOT NULL;";

        var values = new List<string>();
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) values.Add(reader.GetString(0));

        // DISTINCT follows the column collation; collapse case variants here as well so the
        // dropdown never offers "Review" twice.
        return values
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyDictionary<string, int>> GetInsightCountsAsync(string connectionString, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureInsightTableAsync(conn, ct);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [DenialInsightBuckets.Current] = 0,
            [DenialInsightBuckets.Previous] = 0
        };

        var sql = $"SELECT Bucket, COUNT(1) FROM {InsightTable} GROUP BY Bucket;";

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var bucket = reader.IsDBNull(0) ? DenialInsightBuckets.Current : reader.GetString(0);
            counts[bucket] = reader.GetInt32(1);
        }

        return counts;
    }

    public async Task<DenialInsightUploadResult> SaveInsightsAsync(
        string connectionString, IReadOnlyList<DenialInsightRow> rows, string userName, CancellationToken ct,
        Guid? importBatchId = null)
    {
        var result = new DenialInsightUploadResult();
        if (rows.Count == 0) return result;

        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureInsightTableAsync(conn, ct);

        // An edit carries the row's Id and updates that row. An import carries no Id and upserts on
        // (Bucket, WeekStart, DenialCode, PayerName), so re-importing the same workbook refreshes
        // those rows rather than stacking a second copy of the file.
        var sql = $@"
IF @Id > 0
BEGIN
    UPDATE {InsightTable}
    SET SortOrder = @SortOrder, DenialCode = @DenialCode, DenialDescription = @DenialDescription,
        PayerName = @PayerName, NoOfDenials = @NoOfDenials, TotalBalance = @TotalBalance,
        InsuranceNoOfDenials = @InsuranceNoOfDenials,
        InsuranceBalance = @InsuranceBalance, ImpactPercentageText = @ImpactPercentageText,
        Observation = @Observation, Data = @Data, ActionCategory = @ActionCategory, Action = @Action,
        FeedbackResponse = @FeedbackResponse, Responsibility = @Responsibility,
        DiscussionDate = @DiscussionDate, ETA = @Eta, ClosedDate = @ClosedDate, Status = @Status,
        UpdatedOn = SYSUTCDATETIME(), UpdatedBy = @UpdatedBy
    WHERE Id = @Id;

    SELECT CAST(0 AS bit);
END
ELSE
BEGIN
    UPDATE {InsightTable}
    SET SortOrder = @SortOrder, DenialDescription = @DenialDescription,
        NoOfDenials = @NoOfDenials, TotalBalance = @TotalBalance,
        InsuranceNoOfDenials = @InsuranceNoOfDenials,
        InsuranceBalance = @InsuranceBalance, ImpactPercentageText = @ImpactPercentageText,
        Observation = @Observation, Data = @Data, ActionCategory = @ActionCategory, Action = @Action,
        FeedbackResponse = @FeedbackResponse, Responsibility = @Responsibility,
        DiscussionDate = @DiscussionDate, ETA = @Eta, ClosedDate = @ClosedDate, Status = @Status,
        UpdatedOn = SYSUTCDATETIME(), UpdatedBy = @UpdatedBy,
        ImportBatchId = ISNULL(@ImportBatchId, ImportBatchId)
    WHERE Bucket = @Bucket AND WeekStart = @WeekStart
      AND DenialCode = @DenialCode AND ISNULL(PayerName, '') = ISNULL(@PayerName, '');

    IF @@ROWCOUNT = 0
    BEGIN
        INSERT {InsightTable}
            (Bucket, WeekStart, SortOrder, DenialCode, DenialDescription, PayerName, NoOfDenials,
             TotalBalance, InsuranceNoOfDenials, InsuranceBalance, ImpactPercentageText, Observation, Data,
             ActionCategory, Action, FeedbackResponse, Responsibility, DiscussionDate, ETA, ClosedDate,
             Status, UpdatedOn, UpdatedBy, ImportBatchId)
        VALUES
            (@Bucket, @WeekStart, @SortOrder, @DenialCode, @DenialDescription, @PayerName, @NoOfDenials,
             @TotalBalance, @InsuranceNoOfDenials, @InsuranceBalance, @ImpactPercentageText, @Observation, @Data,
             @ActionCategory, @Action, @FeedbackResponse, @Responsibility, @DiscussionDate, @Eta, @ClosedDate,
             @Status, SYSUTCDATETIME(), @UpdatedBy, @ImportBatchId);
        SELECT CAST(1 AS bit);
    END
    ELSE
        SELECT CAST(0 AS bit);
END";

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.DenialCode)) { result.Skipped++; continue; }

            try
            {
                await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
                cmd.Parameters.Add("@Id", SqlDbType.BigInt).Value = row.Id;
                cmd.Parameters.Add("@Bucket", SqlDbType.NVarChar, 20).Value = DenialInsightBuckets.Normalize(row.Bucket);
                cmd.Parameters.Add("@WeekStart", SqlDbType.Date).Value = row.WeekStart.Date;
                cmd.Parameters.Add("@SortOrder", SqlDbType.Int).Value = row.SortOrder;
                cmd.Parameters.Add("@DenialCode", SqlDbType.NVarChar, 100).Value = row.DenialCode.Trim();
                cmd.Parameters.Add("@DenialDescription", SqlDbType.NVarChar, 1000).Value = Db(row.DenialDescription);
                cmd.Parameters.Add("@PayerName", SqlDbType.NVarChar, 255).Value = Db(row.PayerName);
                cmd.Parameters.Add("@NoOfDenials", SqlDbType.Int).Value = row.NoOfDenials;
                cmd.Parameters.Add("@TotalBalance", SqlDbType.Decimal).Value = row.TotalBalance;
                cmd.Parameters.Add("@InsuranceNoOfDenials", SqlDbType.Int).Value = row.InsuranceNoOfDenials;
                cmd.Parameters.Add("@InsuranceBalance", SqlDbType.Decimal).Value = row.InsuranceBalance;
                // Stored as '' rather than NULL when blank: NULL is what marks a row written before
                // this column existed, whose value still lives in the old decimal column.
                cmd.Parameters.Add("@ImpactPercentageText", SqlDbType.NVarChar, 100).Value =
                    Truncate((row.ImpactPercentage ?? string.Empty).Trim(), 100);
                cmd.Parameters.Add("@Observation", SqlDbType.NVarChar, -1).Value = Db(row.ObservationHtml);
                cmd.Parameters.Add("@Data", SqlDbType.NVarChar, -1).Value = Db(row.Data);
                cmd.Parameters.Add("@ActionCategory", SqlDbType.NVarChar, 500).Value = Db(row.ActionCategory);
                cmd.Parameters.Add("@Action", SqlDbType.NVarChar, -1).Value = Db(row.ActionHtml);
                cmd.Parameters.Add("@FeedbackResponse", SqlDbType.NVarChar, -1).Value = Db(row.FeedbackResponse);
                cmd.Parameters.Add("@Responsibility", SqlDbType.NVarChar, 255).Value = Db(row.Responsibility);
                cmd.Parameters.Add("@DiscussionDate", SqlDbType.Date).Value = (object?)row.DiscussionDate?.Date ?? DBNull.Value;
                cmd.Parameters.Add("@Eta", SqlDbType.Date).Value = (object?)row.Eta?.Date ?? DBNull.Value;
                cmd.Parameters.Add("@ClosedDate", SqlDbType.Date).Value = (object?)row.ClosedDate?.Date ?? DBNull.Value;
                cmd.Parameters.Add("@Status", SqlDbType.NVarChar, 50).Value = Db(row.Status);
                cmd.Parameters.Add("@UpdatedBy", SqlDbType.NVarChar, 200).Value = Db(userName);
                cmd.Parameters.Add("@ImportBatchId", SqlDbType.UniqueIdentifier).Value =
                    (object?)importBatchId ?? DBNull.Value;

                var inserted = Convert.ToBoolean(await cmd.ExecuteScalarAsync(ct));
                if (inserted) result.Inserted++; else result.Updated++;
            }
            catch (SqlException ex)
            {
                _logger.LogError(ex, "Denial insight row {Code}/{Payer} could not be saved.", row.DenialCode, row.PayerName);
                result.Errors.Add($"{row.DenialCode}: {ex.Message}");
            }
        }

        return result;
    }

    public async Task<bool> DeleteInsightAsync(string connectionString, long id, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureInsightTableAsync(conn, ct);

        await using var cmd = new SqlCommand($"DELETE FROM {InsightTable} WHERE Id = @Id;", conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@Id", SqlDbType.BigInt).Value = id;

        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<int> ClearBucketAsync(string connectionString, string bucket, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureInsightTableAsync(conn, ct);

        await using var cmd = new SqlCommand($"DELETE FROM {InsightTable} WHERE Bucket = @Bucket;", conn) { CommandTimeout = 120 };
        cmd.Parameters.Add("@Bucket", SqlDbType.NVarChar, 20).Value = DenialInsightBuckets.Normalize(bucket);

        return await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Replaces Previous Week with a copy of Current Week.
    /// </summary>
    /// <remarks>
    /// Previous Week is cleared first, so it always holds exactly one week - the last one discussed -
    /// rather than accumulating. Current Week is left in place: the button copies, and the user is
    /// still working on that week. All of it runs in one transaction, so a failure part way cannot
    /// leave Previous emptied but not refilled.
    /// </remarks>
    public async Task<int> CopyCurrentToPreviousAsync(string connectionString, string userName, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureInsightTableAsync(conn, ct);

        var sql = $@"
DELETE FROM {InsightTable} WHERE Bucket = 'Previous';

INSERT {InsightTable}
    (Bucket, WeekStart, SortOrder, DenialCode, DenialDescription, PayerName, NoOfDenials,
     TotalBalance, InsuranceNoOfDenials, InsuranceBalance, ImpactPercentage, ImpactPercentageText,
     Observation, Data,
     ActionCategory, Action, FeedbackResponse, Responsibility, DiscussionDate, ETA, ClosedDate,
     Status, UpdatedOn, UpdatedBy)
SELECT 'Previous', WeekStart, SortOrder, DenialCode, DenialDescription, PayerName, NoOfDenials,
       TotalBalance, InsuranceNoOfDenials, InsuranceBalance, ImpactPercentage, ImpactPercentageText,
       Observation, Data,
       ActionCategory, Action, FeedbackResponse, Responsibility, DiscussionDate, ETA, ClosedDate,
       Status, SYSUTCDATETIME(), @UpdatedBy
FROM   {InsightTable}
WHERE  Bucket = 'Current';

SELECT @@ROWCOUNT;";

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 300 };
            cmd.Parameters.Add("@UpdatedBy", SqlDbType.NVarChar, 200).Value = Db(userName);

            var copied = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 0);
            await tx.CommitAsync(ct);
            return copied;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// Moves the existing Current Week rows into Previous Week, then pushes anything past the
    /// retained window out to Archive. Run immediately before an import that is NOT replacing the
    /// current week, so the incoming workbook lands on an empty Current Week.
    /// </summary>
    /// <remarks>
    /// <para>Retention counts DISTINCT WEEKS, not days: the four most recent weeks present in
    /// Previous stay, everything older is archived. Counting weeks rather than measuring back from
    /// today means a lab that skips a week still keeps four real weeks of history instead of
    /// silently losing one to the calendar.</para>
    /// <para>Archived rows are kept, never deleted - a client's written observation is work, and
    /// falling out of the working view is not a reason to destroy it.</para>
    /// <para>One transaction: a failure part way cannot leave Current emptied but Previous not
    /// filled, which would lose a week of insights outright.</para>
    /// </remarks>
    public async Task<DenialInsightRollResult> RollCurrentToPreviousAsync(
        string connectionString, string userName, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureInsightTableAsync(conn, ct);

        var sql = $@"
-- A week already sitting in Previous would collide with the incoming one on the unique index.
-- The newer Current row is the one being kept, so the stale duplicate goes first.
DELETE p
FROM   {InsightTable} AS p
JOIN   {InsightTable} AS c
       ON  c.Bucket = 'Current'
       AND c.WeekStart = p.WeekStart
       AND c.DenialCode = p.DenialCode
       AND ISNULL(c.PayerName, '') = ISNULL(p.PayerName, '')
WHERE  p.Bucket = 'Previous';

UPDATE {InsightTable}
SET    Bucket = 'Previous', UpdatedOn = SYSUTCDATETIME(), UpdatedBy = @UpdatedBy
WHERE  Bucket = 'Current';

SELECT @@ROWCOUNT;

-- Everything except the @Retain most recent weeks now in Previous.
UPDATE {InsightTable}
SET    Bucket = 'Archive', UpdatedOn = SYSUTCDATETIME(), UpdatedBy = @UpdatedBy
WHERE  Bucket = 'Previous'
  AND  WeekStart NOT IN (
           SELECT TOP (@Retain) WeekStart
           FROM   {InsightTable}
           WHERE  Bucket = 'Previous'
           GROUP BY WeekStart
           ORDER BY WeekStart DESC);

SELECT @@ROWCOUNT;";

        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 300 };
            cmd.Parameters.Add("@UpdatedBy", SqlDbType.NVarChar, 200).Value = Db(userName);
            cmd.Parameters.Add("@Retain", SqlDbType.Int).Value = DenialInsightBuckets.PreviousWeeksRetained;

            await using var reader = await cmd.ExecuteReaderAsync(ct);

            var rolled = await ReadCountAsync(reader, ct);
            await reader.NextResultAsync(ct);
            var archived = await ReadCountAsync(reader, ct);

            await reader.CloseAsync();
            await tx.CommitAsync(ct);

            return new DenialInsightRollResult(rolled, archived);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private const string InsightImportTable = "dbo.DenialClaimLevelInsightImport";

    public async Task RecordInsightImportAsync(string connectionString, DenialInsightImportInfo import, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureInsightTableAsync(conn, ct);

        var sql = $@"
INSERT {InsightImportTable} (BatchId, Bucket, WeekStart, Mode, FileName, [RowCount], ImportedBy, ImportedOn)
VALUES (@BatchId, @Bucket, @WeekStart, @Mode, @FileName, @RowCount, @ImportedBy, SYSUTCDATETIME());";

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.Add("@BatchId", SqlDbType.UniqueIdentifier).Value = import.BatchId;
        cmd.Parameters.Add("@Bucket", SqlDbType.NVarChar, 20).Value = DenialInsightBuckets.Normalize(import.Bucket);
        cmd.Parameters.Add("@WeekStart", SqlDbType.Date).Value = import.WeekStart.Date;
        cmd.Parameters.Add("@Mode", SqlDbType.NVarChar, 20).Value = Truncate(import.Mode ?? string.Empty, 20);
        cmd.Parameters.Add("@FileName", SqlDbType.NVarChar, 260).Value = Db(Truncate(import.FileName ?? string.Empty, 260));
        cmd.Parameters.Add("@RowCount", SqlDbType.Int).Value = import.RowCount;
        cmd.Parameters.Add("@ImportedBy", SqlDbType.NVarChar, 200).Value = Db(import.ImportedBy);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<DenialInsightImportInfo?> GetLastInsightImportAsync(string connectionString, string bucket, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureInsightTableAsync(conn, ct);
        return await ReadLastImportAsync(conn, null, DenialInsightBuckets.Normalize(bucket), ct);
    }

    private static async Task<DenialInsightImportInfo?> ReadLastImportAsync(
        SqlConnection conn, SqlTransaction? tx, string bucket, CancellationToken ct)
    {
        var sql = $@"
SELECT TOP (1) i.BatchId, i.Bucket, i.WeekStart, i.Mode, i.FileName, i.[RowCount], i.ImportedBy, i.ImportedOn,
       (SELECT COUNT(1) FROM {InsightTable} r WHERE r.ImportBatchId = i.BatchId AND r.Bucket = i.Bucket) AS LiveRowCount
FROM   {InsightImportTable} i {(tx is null ? string.Empty : "WITH (UPDLOCK, HOLDLOCK)")}
WHERE  i.Bucket = @Bucket AND i.UndoneOn IS NULL
ORDER BY i.ImportedOn DESC, i.Id DESC;";

        await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 60 };
        cmd.Parameters.Add("@Bucket", SqlDbType.NVarChar, 20).Value = bucket;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;

        return new DenialInsightImportInfo(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetDateTime(2),
            reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetInt32(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc))
        {
            LiveRowCount = reader.GetInt32(8)
        };
    }

    public async Task<int?> DeleteInsightImportAsync(
        string connectionString, string bucket, Guid batchId, string userName, CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await EnsureInsightTableAsync(conn, ct);

        var normalized = DenialInsightBuckets.Normalize(bucket);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var last = await ReadLastImportAsync(conn, tx, normalized, ct);
            if (last is null || last.BatchId != batchId)
            {
                await tx.RollbackAsync(CancellationToken.None);
                return null;
            }

            // Only the rows still on this tab: a Current Week import that has since rolled into
            // Previous Week is history now, and undoing the Current tab must not reach into it.
            var sql = $@"
DELETE FROM {InsightTable} WHERE ImportBatchId = @BatchId AND Bucket = @Bucket;
DECLARE @Deleted int = @@ROWCOUNT;

UPDATE {InsightImportTable}
SET    UndoneOn = SYSUTCDATETIME(), UndoneBy = @UndoneBy
WHERE  BatchId = @BatchId AND Bucket = @Bucket;

SELECT @Deleted;";

            await using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 120 };
            cmd.Parameters.Add("@BatchId", SqlDbType.UniqueIdentifier).Value = batchId;
            cmd.Parameters.Add("@Bucket", SqlDbType.NVarChar, 20).Value = normalized;
            cmd.Parameters.Add("@UndoneBy", SqlDbType.NVarChar, 200).Value = Db(userName);

            var deleted = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct) ?? 0);
            await tx.CommitAsync(ct);
            return deleted;
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<int> ReadCountAsync(SqlDataReader reader, CancellationToken ct) =>
        await reader.ReadAsync(ct) && !reader.IsDBNull(0) ? reader.GetInt32(0) : 0;

    /// <summary>
    /// The default day the reporting week begins. Denial weeks run <b>Wednesday to Tuesday</b>, which
    /// is the labs' reporting cycle rather than the calendar's - so a week reads "12 Aug - 18 Aug".
    /// A lab can override it with LabConfig:DenialSummaryWeekRange (Rising Tides: Fri to Thu).
    /// </summary>
    public const DayOfWeek DefaultWeekStartsOn = DayOfWeek.Wednesday;

    /// <summary>
    /// The day that opens the week this date falls in (Wednesday unless the lab is configured
    /// otherwise). This is the week identity insights are stamped with and the weekly summary groups
    /// on, so both agree on where a week begins.
    /// </summary>
    public static DateTime WeekStartOf(DateTime date, DayOfWeek weekStartsOn = DefaultWeekStartsOn)
    {
        var d = date.Date;
        return d.AddDays(-(((int)d.DayOfWeek - (int)weekStartsOn + 7) % 7));
    }

    private static async Task EnsureInsightTableAsync(SqlConnection conn, CancellationToken ct)
    {
        const string sql = """
            IF OBJECT_ID('dbo.DenialClaimLevelInsight', 'U') IS NULL
            BEGIN
                CREATE TABLE dbo.DenialClaimLevelInsight
                (
                    Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_DenialClaimLevelInsight PRIMARY KEY,
                    Bucket            NVARCHAR(20)   NOT NULL CONSTRAINT DF_DCLI_Bucket DEFAULT 'Current',
                    WeekStart         DATE           NOT NULL CONSTRAINT DF_DCLI_WeekStart DEFAULT CAST(SYSUTCDATETIME() AS date),
                    SortOrder         INT            NOT NULL CONSTRAINT DF_DCLI_SortOrder DEFAULT 0,
                    DenialCode        NVARCHAR(100)  NOT NULL,
                    DenialDescription NVARCHAR(1000) NULL,
                    PayerName         NVARCHAR(255)  NULL,
                    NoOfDenials       INT            NOT NULL CONSTRAINT DF_DCLI_NoOfDenials DEFAULT 0,
                    TotalBalance      DECIMAL(18,2)  NOT NULL CONSTRAINT DF_DCLI_TotalBalance DEFAULT 0,
                    InsuranceNoOfDenials INT         NOT NULL CONSTRAINT DF_DCLI_InsuranceNoOfDenials DEFAULT 0,
                    InsuranceBalance  DECIMAL(18,2)  NOT NULL CONSTRAINT DF_DCLI_InsuranceBalance DEFAULT 0,
                    ImpactPercentage  DECIMAL(18,2)  NOT NULL CONSTRAINT DF_DCLI_ImpactPercentage DEFAULT 0,
                    Observation       NVARCHAR(MAX)  NULL,
                    Data              NVARCHAR(MAX)  NULL,
                    ActionCategory    NVARCHAR(500)  NULL,
                    Action            NVARCHAR(MAX)  NULL,
                    FeedbackResponse  NVARCHAR(MAX)  NULL,
                    Responsibility    NVARCHAR(255)  NULL,
                    DiscussionDate    DATE           NULL,
                    ETA               DATE           NULL,
                    ClosedDate        DATE           NULL,
                    Status            NVARCHAR(50)   NULL,
                    UpdatedOn         DATETIME2(3)   NULL,
                    UpdatedBy         NVARCHAR(200)  NULL
                );

                CREATE UNIQUE INDEX UX_DenialClaimLevelInsight_Bucket_Week_Code_Payer
                    ON dbo.DenialClaimLevelInsight (Bucket, WeekStart, DenialCode, PayerName);
            END

            -- Template v1.0 columns, for a table created before it. Same as
            -- Database/LabMetricsDashboard/Alter_DenialClaimLevelInsight_TemplateV1.sql, so the app works whether or
            -- not that script has been run yet.
            IF COL_LENGTH('dbo.DenialClaimLevelInsight', 'InsuranceNoOfDenials') IS NULL
                ALTER TABLE dbo.DenialClaimLevelInsight
                    ADD InsuranceNoOfDenials INT NOT NULL CONSTRAINT DF_DCLI_InsuranceNoOfDenials DEFAULT 0;

            IF COL_LENGTH('dbo.DenialClaimLevelInsight', 'Data') IS NULL
                ALTER TABLE dbo.DenialClaimLevelInsight ADD Data NVARCHAR(MAX) NULL;

            IF COL_LENGTH('dbo.DenialClaimLevelInsight', 'Status') IS NULL
                ALTER TABLE dbo.DenialClaimLevelInsight ADD Status NVARCHAR(50) NULL;

            -- "$ Impact (%)" as the text the workbook carried. See
            -- Database/LabMetricsDashboard/Alter_DenialClaimLevelInsight_ImpactText.sql.
            IF COL_LENGTH('dbo.DenialClaimLevelInsight', 'ImpactPercentageText') IS NULL
                ALTER TABLE dbo.DenialClaimLevelInsight ADD ImpactPercentageText NVARCHAR(100) NULL;

            -- Which import wrote the row, so "Delete last import" can take one upload back out. See
            -- Database/LabMetricsDashboard/Alter_DenialClaimLevelInsight_ImportBatch.sql.
            IF COL_LENGTH('dbo.DenialClaimLevelInsight', 'ImportBatchId') IS NULL
                ALTER TABLE dbo.DenialClaimLevelInsight ADD ImportBatchId UNIQUEIDENTIFIER NULL;

            IF OBJECT_ID('dbo.DenialClaimLevelInsightImport', 'U') IS NULL
            BEGIN
                CREATE TABLE dbo.DenialClaimLevelInsightImport
                (
                    Id          BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_DenialClaimLevelInsightImport PRIMARY KEY,
                    BatchId     UNIQUEIDENTIFIER NOT NULL,
                    Bucket      NVARCHAR(20)     NOT NULL,
                    WeekStart   DATE             NOT NULL,
                    Mode        NVARCHAR(20)     NOT NULL,
                    FileName    NVARCHAR(260)    NULL,
                    [RowCount]  INT              NOT NULL,
                    ImportedBy  NVARCHAR(200)    NULL,
                    ImportedOn  DATETIME2(3)     NOT NULL,
                    UndoneBy    NVARCHAR(200)    NULL,
                    UndoneOn    DATETIME2(3)     NULL
                );

                CREATE INDEX IX_DenialClaimLevelInsightImport_Bucket_ImportedOn
                    ON dbo.DenialClaimLevelInsightImport (Bucket, ImportedOn DESC);
            END
            """;

        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string? FirstPresent(HashSet<string> cols, params string[] candidates) =>
        candidates.FirstOrDefault(cols.Contains);

    private static async Task<bool> TableExistsAsync(SqlConnection conn, string table, CancellationToken ct)
    {
        await using var cmd = new SqlCommand("SELECT CASE WHEN OBJECT_ID('dbo.' + @Table, 'U') IS NULL THEN 0 ELSE 1 END", conn);
        cmd.Parameters.AddWithValue("@Table", table);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) == 1;
    }

    private static async Task<HashSet<string>> GetColumnsAsync(SqlConnection conn, string table, CancellationToken ct)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using var cmd = new SqlCommand(
            "SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA='dbo' AND TABLE_NAME=@Table;", conn);
        cmd.Parameters.AddWithValue("@Table", table);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) cols.Add(reader.GetString(0));

        return cols;
    }

    /// <summary>The configured balance column, spelled as the table spells it; null when unset or absent.</summary>
    private static string? ResolveBalanceColumn(HashSet<string> cols, string? balanceColumn)
        => string.IsNullOrWhiteSpace(balanceColumn)
            ? null
            : cols.FirstOrDefault(c => string.Equals(c, balanceColumn.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The balance every figure on the page is counted from. A configured column is text in some labs
    /// ("$1,892.33", Analyze Pathology's TotalInsuranceBalance), so '$' and ',' are stripped before the
    /// convert; labs not configured keep the plain InsuranceBalance convert they always had.
    /// </summary>
    private static string BalanceExpr(HashSet<string> cols, string? balanceColumn)
    {
        var configured = ResolveBalanceColumn(cols, balanceColumn);
        if (configured is null || string.Equals(configured, "InsuranceBalance", StringComparison.OrdinalIgnoreCase))
            return "TRY_CONVERT(decimal(18,2), [InsuranceBalance])";

        var col = configured.Replace("]", "]]");
        return $"TRY_CONVERT(decimal(18,2), REPLACE(REPLACE(LTRIM(RTRIM(CONVERT(nvarchar(100), [{col}]))), '$', ''), ',', ''))";
    }

    private static object Db(string? value) => string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    /// <summary>
    /// "$ Impact (%)" for display. The text column is authoritative once a row has been written with
    /// it (even as ''); a NULL means the row predates it, so the old decimal is shown as a percentage.
    /// </summary>
    private static string ImpactText(SqlDataReader reader)
    {
        var i = reader.GetOrdinal("ImpactPercentageText");
        if (!reader.IsDBNull(i)) return reader.GetString(i).Trim();

        var legacy = DenialInsightPercent.Normalize(GetDecimalOrZero(reader, "ImpactPercentage"));
        return legacy == 0m ? string.Empty : legacy.ToString("0.##", CultureInfo.InvariantCulture) + "%";
    }

    private static string Text(SqlDataReader reader, string column)
    {
        var i = reader.GetOrdinal(column);
        return reader.IsDBNull(i) ? string.Empty : reader.GetValue(i)?.ToString()?.Trim() ?? string.Empty;
    }

    private static int GetIntOrZero(SqlDataReader reader, string column)
    {
        var i = reader.GetOrdinal(column);
        return reader.IsDBNull(i) ? 0 : Convert.ToInt32(reader.GetValue(i));
    }

    private static decimal GetDecimalOrZero(SqlDataReader reader, string column)
    {
        var i = reader.GetOrdinal(column);
        return reader.IsDBNull(i) ? 0m : Convert.ToDecimal(reader.GetValue(i));
    }

    private static DateTime? GetDate(SqlDataReader reader, string column)
    {
        var i = reader.GetOrdinal(column);
        return reader.IsDBNull(i) ? null : Convert.ToDateTime(reader.GetValue(i));
    }
}
