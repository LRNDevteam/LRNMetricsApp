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
/// CPT, Clinic &amp; Provider, Claim Status, Denial, Source Data) with its AI Key Insights.
/// <para>Every dashboard is a weekly one: LRN.SnapshotGenerator builds it, AI Key Insights included, when a lab's
/// weekly master data is loaded, and stores it in the snapshot container. Nobody builds or rebuilds one from this
/// page. <b>Index</b> lists the lab's weeks; <b>Weekly</b> opens one (each page in its own window, deep-linked by
/// #hash) and <b>WeeklyDownload</b> saves it as one self-contained HTML file for the client.</para>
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
    private readonly RevenueAnalysisWeeklyPages _weekly;
    private readonly ILogger<RevenueAnalysisController> _logger;

    public RevenueAnalysisController(
        LabSettings labSettings,
        LabConfigOptions labConfig,
        RevenueAnalysisWeeklyPages weekly,
        ILogger<RevenueAnalysisController> logger)
    {
        _labSettings = labSettings;
        _labConfig = labConfig;
        _weekly = weekly;
        _logger = logger;
    }

    /// <summary>Full admins (Admin, Super Admin, LRN Admin): see every lab and the AI notes of each week.</summary>
    private bool IsAdmin => MenuAccessFilter.IsFullAdmin(User);

    private List<string> VisibleLabs()
    {
        var claimed = User.Claims.Where(c => c.Type == "LabName").Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _labConfig.VisibleLabs(_labSettings.Labs.Keys.ToList(), claimed, IsAdmin)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The visible lab a snapshot run's lab name belongs to, or null when the user cannot see it.</summary>
    private string? VisibleLabFor(string? snapshotLabName) =>
        VisibleLabs().FirstOrDefault(k => RevenueAnalysisWeeklyPages.LabMatches(snapshotLabName, k, _labConfig.DisplayNameFor(k)));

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
            // The lab chosen in the lab picker at the top of the site (or ?lab=).
            var weeks = await _weekly.ListForLabAsync(labKey, vm.LabDisplayName, WeeklyListWeeks, ct);
            if (weeks is null)
                vm.WeeklyError = "Weekly dashboards are not set up on this server yet (no snapshot index).";
            else
                vm.Weekly = weeks.Select(w => new RevenueAnalysisWeeklyOption(w.SnapshotFileId, w.WeekFolder,
                    DateOnly.FromDateTime(w.SnapshotDate), w.BuiltOn, w.Info)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Weekly Revenue Analysis dashboards unavailable for {Lab}.", labKey);
            vm.WeeklyError = "Weekly dashboards could not be listed right now.";
        }

        return View(vm);
    }

    // GET /RevenueAnalysis/Weekly/{id}#payer - a weekly dashboard (id = its snapshot index file id), in its own window.
    [HttpGet("RevenueAnalysis/Weekly/{id:long}")]
    public async Task<IActionResult> Weekly(long id, CancellationToken ct)
    {
        var (_, path, denied) = await ResolveWeeklyAsync(id, ct);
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
}

/// <summary>One weekly dashboard in the launcher's list.</summary>
/// <param name="Info">The build's details; null when its index entry is unreadable (the page still opens).</param>
public sealed record RevenueAnalysisWeeklyOption(long FileId, string WeekFolder, DateOnly SnapshotDate, DateTime BuiltOn,
    RevenueAnalysisWeeklyInfo? Info)
{
    public string Label => $"Week {WeekFolder} (as of {SnapshotDate:MM/dd/yyyy})";
}

public sealed class RevenueAnalysisIndexViewModel
{
    public List<string> AvailableLabs { get; set; } = [];
    public string LabKey { get; set; } = "";
    public string LabDisplayName { get; set; } = "";
    public string? Error { get; set; }

    /// <summary>Full admin: sees why a week's AI Key Insights are partial or standard (the badge's tooltip).</summary>
    public bool IsAdmin { get; set; }

    public List<RevenueAnalysisWeeklyOption> Weekly { get; set; } = [];
    public string? WeeklyError { get; set; }
}
