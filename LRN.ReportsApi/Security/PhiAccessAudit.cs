using System.Data;
using System.Security.Claims;
using System.Threading.Channels;
using LRN.ReportsApi.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace LRN.ReportsApi.Security;

/// <summary>Bound to <c>Security:PhiAccessAudit</c>.</summary>
public sealed class PhiAccessAuditOptions
{
    public const string Section = "Security:PhiAccessAudit";

    public bool Enabled { get; set; } = true;

    /// <summary>Entries held in memory while the database is slow or down. Past this, new entries are counted and dropped.</summary>
    public int QueueCapacity { get; set; } = 20_000;

    public int BatchSize { get; set; } = 500;

    public int FlushIntervalSeconds { get; set; } = 2;
}

/// <summary>One row of dbo.PhiAccessAudit. Identifiers only - never names, search text or row values.</summary>
public sealed record PhiAccessAuditEntry
{
    public DateTime OccurredUtc { get; init; }
    public string UserName { get; init; } = string.Empty;
    public string? UserId { get; init; }
    public string? ClientType { get; init; }
    public string? Roles { get; init; }
    public string? LabIds { get; init; }
    public string HttpMethod { get; init; } = string.Empty;
    public string Endpoint { get; init; } = string.Empty;
    public string RequestPath { get; init; } = string.Empty;
    public string? RecordIds { get; init; }
    public int StatusCode { get; init; }
    public string Outcome { get; init; } = string.Empty;
    public string? ClientIp { get; init; }
    public string? CorrelationId { get; init; }
    public int DurationMs { get; init; }
}

public interface IPhiAccessAuditWriter
{
    /// <summary>Queues an entry. Never blocks and never throws; false when it had to be dropped.</summary>
    bool TryWrite(PhiAccessAuditEntry entry);
}

/// <summary>
/// HIPAA checklist API-07 / CC-17: who touched which lab's PHI, through which endpoint, with what
/// outcome, when and from where (45 CFR 164.312(b)).
///
/// <para>
/// Runs outside the JWT gate so it records refusals (401, 403) and failures (500) as well as
/// successes. It records <em>identifiers</em>: the route template, the request path without its
/// query string, lab ids, and record ids (claim, task, document, ...) taken from the route and query.
/// Search text, names and response bodies are never recorded.
/// </para>
/// </summary>
public sealed class PhiAccessAuditMiddleware
{
    private const int MaxRecordIdsLength = 1000;
    private const int MaxValueLength = 100;

    private readonly RequestDelegate _next;
    private readonly IPhiAccessAuditWriter _writer;
    private readonly IOptionsMonitor<PhiAccessAuditOptions> _options;

    public PhiAccessAuditMiddleware(RequestDelegate next, IPhiAccessAuditWriter writer, IOptionsMonitor<PhiAccessAuditOptions> options)
    {
        _next = next;
        _writer = writer;
        _options = options;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!_options.CurrentValue.Enabled || !ApiAccessPolicy.IsPhiPath(context.Request.Path))
        {
            await _next(context);
            return;
        }

        var started = DateTime.UtcNow;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var failed = false;
        try
        {
            await _next(context);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            var status = failed ? StatusCodes.Status500InternalServerError : context.Response.StatusCode;
            _writer.TryWrite(Build(context, status, started, (int)watch.ElapsedMilliseconds));
        }
    }

    /// <summary>The audit row for a finished request.</summary>
    public static PhiAccessAuditEntry Build(HttpContext context, int statusCode, DateTime startedUtc, int durationMs)
    {
        var user = context.User ?? new ClaimsPrincipal();
        var authenticated = user.Identity?.IsAuthenticated == true;

        var roles = user.Claims
            .Where(c => c.Type == ClaimTypes.Role || string.Equals(c.Type, "role", StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var endpoint = context.GetEndpoint() as RouteEndpoint;

        return new PhiAccessAuditEntry
        {
            OccurredUtc = startedUtc,
            UserName = Limit(authenticated ? LabAccess.UserName(user) ?? "(unnamed)" : "(anonymous)", 256),
            UserId = Limit(LabAccess.FirstClaim(user, ClaimTypes.NameIdentifier, "sub"), 100),
            ClientType = Limit(authenticated
                ? LabAccess.FirstClaim(user, "client_type") ?? user.Identity?.AuthenticationType
                : null, 50),
            Roles = Limit(string.Join(",", roles), 400),
            LabIds = Limit(string.Join(",", LabIds(context)), 200),
            HttpMethod = Limit(context.Request.Method, 10) ?? string.Empty,
            Endpoint = Limit(endpoint?.RoutePattern.RawText ?? context.Request.Path.Value, 400) ?? string.Empty,
            RequestPath = Limit(context.Request.Path.Value, 1000) ?? string.Empty,
            RecordIds = Limit(RecordIds(context), MaxRecordIdsLength),
            StatusCode = statusCode,
            Outcome = statusCode switch
            {
                < 400 => "Allowed",
                401 or 403 => "Denied",
                < 500 => "Rejected",
                _ => "Error"
            },
            ClientIp = Limit(context.Connection.RemoteIpAddress?.ToString(), 64),
            CorrelationId = Limit(context.TraceIdentifier, 100),
            DurationMs = durationMs
        };
    }

    private static IEnumerable<int> LabIds(HttpContext context)
    {
        if (context.Items.TryGetValue(RequireLabAccessFilter.LabIdsItemKey, out var seen) && seen is IEnumerable<int> fromFilter)
            return fromFilter.Distinct().OrderBy(i => i);

        // The filter did not run (401 at the gate, or a non-MVC endpoint): fall back to the query.
        return context.Request.Query
            .Where(q => string.Equals(q.Key, "labId", StringComparison.OrdinalIgnoreCase))
            .SelectMany(q => q.Value)
            .Select(v => int.TryParse(v, out var id) ? id : 0)
            .Where(id => id > 0)
            .Distinct()
            .OrderBy(i => i);
    }

    /// <summary>
    /// Record identifiers from the route and query string: any key ending in "Id" or "Key" except
    /// the lab (stored separately) and paging. A claim id identifies a record, which is what an
    /// access audit must hold; free-text values (search, names) never end in Id/Key and are skipped.
    /// </summary>
    public static string? RecordIds(HttpContext context)
    {
        var pairs = new List<string>();

        foreach (var (key, value) in context.Request.RouteValues)
            if (IsRecordKey(key) && value is not null) pairs.Add($"{key}={Limit(value.ToString(), MaxValueLength)}");

        foreach (var (key, values) in context.Request.Query)
            if (IsRecordKey(key))
                foreach (var v in values)
                    if (!string.IsNullOrWhiteSpace(v)) pairs.Add($"{key}={Limit(v, MaxValueLength)}");

        return pairs.Count == 0 ? null : string.Join(";", pairs.Distinct(StringComparer.OrdinalIgnoreCase));
    }

    private static bool IsRecordKey(string key) =>
        !string.Equals(key, "labId", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(key, "action", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(key, "controller", StringComparison.OrdinalIgnoreCase)
        && (key.EndsWith("Id", StringComparison.OrdinalIgnoreCase) || key.EndsWith("Key", StringComparison.OrdinalIgnoreCase));

    private static string? Limit(string? value, int max) =>
        value is null ? null : value.Length <= max ? value : value[..max];
}

/// <summary>
/// Queues audit rows in memory and writes them to dbo.PhiAccessAudit (LRNMaster) in batches, so a
/// request never waits on the audit insert. If the table is missing or the database is down, the
/// failure is logged (counts only, never the rows) and writing resumes when it recovers.
/// </summary>
public sealed class SqlPhiAccessAuditWriter : BackgroundService, IPhiAccessAuditWriter
{
    private readonly Channel<PhiAccessAuditEntry> _queue;
    private readonly IConfiguration _configuration;
    private readonly PhiAccessAuditOptions _options;
    private readonly ILogger<SqlPhiAccessAuditWriter> _logger;
    private long _dropped;
    private DateTime _lastFailureLogUtc = DateTime.MinValue;

    public SqlPhiAccessAuditWriter(IConfiguration configuration, IOptions<PhiAccessAuditOptions> options, ILogger<SqlPhiAccessAuditWriter> logger)
    {
        _configuration = configuration;
        _options = options.Value;
        _logger = logger;
        _queue = Channel.CreateBounded<PhiAccessAuditEntry>(new BoundedChannelOptions(Math.Max(100, _options.QueueCapacity))
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true
        });
    }

    public bool TryWrite(PhiAccessAuditEntry entry)
    {
        if (_queue.Writer.TryWrite(entry)) return true;
        Interlocked.Increment(ref _dropped);
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<PhiAccessAuditEntry>(_options.BatchSize);
        var interval = TimeSpan.FromSeconds(Math.Max(1, _options.FlushIntervalSeconds));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await _queue.Reader.WaitToReadAsync(stoppingToken)) break;
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            while (batch.Count < _options.BatchSize && _queue.Reader.TryRead(out var entry)) batch.Add(entry);
            await FlushAsync(batch, CancellationToken.None);
            batch.Clear();
        }

        // Shutdown: write what is left.
        while (_queue.Reader.TryRead(out var entry)) batch.Add(entry);
        await FlushAsync(batch, CancellationToken.None);
    }

    private async Task FlushAsync(List<PhiAccessAuditEntry> batch, CancellationToken ct)
    {
        if (batch.Count == 0) return;

        var dropped = Interlocked.Exchange(ref _dropped, 0);
        if (dropped > 0)
            _logger.LogError("PHI access audit queue was full; {Dropped} audit entries were dropped.", dropped);

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            LogFailure(null, batch.Count, "ConnectionStrings:DefaultConnection is not configured");
            return;
        }

        try
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            using var bulk = new SqlBulkCopy(connection) { DestinationTableName = "dbo.PhiAccessAudit", BatchSize = batch.Count };
            var table = ToTable(batch);
            foreach (DataColumn column in table.Columns) bulk.ColumnMappings.Add(column.ColumnName, column.ColumnName);
            await bulk.WriteToServerAsync(table, ct);
        }
        catch (Exception ex)
        {
            LogFailure(ex, batch.Count, "write failed");
        }
    }

    private void LogFailure(Exception? ex, int count, string reason)
    {
        // At most once a minute: an outage must not turn into one log line per request.
        if (DateTime.UtcNow - _lastFailureLogUtc < TimeSpan.FromMinutes(1)) return;
        _lastFailureLogUtc = DateTime.UtcNow;
        _logger.LogError(PhiRedactor.Wrap(ex),
            "PHI access audit: {Count} entries not written ({Reason}). Run Database/LRN.ReportsApi/PhiAccessAudit_Setup.sql in LRNMaster if dbo.PhiAccessAudit is missing.",
            count, reason);
    }

    public static DataTable ToTable(IEnumerable<PhiAccessAuditEntry> entries)
    {
        var table = new DataTable();
        table.Columns.Add("OccurredUtc", typeof(DateTime));
        table.Columns.Add("UserName", typeof(string));
        table.Columns.Add("UserId", typeof(string));
        table.Columns.Add("ClientType", typeof(string));
        table.Columns.Add("Roles", typeof(string));
        table.Columns.Add("LabIds", typeof(string));
        table.Columns.Add("HttpMethod", typeof(string));
        table.Columns.Add("Endpoint", typeof(string));
        table.Columns.Add("RequestPath", typeof(string));
        table.Columns.Add("RecordIds", typeof(string));
        table.Columns.Add("StatusCode", typeof(int));
        table.Columns.Add("Outcome", typeof(string));
        table.Columns.Add("ClientIp", typeof(string));
        table.Columns.Add("CorrelationId", typeof(string));
        table.Columns.Add("DurationMs", typeof(int));

        foreach (var e in entries)
        {
            table.Rows.Add(e.OccurredUtc, e.UserName, (object?)e.UserId ?? DBNull.Value, (object?)e.ClientType ?? DBNull.Value,
                (object?)e.Roles ?? DBNull.Value, (object?)e.LabIds ?? DBNull.Value, e.HttpMethod, e.Endpoint, e.RequestPath,
                (object?)e.RecordIds ?? DBNull.Value, e.StatusCode, e.Outcome, (object?)e.ClientIp ?? DBNull.Value,
                (object?)e.CorrelationId ?? DBNull.Value, e.DurationMs);
        }

        return table;
    }
}
