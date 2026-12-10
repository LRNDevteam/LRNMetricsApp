namespace LabMetricsDashboard.Helpers;

/// <summary>
/// The Content-Security-Policy sent on every LabMetricsDashboard response (HIPAA WEB-11).
///
/// Scripts: only files from this origin, plus inline &lt;script&gt; blocks carrying the
/// per-request nonce (<c>context.Items["CspNonce"]</c>). Inline event handlers
/// (onclick=, onchange=, …) are refused outright by <c>script-src-attr 'none'</c>; views use
/// data attributes wired up by wwwroot/js/site.js instead (data-autosubmit, data-confirm).
///
/// Deliberate allowances, and why:
/// <list type="bullet">
/// <item><c>style-src 'unsafe-inline'</c>: views carry hundreds of style="" attributes and
/// &lt;style&gt; blocks. Style injection cannot run script, so this is accepted.</item>
/// <item><c>frame-ancestors 'self'</c> (not 'none'): the site frames its own pages
/// (Executive Summary highlights, Report Snapshot Compare). Other origins cannot frame it.</item>
/// <item><c>img-src data: blob:</c>: Chart.js / canvas exports and inline icons.</item>
/// <item><c>form-action https://login.microsoftonline.com</c>: Entra sign-out redirects a POST
/// there, and browsers check form-action against redirects.</item>
/// <item>Development only: localhost connect-src (Vite / dev-server ports) and no
/// form-action (the login flow moves between local ports).</item>
/// </list>
/// RevenueAnalysisController replaces this header for its self-contained report page.
/// </summary>
public static class ContentSecurityPolicy
{
    public const string HeaderName = "Content-Security-Policy";

    /// <summary>Key under which the per-request nonce is stored in HttpContext.Items.</summary>
    public const string NonceItemKey = "CspNonce";

    private const string DevConnectSources =
        " http://localhost:* https://localhost:* ws://localhost:* wss://localhost:*" +
        " http://127.0.0.1:* https://127.0.0.1:* ws://127.0.0.1:* wss://127.0.0.1:*";

    /// <summary>Builds the policy for one response.</summary>
    /// <param name="nonce">The request's script nonce (base64).</param>
    /// <param name="isDevelopment">True in the Development environment only.</param>
    /// <param name="isHttps">True when the request arrived over HTTPS; adds upgrade-insecure-requests.</param>
    public static string Build(string nonce, bool isDevelopment, bool isHttps)
    {
        if (string.IsNullOrWhiteSpace(nonce))
            throw new ArgumentException("A CSP nonce is required.", nameof(nonce));

        var directives = new List<string>
        {
            "default-src 'self'",
            "base-uri 'self'",
            "object-src 'none'",
            "frame-ancestors 'self'",
        };

        if (!isDevelopment)
            directives.Add("form-action 'self' https://login.microsoftonline.com");

        directives.Add("img-src 'self' data: blob:");
        directives.Add("font-src 'self' data:");
        directives.Add("style-src 'self' 'unsafe-inline'");
        directives.Add($"script-src 'self' 'nonce-{nonce}'");
        directives.Add("script-src-attr 'none'");
        directives.Add("connect-src 'self'" + (isDevelopment ? DevConnectSources : string.Empty));
        directives.Add("frame-src 'self'");
        directives.Add("worker-src 'self'");
        directives.Add("manifest-src 'self'");

        if (isHttps)
            directives.Add("upgrade-insecure-requests");

        return string.Join("; ", directives);
    }
}
