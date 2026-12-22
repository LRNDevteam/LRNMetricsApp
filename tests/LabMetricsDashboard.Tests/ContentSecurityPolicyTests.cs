using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using LabMetricsDashboard.Helpers;
using Xunit;

namespace LabMetricsDashboard.Tests;

/// <summary>
/// HIPAA WEB-11: the dashboard's Content-Security-Policy, and the markup rules it depends on
/// (every inline script carries the nonce; no inline event handlers).
/// </summary>
[Trait("HIPAA", "WEB-11")]
public class ContentSecurityPolicyTests
{
    private const string Nonce = "AbC+dEf/GhI=";

    private static Dictionary<string, string> Directives(string policy) =>
        policy.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
              .Select(d => d.Split(' ', 2))
              .ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : string.Empty);

    [Fact]
    public void Production_policy_locks_scripts_to_self_and_the_nonce()
    {
        var d = Directives(ContentSecurityPolicy.Build(Nonce, isDevelopment: false, isHttps: true));

        Assert.Equal($"'self' 'nonce-{Nonce}'", d["script-src"]);
        Assert.Equal("'none'", d["script-src-attr"]);
        Assert.DoesNotContain("unsafe-inline", d["script-src"]);
        Assert.DoesNotContain("unsafe-eval", d["script-src"]);
        Assert.Equal("'self'", d["default-src"]);
        Assert.Equal("'none'", d["object-src"]);
        Assert.Equal("'self'", d["base-uri"]);
        Assert.Equal("'self'", d["frame-ancestors"]);
    }

    [Fact]
    public void Production_connect_src_is_same_origin_only()
    {
        var d = Directives(ContentSecurityPolicy.Build(Nonce, isDevelopment: false, isHttps: true));

        Assert.Equal("'self'", d["connect-src"]);
    }

    [Fact]
    public void Production_restricts_form_action_to_self_and_entra()
    {
        var d = Directives(ContentSecurityPolicy.Build(Nonce, isDevelopment: false, isHttps: true));

        Assert.Equal("'self' https://login.microsoftonline.com", d["form-action"]);
    }

    [Fact]
    public void Development_allows_localhost_connect_and_omits_form_action()
    {
        var d = Directives(ContentSecurityPolicy.Build(Nonce, isDevelopment: true, isHttps: true));

        Assert.Contains("https://localhost:*", d["connect-src"]);
        Assert.Contains("wss://localhost:*", d["connect-src"]);
        Assert.False(d.ContainsKey("form-action"));
        Assert.Equal($"'self' 'nonce-{Nonce}'", d["script-src"]);
    }

    [Fact]
    public void Upgrade_insecure_requests_only_over_https()
    {
        Assert.Contains("upgrade-insecure-requests", ContentSecurityPolicy.Build(Nonce, false, isHttps: true));
        Assert.DoesNotContain("upgrade-insecure-requests", ContentSecurityPolicy.Build(Nonce, false, isHttps: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_nonce_is_required(string? nonce)
    {
        Assert.Throws<ArgumentException>(() => ContentSecurityPolicy.Build(nonce!, false, true));
    }

    [Fact]
    public void Each_directive_appears_once()
    {
        var names = ContentSecurityPolicy.Build(Nonce, false, true)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.Split(' ')[0]).ToList();

        Assert.Equal(names.Count, names.Distinct().Count());
    }

    // ── Markup the policy depends on ───────────────────────────────────────────

    private static string DashboardRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "LabMetricsDashboard", "Views")))
            dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("LabMetricsDashboard not found."),
            "LabMetricsDashboard");
    }

    private static IEnumerable<string> MarkupFiles()
    {
        var root = DashboardRoot();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(root, "Views"), "*.cshtml", SearchOption.AllDirectories))
            yield return f;
        foreach (var f in Directory.EnumerateFiles(Path.Combine(root, "wwwroot", "js"), "*.js", SearchOption.AllDirectories))
            yield return f;
    }

    /// <summary>Lines that are comments only talk about markup; they are not markup.</summary>
    private static bool IsCommentLine(string line)
    {
        var t = line.TrimStart();
        return t.StartsWith("//") || t.StartsWith("*") || t.StartsWith("/*") || t.StartsWith("@*");
    }

    private static List<string> Find(Regex pattern) =>
        MarkupFiles()
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (f, line, n: i + 1)))
            .Where(x => !IsCommentLine(x.line) && pattern.IsMatch(x.line))
            .Select(x => $"{Path.GetRelativePath(DashboardRoot(), x.f)}:{x.n}: {x.line.Trim()}")
            .ToList();

    [Fact]
    public void Every_executable_script_tag_in_views_carries_the_nonce()
    {
        // JSON data islands (type="application/json") are not executed, so they need no nonce.
        var scriptWithoutNonce = new Regex(
            @"<script\b(?![^>]*\bnonce\s*=)(?![^>]*\btype\s*=\s*[""']application/(ld\+)?json)[^>]*>",
            RegexOptions.IgnoreCase);

        var offenders = Find(scriptWithoutNonce).Where(o => !o.Contains(".js:")).ToList();

        Assert.True(offenders.Count == 0, "Script tags without nonce:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void No_inline_event_handlers_in_views_or_site_scripts()
    {
        // script-src-attr 'none' blocks these; use data-autosubmit / data-confirm or addEventListener.
        var inlineHandler = new Regex(@"\son[a-z]{4,20}\s*=\s*\\?[""'`]", RegexOptions.IgnoreCase);

        var offenders = Find(inlineHandler);

        Assert.True(offenders.Count == 0, "Inline event handlers:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void No_javascript_urls()
    {
        var jsUrl = new Regex(@"(href|src|action)\s*=\s*[""']\s*javascript:", RegexOptions.IgnoreCase);

        var offenders = Find(jsUrl);

        Assert.True(offenders.Count == 0, "javascript: URLs:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void Nonce_is_never_written_into_a_javascript_string_by_razor()
    {
        // Razor HTML-encodes '+' as &#x2B;. Inside an attribute the browser decodes it; inside a
        // <script> string it does not, so the nonce silently mismatches on ~1 page load in 3.
        // Read it at runtime with document.currentScript.nonce instead.
        var nonceInJsString = new Regex(@"(?<!nonce=)['""]@Context\.Items\[""CspNonce""\]['""]");

        var offenders = Find(nonceInJsString);

        Assert.True(offenders.Count == 0, "Nonce written into a JS string:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void No_third_party_script_or_style_hosts_in_views()
    {
        var external = new Regex(@"<(script|link)\b[^>]*\b(src|href)\s*=\s*[""']https?://", RegexOptions.IgnoreCase);

        var offenders = Find(external);

        Assert.True(offenders.Count == 0, "External script/style references (blocked by CSP):\n" + string.Join("\n", offenders));
    }
}
