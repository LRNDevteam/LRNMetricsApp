using System.Security.Cryptography;
using System.Text;
using LRN.CashForecast.Source;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace LabMetricsDashboard.Services.CashForecast;

/// <summary>A payer group with its rule phrases and how many payers it holds.</summary>
public sealed record PayerGroupSummary(
    int Id, string Name, string? Description, int SortOrder, bool IsSystem, bool IsActive,
    int Payers, int ToConfirm, int NewPayers, IReadOnlyList<string> Phrases);

/// <summary>One grouped payer (LRNMaster.dbo.CashForecastPayerGroupMember).</summary>
/// <param name="Source">Seed (initial grouping), Auto (grouped when first seen in a lab's data) or Admin.</param>
public sealed record PayerGroupMemberRow(
    string PayerKey, string PayerName, int GroupId, string Source, string? MatchedPhrase, bool IsConfirmed,
    string? FirstSeenLab, DateTime CreatedOn, DateTime ModifiedOn, string? ModifiedBy)
{
    /// <summary>Grouped automatically when first seen in a lab's data and not yet checked by an admin: the new-payer notice.</summary>
    public bool IsNew => Source == "Auto" && !IsConfirmed;
}

/// <summary>A payer the auto-assign procedure grouped.</summary>
public sealed record PayerAutoAssigned(string PayerKey, string PayerName, string GroupName, string? MatchedPhrase);

/// <summary>A search result on Admin &gt; Forecasting Summary, Payer grouping.</summary>
/// <param name="Reason">Why it matched: its name, a group's rule phrase, or its current group.</param>
public sealed record PayerSuggestion(string PayerKey, string PayerName, int GroupId, string GroupName, bool IsConfirmed, string Source, string Reason);

/// <summary>Every group and grouped payer, read together. <see cref="Version"/> changes whenever a payer's group does.</summary>
public sealed class PayerGroupSnapshot
{
    public PayerGroupSnapshot(IReadOnlyList<PayerGroupSummary> groups, IReadOnlyList<PayerGroupMemberRow> members)
    {
        Members = members;
        var byGroup = members.GroupBy(m => m.GroupId).ToDictionary(g => g.Key, g => g.ToList());
        Groups = groups.Select(g => byGroup.TryGetValue(g.Id, out var ms)
            ? g with { Payers = ms.Count, ToConfirm = ms.Count(m => !m.IsConfirmed), NewPayers = ms.Count(m => m.IsNew) }
            : g with { Payers = 0, ToConfirm = 0, NewPayers = 0 }).ToList();
        _names = Groups.ToDictionary(g => g.Id, g => g.Name);

        var active = Groups.Where(g => g.IsActive).Select(g => g.Id).ToHashSet();
        var sb = new StringBuilder();
        foreach (var m in members.Where(m => active.Contains(m.GroupId)).OrderBy(m => m.PayerKey, StringComparer.Ordinal))
            sb.Append(m.PayerKey).Append('\u001f').Append(_names[m.GroupId]).Append('\u001e');
        Version = members.Count + "-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..12];
        Map = new PayerGroupMap(members.Where(m => active.Contains(m.GroupId))
            .Select(m => new KeyValuePair<string, string>(m.PayerKey, _names[m.GroupId])), Version);
    }

    private readonly Dictionary<int, string> _names;

    public IReadOnlyList<PayerGroupSummary> Groups { get; }
    public IReadOnlyList<PayerGroupMemberRow> Members { get; }
    public string Version { get; }

    /// <summary>What payer_group_mode prices with: payers of inactive groups count as Other Payers.</summary>
    public PayerGroupMap Map { get; }

    public int NewPayers => Members.Count(m => m.IsNew);

    public string GroupName(int id) => _names.TryGetValue(id, out var n) ? n : "";
}

public interface ICashForecastPayerGroupRepository
{
    /// <summary>Every group (with rule phrases) and every grouped payer.</summary>
    Task<PayerGroupSnapshot> LoadAsync(CancellationToken ct);

    /// <summary>Moves the payers to the group and marks them confirmed by an admin (Source Admin). Returns the payers changed.</summary>
    Task<int> AssignAsync(IReadOnlyCollection<string> payerKeys, int groupId, string? user, CancellationToken ct);

    /// <summary>Confirms the payers' current group. Returns the payers that were not confirmed yet.</summary>
    Task<int> ConfirmAsync(IReadOnlyCollection<string> payerKeys, string? user, CancellationToken ct);

    /// <summary>A new, empty group. Returns its id.</summary>
    /// <exception cref="PayerGroupException">The name is blank, too long or already used.</exception>
    Task<int> AddGroupAsync(string name, string? description, string? user, CancellationToken ct);

    /// <summary>Groups payer names not grouped yet (dbo.usp_CashForecastPayerGroup_AutoAssign, insert only).</summary>
    Task<IReadOnlyList<PayerAutoAssigned>> AutoAssignAsync(IReadOnlyCollection<string> payerNames, string? labName, string? user, CancellationToken ct);
}

/// <summary>A payer-group change the screen can explain (unknown group, duplicate name). Nothing was written.</summary>
public sealed class PayerGroupException(string message) : Exception(message);

/// <summary>
/// LRNMaster.dbo.CashForecastPayerGroup, …Rule, …Member and …Audit
/// (Database/CashForecast/LRNMaster/02_CashForecast_PayerGroups.sql). Every change is audited in the same statement.
/// </summary>
public sealed class SqlCashForecastPayerGroupRepository : ICashForecastPayerGroupRepository
{
    public const int MaxKeys = 5000, MaxKeyLength = 400, MaxGroupName = 100, MaxDescription = 400, MaxUser = 256;
    private readonly string _connectionString;

    public SqlCashForecastPayerGroupRepository(IConfiguration configuration)
        : this(configuration.GetConnectionString("DefaultConnection")
               ?? throw new InvalidOperationException("DefaultConnection is not configured (LRNMaster)."))
    {
    }

    internal SqlCashForecastPayerGroupRepository(string connectionString) => _connectionString = connectionString;

    public async Task<PayerGroupSnapshot> LoadAsync(CancellationToken ct)
    {
        const string sql = @"
SELECT PayerGroupId, GroupName, Description, SortOrder, IsSystem, IsActive FROM dbo.CashForecastPayerGroup ORDER BY SortOrder, GroupName;
SELECT PayerGroupId, Phrase FROM dbo.CashForecastPayerGroupRule WHERE IsActive = 1 ORDER BY Priority, Phrase;
SELECT PayerKey, PayerName, PayerGroupId, Source, MatchedPhrase, IsConfirmed, FirstSeenLab, CreatedOn, ModifiedOn, ModifiedBy
FROM   dbo.CashForecastPayerGroupMember;";
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        await using var r = await cmd.ExecuteReaderAsync(ct);

        var groups = new List<(int Id, string Name, string? Desc, int Sort, bool Sys, bool Active)>();
        while (await r.ReadAsync(ct))
            groups.Add((r.GetInt32(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt32(3), r.GetBoolean(4), r.GetBoolean(5)));
        await r.NextResultAsync(ct);
        var phrases = new Dictionary<int, List<string>>();
        while (await r.ReadAsync(ct))
        {
            var id = r.GetInt32(0);
            if (!phrases.TryGetValue(id, out var list)) phrases[id] = list = [];
            list.Add(r.GetString(1));
        }
        await r.NextResultAsync(ct);
        var members = new List<PayerGroupMemberRow>();
        while (await r.ReadAsync(ct))
            members.Add(new PayerGroupMemberRow(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4), r.GetBoolean(5), r.IsDBNull(6) ? null : r.GetString(6),
                r.GetDateTime(7), r.GetDateTime(8), r.IsDBNull(9) ? null : r.GetString(9)));

        return new PayerGroupSnapshot(
            groups.Select(g => new PayerGroupSummary(g.Id, g.Name, g.Desc, g.Sort, g.Sys, g.Active, 0, 0, 0,
                phrases.TryGetValue(g.Id, out var p) ? p : [])).ToList(),
            members);
    }

    public async Task<int> AssignAsync(IReadOnlyCollection<string> payerKeys, int groupId, string? user, CancellationToken ct)
    {
        const string sql = @"
SET XACT_ABORT ON;
DECLARE @name NVARCHAR(100) = (SELECT GroupName FROM dbo.CashForecastPayerGroup WHERE PayerGroupId = @GroupId AND IsActive = 1);
IF @name IS NULL THROW 50010, 'The payer group does not exist or is not active.', 1;
DECLARE @k TABLE (PayerKey NVARCHAR(400) NOT NULL PRIMARY KEY);
INSERT INTO @k (PayerKey) SELECT DISTINCT CAST(j.value AS NVARCHAR(400)) FROM OPENJSON(@Keys) j WHERE j.type = 1;
BEGIN TRANSACTION;
UPDATE m
SET    PayerGroupId = @GroupId, Source = 'Admin', IsConfirmed = 1, ConfirmedBy = @By, ConfirmedOn = SYSUTCDATETIME(),
       ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @By
OUTPUT inserted.PayerKey, inserted.PayerGroupId, deleted.PayerGroupId,
       CASE WHEN deleted.PayerGroupId = inserted.PayerGroupId THEN 'CONFIRM' ELSE 'MOVE' END,
       CONCAT(N'Admin > Forecasting Summary: to ', @name), @By
  INTO dbo.CashForecastPayerGroupAudit (PayerKey, PayerGroupId, OldGroupId, Action, Detail, ChangedBy)
FROM   dbo.CashForecastPayerGroupMember m
JOIN   @k k ON k.PayerKey = m.PayerKey
WHERE  m.PayerGroupId <> @GroupId OR m.IsConfirmed = 0 OR m.Source <> 'Admin';
DECLARE @n INT = @@ROWCOUNT;
COMMIT TRANSACTION;
SELECT @n;";
        var keys = CheckKeys(payerKeys);
        if (keys.Count == 0) return 0;
        return await ExecuteAsync(sql, ct,
            new SqlParameter("@GroupId", System.Data.SqlDbType.Int) { Value = groupId },
            Json("@Keys", keys), By(user));
    }

    public async Task<int> ConfirmAsync(IReadOnlyCollection<string> payerKeys, string? user, CancellationToken ct)
    {
        const string sql = @"
SET XACT_ABORT ON;
DECLARE @k TABLE (PayerKey NVARCHAR(400) NOT NULL PRIMARY KEY);
INSERT INTO @k (PayerKey) SELECT DISTINCT CAST(j.value AS NVARCHAR(400)) FROM OPENJSON(@Keys) j WHERE j.type = 1;
BEGIN TRANSACTION;
UPDATE m
SET    IsConfirmed = 1, ConfirmedBy = @By, ConfirmedOn = SYSUTCDATETIME(), ModifiedOn = SYSUTCDATETIME(), ModifiedBy = @By
OUTPUT inserted.PayerKey, inserted.PayerGroupId, deleted.PayerGroupId, 'CONFIRM', N'Admin > Forecasting Summary: group confirmed', @By
  INTO dbo.CashForecastPayerGroupAudit (PayerKey, PayerGroupId, OldGroupId, Action, Detail, ChangedBy)
FROM   dbo.CashForecastPayerGroupMember m
JOIN   @k k ON k.PayerKey = m.PayerKey
WHERE  m.IsConfirmed = 0;
DECLARE @n INT = @@ROWCOUNT;
COMMIT TRANSACTION;
SELECT @n;";
        var keys = CheckKeys(payerKeys);
        if (keys.Count == 0) return 0;
        return await ExecuteAsync(sql, ct, Json("@Keys", keys), By(user));
    }

    public async Task<int> AddGroupAsync(string name, string? description, string? user, CancellationToken ct)
    {
        const string sql = @"
SET XACT_ABORT ON;
IF EXISTS (SELECT 1 FROM dbo.CashForecastPayerGroup WHERE GroupName = @Name) THROW 50011, 'A payer group with this name already exists.', 1;
BEGIN TRANSACTION;
INSERT INTO dbo.CashForecastPayerGroup (GroupName, Description, SortOrder, IsSystem, IsActive, CreatedBy, ModifiedBy)
VALUES (@Name, @Description, 500, 0, 1, @By, @By);
DECLARE @id INT = SCOPE_IDENTITY();
INSERT INTO dbo.CashForecastPayerGroupAudit (PayerKey, PayerGroupId, Action, Detail, ChangedBy)
VALUES (NULL, @id, 'GROUP_ADD', CONCAT(N'Admin > Forecasting Summary: ', @Name), @By);
COMMIT TRANSACTION;
SELECT @id;";
        var n = (name ?? "").Trim();
        if (n.Length == 0) throw new PayerGroupException("Enter a group name.");
        if (n.Length > MaxGroupName) throw new PayerGroupException($"The group name can be at most {MaxGroupName} characters.");
        if (n.Equals(PayerGroupMap.OtherPayers, StringComparison.OrdinalIgnoreCase)) throw new PayerGroupException($"\"{PayerGroupMap.OtherPayers}\" already exists.");
        var d = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (d is { Length: > MaxDescription }) d = d[..MaxDescription];
        try
        {
            return await ExecuteAsync(sql, ct,
                new SqlParameter("@Name", System.Data.SqlDbType.NVarChar, MaxGroupName) { Value = n },
                new SqlParameter("@Description", System.Data.SqlDbType.NVarChar, MaxDescription) { Value = (object?)d ?? DBNull.Value },
                By(user));
        }
        catch (SqlException ex) when (ex.Number is 50011 or 2627 or 2601)
        {
            throw new PayerGroupException($"A payer group named \"{n}\" already exists.");
        }
    }

    public async Task<IReadOnlyList<PayerAutoAssigned>> AutoAssignAsync(IReadOnlyCollection<string> payerNames, string? labName, string? user, CancellationToken ct)
    {
        var names = payerNames.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim())
            .Select(n => n.Length <= MaxKeyLength ? n : n[..MaxKeyLength]).Distinct(StringComparer.Ordinal).ToList();
        var rows = new List<PayerAutoAssigned>();
        if (names.Count == 0) return rows;

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand("dbo.usp_CashForecastPayerGroup_AutoAssign", conn)
        {
            CommandType = System.Data.CommandType.StoredProcedure,
            CommandTimeout = 120,
        };
        cmd.Parameters.Add(Json("@PayerNames", names));
        cmd.Parameters.Add(new SqlParameter("@LabName", System.Data.SqlDbType.NVarChar, 100) { Value = (object?)labName?.Trim() ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@ChangedBy", System.Data.SqlDbType.NVarChar, MaxUser) { Value = Trim(user) ?? "system" });
        cmd.Parameters.Add(new SqlParameter("@Source", System.Data.SqlDbType.VarChar, 10) { Value = "Auto" });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            rows.Add(new PayerAutoAssigned(r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
        return rows;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Payer keys as stored: trimmed, distinct, at most <see cref="MaxKeys"/> of at most <see cref="MaxKeyLength"/> characters.</summary>
    internal static IReadOnlyList<string> CheckKeys(IReadOnlyCollection<string>? keys)
    {
        var list = (keys ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (list.Count > MaxKeys) throw new PayerGroupException($"Select at most {MaxKeys} payers at a time.");
        if (list.Any(k => k.Length > MaxKeyLength)) throw new PayerGroupException("A payer key is too long.");
        return list;
    }

    private static SqlParameter Json(string name, IEnumerable<string> values) =>
        new(name, System.Data.SqlDbType.NVarChar, -1) { Value = System.Text.Json.JsonSerializer.Serialize(values) };

    private static string? Trim(string? user) =>
        string.IsNullOrWhiteSpace(user) ? null : user.Length <= MaxUser ? user : user[..MaxUser];

    private static SqlParameter By(string? user) =>
        new("@By", System.Data.SqlDbType.NVarChar, MaxUser) { Value = (object?)Trim(user) ?? DBNull.Value };

    private async Task<int> ExecuteAsync(string sql, CancellationToken ct, params SqlParameter[] parameters)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        cmd.Parameters.AddRange(parameters);
        try
        {
            var v = await cmd.ExecuteScalarAsync(ct);
            return v is null or DBNull ? 0 : Convert.ToInt32(v);
        }
        catch (SqlException ex) when (ex.Number == 50010)
        {
            throw new PayerGroupException("The payer group does not exist or is not active. Reload the page.");
        }
    }
}

/// <summary>
/// The search on Admin &gt; Forecasting Summary, Payer grouping. A payer matches by its name (a word starting with
/// the text typed), and also through the groups the text names: typing "BCBS" finds the group whose rule is BCBS,
/// so every payer matching one of that group's phrases ("BLUE CROSS", "ANTHEM", …) is suggested too, and so is
/// every payer already in it. Typing "Aetna" finds every Aetna spelling the same way.
/// </summary>
public static class PayerGroupSearch
{
    public const int DefaultLimit = 300;

    public static IReadOnlyList<PayerSuggestion> Find(PayerGroupSnapshot snapshot, string? text, int limit = DefaultLimit)
    {
        var q = PayerGroupMap.Key(text);
        if (q.Length < 2) return [];

        // Groups the text names: its name, or a rule phrase starting with the text (BLUE → BLUE CROSS), or a
        // phrase the text contains as whole words ("BCBS of Texas" → BCBS).
        var padded = " " + q + " ";
        var named = snapshot.Groups
            .Where(g => !g.IsSystem && g.IsActive)
            .Select(g => (Group: g, Phrases: g.Phrases.Where(p => WordStart(p, q) || padded.Contains(" " + p + " ", StringComparison.Ordinal)).ToList(),
                ByName: WordStart(PayerGroupMap.Key(g.Name), q)))
            .Where(x => x.ByName || x.Phrases.Count > 0)
            .ToList();
        var groupPhrases = named.SelectMany(x => x.Group.Phrases.Select(p => (Phrase: p, x.Group.Name))).ToList();
        var namedIds = named.Select(x => x.Group.Id).ToHashSet();

        var hits = new List<(PayerSuggestion S, int Rank)>();
        foreach (var m in snapshot.Members)
        {
            string? reason = null; int rank = 0;
            if (WordStart(m.PayerKey, q)) { reason = "name"; rank = 0; }
            else
            {
                var key = " " + m.PayerKey + " ";
                var rule = groupPhrases.FirstOrDefault(p => key.Contains(" " + p.Phrase + " ", StringComparison.Ordinal));
                if (rule.Phrase is not null) { reason = $"rule \"{rule.Phrase}\" of {rule.Name}"; rank = 1; }
                else if (namedIds.Contains(m.GroupId)) { reason = "in " + snapshot.GroupName(m.GroupId); rank = 2; }
            }
            if (reason is not null)
                hits.Add((new PayerSuggestion(m.PayerKey, m.PayerName, m.GroupId, snapshot.GroupName(m.GroupId), m.IsConfirmed, m.Source, reason), rank));
        }

        return hits.OrderBy(h => h.Rank).ThenBy(h => h.S.PayerName, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, SqlCashForecastPayerGroupRepository.MaxKeys)).Select(h => h.S).ToList();
    }

    /// <summary>A word of <paramref name="key"/> starts with <paramref name="q"/> (both in key form).</summary>
    private static bool WordStart(string key, string q) =>
        key.StartsWith(q, StringComparison.Ordinal) || key.Contains(" " + q, StringComparison.Ordinal);
}

/// <summary>The shared payer groups, cached for a few minutes; the admin screen invalidates it on every change.</summary>
public interface ICashForecastPayerGroupSource
{
    Task<PayerGroupSnapshot> GetAsync(CancellationToken ct);
    void Invalidate();
}

public sealed class CashForecastPayerGroupSource : ICashForecastPayerGroupSource
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const string CacheKey = "CashForecast:PayerGroups";
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly IMemoryCache _cache;
    private readonly IServiceScopeFactory _scopes;

    public CashForecastPayerGroupSource(IMemoryCache cache, IServiceScopeFactory scopes)
    {
        _cache = cache;
        _scopes = scopes;
    }

    public async Task<PayerGroupSnapshot> GetAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(CacheKey, out PayerGroupSnapshot? hit) && hit is not null) return hit;
        await Gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(CacheKey, out hit) && hit is not null) return hit;
            using var scope = _scopes.CreateScope();
            var snapshot = await scope.ServiceProvider.GetRequiredService<ICashForecastPayerGroupRepository>().LoadAsync(ct);
            _cache.Set(CacheKey, snapshot, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Lifetime });
            return snapshot;
        }
        finally
        {
            Gate.Release();
        }
    }

    public void Invalidate() => _cache.Remove(CacheKey);
}
