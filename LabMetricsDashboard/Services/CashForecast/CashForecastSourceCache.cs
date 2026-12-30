using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace LabMetricsDashboard.Services.CashForecast;

public interface ICashForecastSourceCache
{
    /// <summary>
    /// The lab's rows as read, from memory when read in the last <see cref="CashForecastSourceCache.Lifetime"/>;
    /// <paramref name="refresh"/> re-reads the lab. One read per lab at a time: concurrent callers wait for it.
    /// </summary>
    Task<CashForecastSourceData> GetAsync(string labName, bool refresh, CancellationToken ct);

    void Evict(string labName);
}

/// <summary>
/// Raw lab rows (design §7 "load cache") so the config screen can re-map and re-run on every edit, and the
/// forecast page (Part 9) can run what-ifs, without re-reading the lab database each time.
/// </summary>
public sealed class CashForecastSourceCache : ICashForecastSourceCache
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    private readonly IMemoryCache _cache;
    private readonly IServiceScopeFactory _scopes;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);

    public CashForecastSourceCache(IMemoryCache cache, IServiceScopeFactory scopes)
    {
        _cache = cache;
        _scopes = scopes;
    }

    private static string Key(string lab) => "CashForecast:Source:" + lab.ToUpperInvariant();

    public async Task<CashForecastSourceData> GetAsync(string labName, bool refresh, CancellationToken ct)
    {
        if (!refresh && _cache.TryGetValue(Key(labName), out CashForecastSourceData? hit) && hit is not null) return hit;

        var gate = _gates.GetOrAdd(labName, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Another caller may have read it while this one waited (a refresh still re-reads once).
            if (!refresh && _cache.TryGetValue(Key(labName), out hit) && hit is not null) return hit;

            using var scope = _scopes.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<ICashForecastSourceRepository>();
            var data = await repo.ReadAsync(labName, ct);
            _cache.Set(Key(labName), data, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = Lifetime });
            return data;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Evict(string labName) => _cache.Remove(Key(labName));
}
