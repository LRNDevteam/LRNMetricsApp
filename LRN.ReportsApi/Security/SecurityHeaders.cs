namespace LRN.ReportsApi.Security;

/// <summary>
/// Response headers set on every response, before the endpoint runs (an endpoint may still set
/// a stricter value of its own, as document downloads do).
/// </summary>
public static class SecurityHeaders
{
    public const string NoStore = "no-store, no-cache, must-revalidate, private";

    public static void Apply(HttpContext context, bool isDevelopment)
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
        headers["Content-Security-Policy"] = isDevelopment
            ? "default-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; script-src 'self' 'unsafe-inline'; connect-src 'self' http://localhost:* https://localhost:* ws://localhost:* wss://localhost:* http://127.0.0.1:* https://127.0.0.1:* ws://127.0.0.1:* wss://127.0.0.1:*"
            : "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

        // HIPAA checklist API-08: no API response - claim grids, notes, exports, documents - may be
        // kept by the browser, a proxy or a CDN. Every /api response is PHI or may become so, so the
        // rule is global rather than per endpoint.
        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            headers.CacheControl = NoStore;
            headers.Pragma = "no-cache";
            headers.Expires = "0";
        }

        if (context.Request.IsHttps)
        {
            headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
        }
    }
}
