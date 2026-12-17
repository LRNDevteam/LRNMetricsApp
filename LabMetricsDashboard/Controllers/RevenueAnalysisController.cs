using System.Globalization;
using System.IO.Compression;
using LabMetricsDashboard.Filters;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Services;
using LabMetricsDashboard.Services.RevenueAnalysis;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LabMetricsDashboard.Controllers;

/// <summary>
/// Revenue Analysis - the report team's client dashboard (Overview, Trends, Payer, Panel &amp; Billing,
/// CPT, Clinic &amp; Provider, Claim Status, Denial, Source Data) generated from a lab's own Claim Level
/// and Line Level data.
/// <para><b>Weekly dashboards</b> (every user who can see the lab): LRN.SnapshotGenerator builds one per week
/// from that week's master data snapshot and stores it in the snapshot container. <b>Index</b> lists them;
/// <b>Weekly</b> opens one (each page in its own window, deep-linked by #hash) and <b>WeeklyDownload</b> saves it
/// as one self-contained HTML file for the client. Nobody builds these on demand.</para>
/// <para><b>Custom dashboards</b> (full admins only): the on-demand builder - live database or a snapshot week,
/// any DOS window - through Generate / Status / Page / Download / Delete. These never carry AI insights.</para>
/// <para>Lab resolution is authorization: only a lab the user can see is accepted, and a stored
/// dashboard is served only to users who can see its lab.</para>
/// </summary>
[Authorize]
public sealed class RevenueAnalysisController : Controller
{
    /// <summary>How many weeks of weekly dashboards the launcher lists (retention keeps about five).</summary>
    private const int WeeklyListWeeks = 12;

    private readonly LabSettings _labSettings;
    private readonly LabConfigOptions _labConfig;
    private readonly IRevenueAnalysisService _service;
    private readonly IMasterDataSnapshotRepository _snapshots;
    private readonly RevenueAnalysisWeeklyPages _weekly;
    private readonly IRevenueAnalysisRebuildRequests _rebuilds;
    private readonly ILogger<RevenueAnalysisController> _logger;

    public RevenueAnalysisController(
        LabSettings labSettings,
        LabConfigOptions labConfig,
        IRevenueAnalysisService service,
        IMasterDataSnapshotRepository snapshots,
        RevenueAnalysisWeeklyPages weekly,
        IRevenueAnalysisRebuildRequests rebuilds,
        ILogger<RevenueAnalysisController> logger)
    {
        _labSettings = labSettings;
        _labConfig = labConfig;
        _service = service;
        _snapshots = snapshots;
        _weekly = weekly;
        _rebuilds = rebuilds;
        _logger = logger;
    }

    /// <summary>Who may build custom dashboards and open the ones built: Admin, Super Admin, LRN Admin.</summary>
    private bool IsAdmin => MenuAccessFilter.IsFullAdmin(User);

    private string CurrentUser => User.Identity?.Name?.Trim() is { Length: > 0 } u ? u : "unknown";

    private List<string> VisibleLabs()
    {
        var claimed = User.Claims.Where(c => c.Type == "LabName").Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _labConfig.VisibleLabs(_labSettings.Labs.Keys.ToList(), claimed, IsAdmin)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private bool CanSeeLab(string? labKey) =>
        !string.IsNullOrWhiteSpace(labKey) && VisibleLabs().Contains(labKey, StringComparer.OrdinalIgnoreCase);

    /// <summary>The visible lab a snapshot run's lab name belongs to, or null when the user cannot see it.</summary>
    private string? VisibleLabFor(string? snapshotLabName) =>
        VisibleLabs().FirstOrDefault(k => RevenueAnalysisService.LabMatches(snapshotLabName, k, _labConfig.DisplayNameFor(k)));

    // GET /RevenueAnalysis?lab=Cove
    public async Task<IActionResult> Index(string? lab, CancellationToken ct)
    {
        var labs = VisibleLabs();
        var vm = new RevenueAnalysisIndexViewModel { AvailableLabs = labs, IsAdmin = IsAdmin };
        if (labs.Count == 0)
        {
            vm.Error = "No labs are available for your account.";
            return View(vm);
        }

        var requested = labs.FirstOrDefault(x => string.Equals(x, lab?.Trim(), StringComparison.OrdinalIgnoreCase));
        var labKey = LabSelectionHelper.Resolve(HttpContext, requested, labs);
        ViewData["SelectedLab"] = labKey;

        vm.LabKey = labKey;
        vm.LabDisplayName = _labConfig.DisplayNameFor(labKey);

        try
        {
            var weeks = await _weekly.ListForLabAsync(labKey, vm.LabDisplayName, WeeklyListWeeks, ct);
            if (weeks is null)
                vm.WeeklyError = "Weekly dashboards are not set up on this server yet (no snapshot index).";
            else
                vm.Weekly = weeks.Select(w => new RevenueAnalysisWeeklyOption(w.SnapshotFileId, w.WeekFolder,
                    DateOnly.FromDateTime(w.SnapshotDate), w.BuiltOn, w.Info, w.SnapshotRunId)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Weekly Revenue Analysis dashboards unavailable for {Lab}.", labKey);
            vm.WeeklyError = "Weekly dashboards could not be listed right now.";
        }

        if (!vm.IsAdmin) return View(vm);

        // ---- the admin's rebuild requests of the listed weeks
        if (vm.Weekly.Count > 0)
        {
            try
            {
                var runs = vm.Weekly.Select(w => w.SnapshotRunId).Distinct().ToList();
                vm.Rebuilds = (await _rebuilds.LatestAsync(runs, ct)).ToDictionary(p => p.Key, p => p.Value);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Revenue Analysis rebuild requests unavailable for {Lab}.", labKey);
            }
        }

        // ---- the admin's custom builder
        _labSettings.Labs.TryGetValue(labKey, out var config);
        vm.LiveAvailable = !string.IsNullOrWhiteSpace(config?.DbConnectionString);
        if (!vm.LiveAvailable) vm.LiveUnavailableReason = "No database connection is configured for this lab.";

        // Default window: January of last year through today - the same shape as the report team's file.
        var today = DateOnly.FromDateTime(DateTime.Today);
        vm.DefaultFrom = new DateOnly(today.Year - 1, 1, 1);
        vm.DefaultTo = today;

        try
        {
            var weeks = await _snapshots.GetReportWeeksAsync(12, ct);
            if (weeks is not null)
            {
                vm.Snapshots = weeks
                    .Where(w => RevenueAnalysisService.LabMatches(w.LabName, labKey, vm.LabDisplayName))
                    .Where(w => w.Reports.Any(r => r.IsData && Is(r.ReportCode, "CLAIMLEVEL"))
                                && w.Reports.Any(r => r.IsData && Is(r.ReportCode, "LINELEVEL")))
                    .OrderByDescending(w => w.SnapshotDate)
                    .Select(w => new RevenueAnalysisSnapshotOption(
                        w.SnapshotRunId,
                        $"Week {w.WeekFolder} (as of {w.SnapshotDate:MM/dd/yyyy})",
                        w.Reports.FirstOrDefault(r => Is(r.ReportCode, "CLAIMLEVEL"))?.RowCount ?? 0))
                    .ToList();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Snapshot weeks unavailable for Revenue Analysis ({Lab}).", labKey);
            vm.SnapshotError = "Weekly snapshots could not be listed right now.";
        }

        vm.Recent = _service.ListForLab(labKey);
        vm.DeletableTokens = vm.Recent.Where(m => CanDelete(User, m)).Select(m => m.Token).ToHashSet();
        return View(vm);
    }

    private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ======================================================================= weekly dashboards (every user)

    // GET /RevenueAnalysis/Weekly/{id}#payer - a weekly dashboard (id = its snapshot index file id), in its own window.
    [HttpGet("RevenueAnalysis/Weekly/{id:long}")]
    public async Task<IActionResult> Weekly(long id, CancellationToken ct)
    {
        var (file, path, denied) = await ResolveWeeklyAsync(id, ct);
        if (denied is not null) return denied;
        return ServePage(path!);
    }

    // GET /RevenueAnalysis/WeeklyDownload/{id} - the same page as one .html file to send to the client.
    [HttpGet("RevenueAnalysis/WeeklyDownload/{id:long}")]
    public async Task<IActionResult> WeeklyDownload(long id, CancellationToken ct)
    {
        var (file, path, denied) = await ResolveWeeklyAsync(id, ct);
        if (denied is not null) return denied;
        var labKey = VisibleLabFor(file!.LabName)!;
        return File(new GZipStream(System.IO.File.OpenRead(path!), CompressionMode.Decompress), "text/html; charset=utf-8",
            RevenueAnalysisWeeklyPages.DownloadFileName(_labConfig.DisplayNameFor(labKey), file.WeekFolder));
    }

    private async Task<(MasterDataSnapshotFileDetail? File, string? Path, IActionResult? Denied)> ResolveWeeklyAsync(long id, CancellationToken ct)
    {
        var file = await _weekly.GetAsync(id, ct);
        if (file is null)
            return (null, null, NotFound("This weekly dashboard is no longer available: a newer run of the week replaced it, " +
                                         "or it is older than the weeks kept. Open Revenue Analysis to pick a week."));
        if (VisibleLabFor(file.LabName) is null)
            return (null, null, Forbid());

        try
        {
            return (file, await _weekly.GetLocalPathAsync(file, ct), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Weekly Revenue Analysis {FileId} ({Path}) could not be read.", id, file.BlobPath);
            return (null, null, StatusCode(503, "The weekly dashboard could not be read from storage right now. Try again in a moment."));
        }
    }

    // POST /RevenueAnalysis/RebuildWeekly - full admins: ask LRN.SnapshotGenerator to build a week's dashboard again
    // (id = its page's snapshot index file id). regenerate = new AI Key Insights calls; otherwise the stored insights
    // are kept (and checked again against the rebuilt page).
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RebuildWeekly(long id, bool regenerate = false, CancellationToken ct = default)
    {
        if (!IsAdmin) return Json(new { ok = false, error = "Only admins can rebuild a weekly dashboard." });
        var file = await _weekly.GetAsync(id, ct);
        if (file is null) return Json(new { ok = false, error = "This weekly dashboard is no longer available. Reload the page." });
        if (VisibleLabFor(file.LabName) is null) return Json(new { ok = false, error = "You do not have access to that lab." });

        try
        {
            if (!await _rebuilds.RequestAsync(file.SnapshotRunId, file.LabId, file.LabName, regenerate, CurrentUser, ct))
                return Json(new { ok = false, error = "Rebuilds are not set up on this server yet (dbo.RevenueAnalysisRebuildRequest is missing)." });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Revenue Analysis rebuild request for run {Run} failed.", file.SnapshotRunId);
            return Json(new { ok = false, error = "The rebuild could not be requested right now. Try again in a moment." });
        }

        _logger.LogInformation("Revenue Analysis rebuild of {Lab} {Week} (run {Run}) requested by {User}, new AI insights: {Regenerate}.",
            file.LabName, file.WeekFolder, file.SnapshotRunId, CurrentUser, regenerate);
        return Json(new
        {
            ok = true,
            message = regenerate
                ? "Rebuild with new AI insights requested. The dashboard service picks it up within about 15 minutes; reload this page to see it."
                : "Rebuild requested. The dashboard service picks it up within about 15 minutes; reload this page to see it.",
        });
    }

    // ======================================================================= custom dashboards (admins)

    // POST /RevenueAnalysis/Generate
    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Generate(string? lab, string? source, string? dosFrom, string? dosTo, bool refresh = false)
    {
        if (!IsAdmin) return Json(new { ok = false, error = "Only admins can build a custom dashboard. Open a weekly dashboard instead." });
        if (!CanSeeLab(lab)) return Json(new { ok = false, error = "You do not have access to that lab." });
        var labKey = VisibleLabs().First(x => string.Equals(x, lab!.Trim(), StringComparison.OrdinalIgnoreCase));

        DateOnly? from = ParseDate(dosFrom), to = ParseDate(dosTo);
        if (from is { } f && to is { } t && f > t) (from, to) = (to, from);

        RevenueAnalysisSourceKind kind;
        long? runId = null;
        string? connection = null;
        if (string.Equals(source, "live", StringComparison.OrdinalIgnoreCase))
        {
            kind = RevenueAnalysisSourceKind.Live;
            _labSettings.Labs.TryGetValue(labKey, out var config);
            connection = config?.DbConnectionString;
            if (string.IsNullOrWhiteSpace(connection))
                return Json(new { ok = false, error = "No database connection is configured for this lab." });
        }
        else if (source is not null && source.StartsWith("snapshot:", StringComparison.OrdinalIgnoreCase)
                 && long.TryParse(source["snapshot:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            kind = RevenueAnalysisSourceKind.Snapshot;
            runId = id;
        }
        else
        {
            return Json(new { ok = false, error = "Choose a data source." });
        }

        var job = _service.Start(new RevenueAnalysisRequest
        {
            LabKey = labKey,
            LabDisplayName = _labConfig.DisplayNameFor(labKey),
            Source = kind,
            ConnectionString = connection,
            SnapshotRunId = runId,
            DosFrom = from,
            DosTo = to,
            Refresh = refresh,
            RequestedBy = CurrentUser,
        });
        return Json(new { ok = true, jobId = job.Id });
    }

    // GET /RevenueAnalysis/Status?id=...
    [HttpGet]
    public IActionResult Status(string? id)
    {
        var job = IsAdmin ? _service.GetJob(id ?? "") : null;
        if (job is null || !string.Equals(job.RequestedBy, CurrentUser, StringComparison.OrdinalIgnoreCase))
            return Json(new { state = "missing", message = "This build is no longer tracked. Generate again." });

        RevenueAnalysisMeta? meta = job.Token is { } token ? _service.GetMeta(token) : null;
        return Json(new
        {
            state = job.State.ToString().ToLowerInvariant(),
            message = job.Message,
            error = job.Error,
            token = job.Token,
            reused = job.Reused,
            meta = meta is null ? null : Describe(meta),
        });
    }

    /// <summary>The launcher's summary of one built dashboard.</summary>
    internal static object Describe(RevenueAnalysisMeta m) => new
    {
        token = m.Token,
        source = m.SourceLabel,
        claims = m.Claims,
        lines = m.Lines,
        dos = $"{(m.DosFrom ?? m.DataDosMin):MM/dd/yyyy} – {(m.DosTo ?? m.DataDosMax):MM/dd/yyyy}",
        sizeMb = Math.Round(m.UncompressedBytes / 1048576.0, 1),
        generated = m.GeneratedOnUtc.ToLocalTime().ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture),
        by = m.GeneratedBy,
        warnings = m.Warnings,
        unmatchedLines = m.UnmatchedLinesSkipped,
    };

    // GET /RevenueAnalysis/Page/{token}#payer - a custom dashboard, opened in its own window.
    [HttpGet("RevenueAnalysis/Page/{token}")]
    public IActionResult Page(string token)
    {
        var (meta, path, denied) = Resolve(token);
        if (denied is not null) return denied;
        return ServePage(path!);
    }

    // GET /RevenueAnalysis/Download/{token} - the same page as one .html file to send to the client.
    [HttpGet("RevenueAnalysis/Download/{token}")]
    public IActionResult Download(string token)
    {
        var (meta, path, denied) = Resolve(token);
        if (denied is not null) return denied;
        return File(new GZipStream(System.IO.File.OpenRead(path!), CompressionMode.Decompress),
            "text/html; charset=utf-8", meta!.DownloadFileName);
    }

    /// <summary>Who may delete a built dashboard: the person who built it, an admin, or a Lab Admin of its lab.</summary>
    internal static bool CanDelete(System.Security.Claims.ClaimsPrincipal user, RevenueAnalysisMeta meta) =>
        MenuAccessFilter.IsFullAdmin(user)
        || MenuAccessFilter.IsLabAdmin(user)
        || (user.Identity?.Name?.Trim() is { Length: > 0 } name
            && string.Equals(name, meta.GeneratedBy, StringComparison.OrdinalIgnoreCase));

    // POST /RevenueAnalysis/Delete
    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Delete(string? token)
    {
        if (!IsAdmin) return Json(new { ok = false, error = "Only admins can delete a custom dashboard." });
        var meta = _service.GetMeta(token ?? "");
        if (meta is null) return Json(new { ok = true });   // already expired or deleted
        if (!CanSeeLab(meta.LabKey) || !CanDelete(User, meta))
            return Json(new { ok = false, error = "Only the person who built this dashboard or an admin can delete it." });
        if (!_service.Delete(meta.Token))
            return Json(new { ok = false, error = "The dashboard is in use right now. Try again in a moment." });

        _logger.LogInformation("Revenue Analysis {Token} for {Lab} (built by {Builder}) deleted by {User}.",
            meta.Token, meta.LabKey, meta.GeneratedBy, CurrentUser);
        return Json(new { ok = true });
    }

    private (RevenueAnalysisMeta? Meta, string? Path, IActionResult? Denied) Resolve(string token)
    {
        if (!IsAdmin) return (null, null, Forbid());
        var meta = _service.GetMeta(token);
        var path = _service.GetFilePath(token);
        if (meta is null || path is null)
            return (null, null, NotFound("This dashboard has expired. Generate it again from Revenue Analysis."));
        if (!CanSeeLab(meta.LabKey))
            return (null, null, Forbid());
        return (meta, path, null);
    }

    // ======================================================================= shared

    /// <summary>Serves a stored page (gzip-compressed HTML) as is when the browser accepts gzip, else unpacked.</summary>
    private IActionResult ServePage(string path)
    {
        // The page is self-contained (inline script and styles, inline handlers, Google Fonts) and
        // talks to nothing, so it gets its own policy: everything inline, no network at all.
        Response.Headers["Content-Security-Policy"] =
            "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline' https://fonts.googleapis.com; " +
            "font-src https://fonts.gstatic.com data:; img-src data: blob:; connect-src 'none'; base-uri 'none'; " +
            "form-action 'none'; object-src 'none'; frame-ancestors 'self'";
        Response.Headers.CacheControl = "private, max-age=3600";
        Response.Headers.Vary = "Accept-Encoding";

        var acceptsGzip = Request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase);
        if (acceptsGzip)
        {
            Response.Headers.ContentEncoding = "gzip";
            return PhysicalFile(path, "text/html; charset=utf-8");
        }
        return File(new GZipStream(System.IO.File.OpenRead(path), CompressionMode.Decompress), "text/html; charset=utf-8");
    }

    private static DateOnly? ParseDate(string? value) =>
        DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}

public sealed record RevenueAnalysisSnapshotOption(long SnapshotRunId, string Label, long ClaimRows);

/// <summary>One weekly dashboard in the launcher's list.</summary>
/// <param name="Info">The build's details; null when its index entry is unreadable (the page still opens).</param>
public sealed record RevenueAnalysisWeeklyOption(long FileId, string WeekFolder, DateOnly SnapshotDate, DateTime BuiltOn,
    RevenueAnalysisWeeklyInfo? Info, long SnapshotRunId = 0)
{
    public string Label => $"Week {WeekFolder} (as of {SnapshotDate:MM/dd/yyyy})";
}

public sealed class RevenueAnalysisIndexViewModel
{
    public List<string> AvailableLabs { get; set; } = [];
    public string LabKey { get; set; } = "";
    public string LabDisplayName { get; set; } = "";
    public string? Error { get; set; }

    /// <summary>Full admin: sees the custom builder and its dashboards.</summary>
    public bool IsAdmin { get; set; }

    public List<RevenueAnalysisWeeklyOption> Weekly { get; set; } = [];
    public string? WeeklyError { get; set; }

    // ---- admin only
    /// <summary>The newest rebuild request of each listed week, by SnapshotRunId.</summary>
    public Dictionary<long, RevenueAnalysisRebuildRequest> Rebuilds { get; set; } = [];

    public bool LiveAvailable { get; set; }
    public string? LiveUnavailableReason { get; set; }
    public List<RevenueAnalysisSnapshotOption> Snapshots { get; set; } = [];
    public string? SnapshotError { get; set; }
    public DateOnly DefaultFrom { get; set; }
    public DateOnly DefaultTo { get; set; }
    public IReadOnlyList<RevenueAnalysisMeta> Recent { get; set; } = [];
    public HashSet<string> DeletableTokens { get; set; } = [];
}
