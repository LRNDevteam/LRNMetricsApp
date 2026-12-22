using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Microsoft.Playwright;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>What one page of the snapshot holds (for logs, the size guard and the review).</summary>
public sealed record RevenueAnalysisPageSnapshotInfo(string PageId, int Chars, int Panels, int Charts, int Tables, string? Warning);

/// <summary>
/// The dashboard snapshot of section 1A of the prompt (docs/dashboard/Revenue Dashboard.md): the whole document,
/// and each page on its own (step 7 sends one page per AI call, with the filter context).
/// </summary>
public sealed class RevenueAnalysisSnapshot
{
    public required string Json { get; init; }
    public required IReadOnlyList<RevenueAnalysisPageSnapshotInfo> Pages { get; init; }

    /// <summary>page_id -> that page's object, as JSON.</summary>
    public required IReadOnlyDictionary<string, string> PageJson { get; init; }

    /// <summary>The snapshot's filter_context, as JSON.</summary>
    public required string FilterContextJson { get; init; }

    /// <summary>Script errors the page reported while it was read (the figures may then be incomplete).</summary>
    public required IReadOnlyList<string> PageErrors { get; init; }
}

/// <summary>
/// Opens a built Revenue Analysis page in headless Chromium (Playwright), waits for its first render
/// (<c>window.__raReady</c>) and runs <c>snapshot-extractor.js</c> (kept beside the template, embedded here, never
/// part of the page users get) to read what each of the nine analysis pages displays.
/// The page is opened from a local file with every network request blocked; Source Data is never read.
/// </summary>
public sealed class RevenueAnalysisSnapshotExtractor
{
    /// <summary>Prompt section 6, in dashboard order.</summary>
    public static readonly IReadOnlyList<string> PageIds =
        ["overview", "trends", "payer", "service", "cpt", "provider_clinic", "provider_referring", "claimstatus", "denial"];

    private const string ScriptResource = "RevenueAnalysisSnapshotExtractor.js";
    private static readonly Lazy<string> Script = new(() =>
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(ScriptResource)
            ?? throw new InvalidOperationException($"Embedded resource {ScriptResource} is missing from the build.");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    });

    private readonly RevenueAnalysisWeeklyOptions _options;
    private readonly ILogger? _log;

    public RevenueAnalysisSnapshotExtractor(RevenueAnalysisWeeklyOptions options, ILogger? log = null)
    {
        _options = options;
        _log = log;
    }

    /// <summary>
    /// Reads the page at <paramref name="pagePath"/> (.html, or the stored .html.gz). <paramref name="pages"/>: a
    /// subset of <see cref="PageIds"/>, or null for all nine. The page must be the one built without AI insights.
    /// </summary>
    public async Task<RevenueAnalysisSnapshot> ExtractAsync(string pagePath, IReadOnlyCollection<string>? pages, CancellationToken ct)
    {
        if (pages is not null && pages.FirstOrDefault(p => !PageIds.Contains(p)) is { } unknown)
            throw new ArgumentException($"Unknown page_id '{unknown}'.", nameof(pages));

        // The page carries the week's claims: a .gz is opened from a run-only copy, deleted afterwards.
        string? temp = null;
        try
        {
            var htmlPath = pagePath;
            if (pagePath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                var dir = Path.Combine(Path.GetTempPath(), "LRN-RevenueAnalysis");
                Directory.CreateDirectory(dir);
                temp = htmlPath = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".html");
                await using var src = new GZipStream(File.OpenRead(pagePath), CompressionMode.Decompress);
                await using var dst = File.Create(temp);
                await src.CopyToAsync(dst, ct);
            }
            return await ExtractHtmlAsync(Path.GetFullPath(htmlPath), pages, ct);
        }
        finally
        {
            if (temp is not null) try { File.Delete(temp); } catch { /* the hourly sweep removes it */ }
        }
    }

    private async Task<RevenueAnalysisSnapshot> ExtractHtmlAsync(string htmlPath, IReadOnlyCollection<string>? pages, CancellationToken ct)
    {
        var o = _options.Playwright;
        var timeout = TimeSpan.FromSeconds(Math.Max(30, o.PageTimeoutSeconds));
        var errors = new List<string>();
        var started = DateTime.UtcNow;

        UseBrowsersPath(o.BrowsersPath);
        using var playwright = await Microsoft.Playwright.Playwright.CreateAsync();
        await using var browser = await LaunchAsync(playwright, o.Channel);
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1600, Height = 1200 },
            ReducedMotion = ReducedMotion.Reduce,
            BypassCSP = true,           // the extractor is injected; the page itself is unchanged
            AcceptDownloads = false,
        });
        // Offline: the page and its data are all in the file; anything else (fonts) is refused.
        await context.RouteAsync(url => !url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                                        && !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase),
            route => route.AbortAsync());

        var page = await context.NewPageAsync();
        page.SetDefaultTimeout((float)timeout.TotalMilliseconds);
        page.PageError += (_, e) => { lock (errors) errors.Add(Trim(e)); };
        // Console errors, except the requests refused above (the web fonts): those are expected offline.
        page.Console += (_, m) =>
        {
            if (m.Type == "error" && !m.Text.StartsWith("Failed to load resource", StringComparison.Ordinal))
                lock (errors) errors.Add(Trim(m.Text));
        };

        await page.GotoAsync(new Uri(htmlPath).AbsoluteUri, new PageGotoOptions { WaitUntil = WaitUntilState.Load });
        await page.WaitForFunctionAsync("() => window.__raReady === true", null,
            new PageWaitForFunctionOptions { PollingInterval = 250 });

        await page.EvaluateAsync(Script.Value);
        var remaining = timeout - (DateTime.UtcNow - started);
        var json = await page.EvaluateAsync<string>("o => window.__raExtract(o)", new
        {
            pages = pages?.ToArray(),
            maxChars = _options.AiInsights.MaxSnapshotChars,
            maxTableRows = _options.AiInsights.MaxTableRows,
        }).WaitAsync(remaining > TimeSpan.FromSeconds(30) ? remaining : TimeSpan.FromSeconds(30), ct);

        var result = Read(json, pages ?? PageIds, errors);
        _log?.LogInformation("Revenue Analysis snapshot: {Pages} pages, {Chars:N0} characters in {Seconds:N1}s{Errors}",
            result.Pages.Count, result.Json.Length, (DateTime.UtcNow - started).TotalSeconds,
            errors.Count == 0 ? "" : $"; {errors.Count} page script error(s)");
        return result;
    }

    /// <summary>Checks the snapshot holds exactly the pages asked for, in order, and splits it per page.</summary>
    internal static RevenueAnalysisSnapshot Read(string json, IEnumerable<string> expected, IReadOnlyList<string> errors)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var ids = new List<string>();
        var infos = new List<RevenueAnalysisPageSnapshotInfo>();
        var perPage = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in root.GetProperty("pages").EnumerateArray())
        {
            var id = p.GetProperty("page_id").GetString() ?? "";
            ids.Add(id);
            int panels = 0, charts = 0, tables = 0;
            foreach (var b in p.GetProperty("blocks").EnumerateArray())
            {
                if (b.GetProperty("kind").GetString() != "panel") continue;
                panels++;
                charts += b.GetProperty("charts").GetArrayLength();
                tables += b.GetProperty("tables").GetArrayLength();
            }
            var raw = p.GetRawText();
            perPage[id] = raw;
            var warning = p.TryGetProperty("extract_warning", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            infos.Add(new RevenueAnalysisPageSnapshotInfo(id, raw.Length, panels, charts, tables, warning));
        }
        var want = expected.ToList();
        if (!ids.SequenceEqual(want))
            throw new InvalidOperationException($"The snapshot has pages [{string.Join(", ", ids)}], expected [{string.Join(", ", want)}].");

        return new RevenueAnalysisSnapshot
        {
            Json = json,
            Pages = infos,
            PageJson = perPage,
            FilterContextJson = root.GetProperty("filter_context").GetRawText(),
            PageErrors = errors.ToList(),
        };
    }

    /// <summary>Installs Playwright's Chromium into RevenueAnalysisWeekly:Playwright:BrowsersPath (downloads it).</summary>
    public static int InstallBrowser(string? browsersPath)
    {
        UseBrowsersPath(browsersPath);
        return Microsoft.Playwright.Program.Main(["install", "chromium"]);
    }

    private static void UseBrowsersPath(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            Environment.SetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH", path);
    }

    private static async Task<IBrowser> LaunchAsync(IPlaywright playwright, string? channel)
    {
        try
        {
            return await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true,
                Channel = string.IsNullOrWhiteSpace(channel) ? null : channel,
            });
        }
        catch (PlaywrightException ex)
        {
            throw new InvalidOperationException(
                "The headless browser could not be started. Run LRN.SnapshotGenerator.exe --install-browser as the service " +
                "account (or set RevenueAnalysisWeekly:Playwright:BrowsersPath), or set RevenueAnalysisWeekly:Playwright:Channel " +
                "to \"msedge\" to use the installed Edge. " + Trim(ex.Message), ex);
        }
    }

    private static string Trim(string s) => s.Length > 500 ? s[..500] + "…" : s;
}
