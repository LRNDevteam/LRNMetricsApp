using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace LRN.ReportsApi.Security;

/// <summary>Bound to <c>Security:RateLimiting</c>.</summary>
public sealed class ApiRateLimitOptions
{
    public const string Section = "Security:RateLimiting";

    public bool Enabled { get; set; } = true;

    /// <summary>Requests per minute for one signed-in user or API client.</summary>
    public int AuthenticatedPermitsPerMinute { get; set; } = 1200;

    /// <summary>Requests per minute from one IP address with no signed-in user (health, client-logs, public resolve).</summary>
    public int AnonymousPermitsPerMinute { get; set; } = 120;

    /// <summary>POST /api/auth/token attempts per minute from one IP address.</summary>
    public int TokenPermitsPerMinute { get; set; } = 10;
}

/// <summary>
/// HIPAA checklist API-12: request rate limits per caller and per IP.
///
/// <para>
/// A signed-in user or API client is limited by identity, so one runaway browser tab or script
/// cannot drain the lab databases. Anonymous traffic - and the public payer resolve identity, which
/// every external caller shares - is limited per IP. The token endpoint has its own, much smaller
/// limit, on top of the per-client lockout in AuthController, so client secrets cannot be guessed at
/// speed. Over the limit the API answers 429 with Retry-After.
/// </para>
/// </summary>
public static class ApiRateLimiting
{
    public const string TokenPolicy = "token";

    public static IServiceCollection AddLrnRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(ApiRateLimitOptions.Section).Get<ApiRateLimitOptions>() ?? new ApiRateLimitOptions();

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.OnRejected = async (context, ct) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new { message = "Too many requests. Wait a moment and try again." }, ct);
            };

            if (options.Enabled)
                limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http => Partition(http, options));

            limiter.AddPolicy(TokenPolicy, http => options.Enabled
                ? RateLimitPartition.GetFixedWindowLimiter("token:" + ClientIp(http), _ => Window(options.TokenPermitsPerMinute))
                : RateLimitPartition.GetNoLimiter("token"));
        });

        return services;
    }

    /// <summary>The partition a request counts against: its user, or its IP when there is no real user.</summary>
    public static string PartitionKey(HttpContext http)
    {
        var identity = http.User?.Identity;
        var isRealUser = identity?.IsAuthenticated == true
            && !string.Equals(identity.AuthenticationType, "LRNPublicResolve", StringComparison.Ordinal);

        if (isRealUser)
        {
            var name = LabAccess.FirstClaim(http.User!, System.Security.Claims.ClaimTypes.NameIdentifier, "sub")
                ?? LabAccess.UserName(http.User!);
            if (!string.IsNullOrWhiteSpace(name)) return "user:" + name.ToLowerInvariant();
        }

        return "ip:" + ClientIp(http);
    }

    private static RateLimitPartition<string> Partition(HttpContext http, ApiRateLimitOptions options)
    {
        var key = PartitionKey(http);
        var permits = key.StartsWith("user:", StringComparison.Ordinal)
            ? options.AuthenticatedPermitsPerMinute
            : options.AnonymousPermitsPerMinute;
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => Window(permits));
    }

    private static FixedWindowRateLimiterOptions Window(int permitsPerMinute) => new()
    {
        PermitLimit = Math.Max(1, permitsPerMinute),
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
        AutoReplenishment = true
    };

    private static string ClientIp(HttpContext http) => http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
