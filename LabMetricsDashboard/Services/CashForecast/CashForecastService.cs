using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using LRN.CashForecast;
using LRN.CashForecast.Views;
using Microsoft.Extensions.Caching.Memory;

namespace LabMetricsDashboard.Services.CashForecast;

/// <summary>A lab prepared for forecasting, with what the page needs to know about where it came from.</summary>
/// <param name="MappingReady">The stored configuration's IsEnabled: onboarding has finished the mapping.</param>
public sealed record CashForecastLabContext(PreparedLab Prepared, int ConfigVersion, bool MappingReady, DateTime DataReadAtUtc, string Key);

/// <summary>One forecast run on a prepared lab (cached by as-of and parameter overrides).</summary>
public sealed record CashForecastRunContext(CashForecastLabContext Lab, ForecastRun Run, string Key);

/// <summary>The lab has no stored Cash Forecast configuration (set it up under Master Values &gt; Cash Forecast Mapping).</summary>
public sealed class CashForecastNotConfiguredException(string labName)
    : Exception($"{labName} has no Cash Forecast configuration yet. Map it under Master Values > Cash Forecast Mapping first.")
{
    public string LabName { get; } = labName;
}

/// <summary>A request the engine cannot run (bad parameter, dimension or date). The message is safe to show.</summary>
public sealed class CashForecastRequestException(string message) : Exception(message);

public interface ICashForecastService
{
    /// <summary>The lab's data standardised under its stored configuration. <paramref name="refresh"/> re-reads the lab.</summary>
    /// <exception cref="CashForecastNotConfiguredException"/>
    Task<CashForecastLabContext> GetLabAsync(string labName, bool refresh, CancellationToken ct);

    /// <summary>A live forecast as of <paramref name="asOf"/> (default: the lab's as-of) with what-if overrides.</summary>
    Task<CashForecastRunContext> RunAsync(string labName, DateOnly? asOf, IReadOnlyDictionary<string, JsonElement>? overrides,
        bool refresh, CancellationToken ct);

    /// <summary>Back-test as of <paramref name="pastAsOf"/> (default: 91 days before the live as-of) with the same overrides.</summary>
    Task<BacktestView> BacktestAsync(string labName, DateOnly? pastAsOf, DateOnly? liveAsOf,
        IReadOnlyDictionary<string, JsonElement>? overrides, CancellationToken ct);

    /// <summary>A performance view of a run, cached with the run.</summary>
    PerformanceResult Performance(CashForecastRunContext run, string dim, string? by);

    /// <summary>The workbook's other sheets for a run (assumptions, not yet billed, rates, trend, not-credentialed impact), cached with the run.</summary>
    ForecastSheetsView Sheets(CashForecastRunContext run);
}

/// <summary>
/// Design §7: a load cache (the lab's rows standardised under its config, keyed by lab, data read and
/// config version) and a run cache (keyed by the load, as-of and parameter overrides). Performance views
/// and drill-downs reuse the cached run. Everything slides out after 30 minutes unused; saving a new
/// config version or re-reading the lab changes the key, so stale entries are never served.
/// </summary>
public sealed class CashForecastService : ICashForecastService
{
    public static readonly TimeSpan Sliding = TimeSpan.FromMinutes(30);
    public const int MaxHorizonWeeks = 52;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CreateLock = new();

    private readonly ICashForecastConfigRepository _configs;
    private readonly ICashForecastSourceCache _source;
    private readonly IMemoryCache _cache;
    private readonly ILogger<CashForecastService> _logger;
    private readonly ICashForecastPayerGroupSource? _payerGroups;

    /// <param name="payerGroups">The shared payer groups, read only for a lab whose method is payer_group_mode.</param>
    public CashForecastService(ICashForecastConfigRepository configs, ICashForecastSourceCache source, IMemoryCache cache,
        ILogger<CashForecastService> logger, ICashForecastPayerGroupSource? payerGroups = null)
    {
        _configs = configs;
        _source = source;
        _cache = cache;
        _logger = logger;
        _payerGroups = payerGroups;
    }

    private static MemoryCacheEntryOptions Entry => new() { SlidingExpiration = Sliding };

    /// <summary>
    /// The payer groups a config prices with: only payer_group_mode uses them, so every other lab is unchanged and
    /// does not depend on the payer-group tables. Their version goes in the cache key, so regrouping on Admin &gt;
    /// Forecasting Summary changes the forecast at the next run.
    /// </summary>
    internal static async Task<LRN.CashForecast.Source.PayerGroupMap?> PayerGroupsForAsync(
        LabForecastConfig config, ICashForecastPayerGroupSource? source, CancellationToken ct)
    {
        if (config.ExpectedAmountMethodOrDefault != LabForecastConfig.ExpectedPayerGroupMode || source is null) return null;
        try { return (await source.GetAsync(ct)).Map; }
        catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number == 208)
        {
            throw new CashForecastRequestException("The payer groups are not installed. Run Database/CashForecast/LRNMaster/02_CashForecast_PayerGroups.sql on LRNMaster.");
        }
    }

    public async Task<CashForecastLabContext> GetLabAsync(string labName, bool refresh, CancellationToken ct)
    {
        var stored = await _configs.GetAsync(labName, ct) ?? throw new CashForecastNotConfiguredException(labName);
        var data = await _source.GetAsync(labName, refresh, ct);
        var groups = await PayerGroupsForAsync(stored.Config, _payerGroups, ct);
        var key = $"CashForecast:Lab:{labName.ToUpperInvariant()}:{data.ReadAtUtc.Ticks}:v{stored.Version}"
            + (groups is null ? "" : ":pg" + groups.Version);
        if (_cache.TryGetValue(key, out CashForecastLabContext? hit) && hit is not null) return hit;

        var gate = Gates.GetOrAdd(labName, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out hit) && hit is not null) return hit;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            PreparedLab prepared;
            try { prepared = PreparedLab.Create(labName, data.Map(stored.Config, groups), stored.Config); }
            catch (InvalidOperationException ex) { throw new CashForecastRequestException(ex.Message); }
            _logger.LogInformation("Cash forecast: prepared {Lab} (config v{Version}, {Claims} claims) in {Ms} ms.",
                labName, stored.Version, prepared.Claims.Count, sw.ElapsedMilliseconds);
            var ctx = new CashForecastLabContext(prepared, stored.Version, stored.IsEnabled, data.ReadAtUtc, key);
            _cache.Set(key, ctx, Entry);
            return ctx;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<CashForecastRunContext> RunAsync(string labName, DateOnly? asOf, IReadOnlyDictionary<string, JsonElement>? overrides,
        bool refresh, CancellationToken ct)
    {
        var lab = await GetLabAsync(labName, refresh, ct);
        var P = ResolveParams(lab.Prepared.BaseParams, overrides);
        var A = asOf ?? lab.Prepared.DefaultAsOf;
        CheckDate(lab.Prepared, A, "as-of");
        var key = $"{lab.Key}:run:{A:yyyy-MM-dd}:{OverridesKey(overrides)}";
        var run = Cached(key, () => ForecastEngine.Run(lab.Prepared.Claims, A, P));
        return new CashForecastRunContext(lab, run, key);
    }

    public async Task<BacktestView> BacktestAsync(string labName, DateOnly? pastAsOf, DateOnly? liveAsOf,
        IReadOnlyDictionary<string, JsonElement>? overrides, CancellationToken ct)
    {
        var lab = await GetLabAsync(labName, false, ct);
        var P = ResolveParams(lab.Prepared.BaseParams, overrides);
        var live = liveAsOf ?? lab.Prepared.DefaultAsOf;
        var past = pastAsOf ?? live.AddDays(-91);
        CheckDate(lab.Prepared, past, "back-test date");
        var key = $"{lab.Key}:bt:{past:yyyy-MM-dd}:{OverridesKey(overrides)}";
        var result = Cached(key, () => ForecastEngine.Backtest(lab.Prepared.Claims, past, P));
        return ForecastQueries.Backtest(result, live);
    }

    public PerformanceResult Performance(CashForecastRunContext run, string dim, string? by) =>
        Cached($"{run.Key}:perf:{dim}:{by}", () =>
            PerformanceEngine.Performance(run.Lab.Prepared.Claims, run.Run, dim, by, run.Lab.Prepared.Lines));

    /// <summary>Days before the as-of of the two past-date checks (the reporting team's 09/17 and 06/18 for 12/17).</summary>
    public static readonly IReadOnlyList<int> ImpactBacktestDays = [91, 182];

    public ForecastSheetsView Sheets(CashForecastRunContext run) =>
        Cached($"{run.Key}:sheets", () =>
        {
            var lab = run.Lab.Prepared;
            NotCredentialedImpact? impact = null;
            if (lab.Claims.Any(c => c.NotCredentialed))
            {
                // The same run with those payers treated as normal payers; every other rule unchanged.
                var all = Cached($"{run.Lab.Key}:allcredentialed", () => ForecastSheets.AllCredentialed(lab.Claims));
                var without = ForecastEngine.Run(all, run.Run.AsOf, run.Run.Params);
                var bts = ImpactBacktestDays.Select(d => run.Run.AsOf.AddDays(-d)).Where(d => d >= lab.FirstDos)
                    .Select(d => ForecastEngine.Backtest(all, d, run.Run.Params)).ToList();
                impact = ForecastSheets.Impact(lab, run.Run, without, bts);
            }
            return ForecastSheets.Build(lab, run.Run, impact);
        });

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// One computation per key even when requests race: the Lazy is cached, not the value, and creating
    /// the entry is locked (IMemoryCache.GetOrCreate is not atomic). The computation runs outside the lock.
    /// </summary>
    private T Cached<T>(string key, Func<T> compute)
    {
        if (!_cache.TryGetValue(key, out Lazy<T>? lazy) || lazy is null)
        {
            lock (CreateLock)
            {
                if (!_cache.TryGetValue(key, out lazy) || lazy is null)
                {
                    lazy = new Lazy<T>(compute, LazyThreadSafetyMode.ExecutionAndPublication);
                    _cache.Set(key, lazy, Entry);
                }
            }
        }
        try { return lazy.Value; }
        catch
        {
            _cache.Remove(key);   // do not keep a failure
            throw;
        }
    }

    /// <summary>The lab's parameters with the request's what-ifs; unknown names and bad values are refused.</summary>
    public static ForecastParams ResolveParams(ForecastParams baseParams, IReadOnlyDictionary<string, JsonElement>? overrides)
    {
        if (overrides is null || overrides.Count == 0) return baseParams;
        var unknown = overrides.Keys.Where(k => !ForecastParams.Names.Contains(k)).ToList();
        if (unknown.Count > 0) throw new CashForecastRequestException($"Unknown parameter(s): {string.Join(", ", unknown)}.");
        ForecastParams p;
        try { p = baseParams.With(overrides); }
        catch (FormatException ex) { throw new CashForecastRequestException(ex.Message); }
        if (p.HorizonWeeks is < 1 or > MaxHorizonWeeks) throw new CashForecastRequestException($"horizon_weeks must be 1 to {MaxHorizonWeeks}.");
        if (p.RunRateWeeks < 1 || p.RunRateGapWeeks < 0 || p.YieldMonths < 1)
            throw new CashForecastRequestException("run_rate_weeks and yield_months must be 1 or more, run_rate_gap_weeks 0 or more.");
        if (p.VolumeFactor < 0 || p.IncludeUnbilled < 0 || p.DenialWorkingShare is < 0 or > 1 || p.PaidNotPostedShare is < 0 or > 1)
            throw new CashForecastRequestException("Shares must be 0 to 1; include_unbilled and volume_factor 0 or more.");
        return p;
    }

    /// <summary>A date the data can answer: not before the first DOS, not past the last data date by more than a year.</summary>
    private static void CheckDate(PreparedLab lab, DateOnly d, string what)
    {
        var first = lab.FirstDos;
        if (d < first || d > lab.LastDataDate.AddDays(366))
            throw new CashForecastRequestException($"The {what} {d:yyyy-MM-dd} is outside the lab's data ({first:yyyy-MM-dd} to {lab.LastDataDate:yyyy-MM-dd}).");
    }

    /// <summary>Order-independent key of the overrides (name=raw JSON), so equal what-ifs share a run.</summary>
    internal static string OverridesKey(IReadOnlyDictionary<string, JsonElement>? overrides)
    {
        if (overrides is null || overrides.Count == 0) return "-";
        var sb = new StringBuilder();
        foreach (var (k, v) in overrides.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            sb.Append(k).Append('=').Append(v.GetRawText()).Append(';');
        return sb.ToString();
    }
}
