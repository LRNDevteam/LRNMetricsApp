using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using LabMetricsDashboard.Filters;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Services;
using LabMetricsDashboard.Services.CashForecast;
using LRN.CashForecast.Views;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace LabMetricsDashboard.Controllers;

/// <summary>
/// Cash Forecast &amp; Performance page, JSON API and downloads (design §8, plan Parts 9–12). Every endpoint works
/// on the lab's data standardised under its stored configuration, cached by <see cref="ICashForecastService"/>.
/// <para>Access: the user must be able to see the lab (their LabName claims; full admins every lab but unassigned
/// demo labs), the lab needs <c>EnableCashForecast</c> in its lab config and a configuration marked ready
/// (IsEnabled) on the mapping screen. Full admins can use a lab before either is on, to check it (the response
/// then says <c>preview: true</c>). Claim-level downloads also need a role in <c>CashForecast:ClaimExportRoles</c>
/// (full admins always may). The page itself is menu-managed.</para>
/// </summary>
public sealed class CashForecastController : Controller
{
    private const string SetupMissing = "The Cash Forecast configuration tables are not installed. Run Database/CashForecast/LRNMaster/01_CashForecast_LabConfig.sql on LRNMaster.";
    public const string ClaimExportRolesKey = "CashForecast:ClaimExportRoles";

    internal static readonly JsonSerializerOptions JsonOut = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly LabSettings _labSettings;
    private readonly LabConfigOptions _labConfig;
    private readonly ICashForecastService _service;
    private readonly ICashForecastWeeklyWorkbooks _weekly;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CashForecastController> _logger;
    private readonly ICashForecastAi _ai;

    public CashForecastController(LabSettings labSettings, LabConfigOptions labConfig, ICashForecastService service,
        ICashForecastWeeklyWorkbooks weekly, IConfiguration configuration, ILogger<CashForecastController> logger, ICashForecastAi ai)
    {
        _ai = ai;
        _labSettings = labSettings;
        _labConfig = labConfig;
        _service = service;
        _weekly = weekly;
        _configuration = configuration;
        _logger = logger;
    }

    private bool IsAdmin => MenuAccessFilter.IsFullAdmin(User);

    /// <summary>
    /// The page (design §8). The lab is the one picked in the lab menu at the top of every page (?lab=, else the shared
    /// lab cookie); the page has no lab picker of its own. When Cash Forecast is not switched on for that lab the page
    /// says so and lists the user's labs that have it. The data is loaded by <c>cash-forecast.js</c> from the JSON
    /// endpoints below.
    /// </summary>
    [HttpGet]
    public IActionResult Index(string? lab)
    {
        ViewData["Title"] = "Cash Forecast";
        ViewData["PageLabel"] = "Cash Forecast";
        var admin = IsAdmin;
        var labs = PageLabs(admin).Where(l => admin || _labSettings.Labs[l].EnableCashForecast).ToList();
        var visible = VisibleLabs(admin);
        string? selected = null, notEnabled = null;
        if (visible.Count > 0)
        {
            // The same list and order of choice as the lab menu at the top, so the page always shows that lab.
            // A ?lab= this user cannot see is ignored rather than written to the cookie.
            var requested = visible.FirstOrDefault(l => l.Equals(lab?.Trim(), StringComparison.OrdinalIgnoreCase));
            var resolved = LabSelectionHelper.Resolve(HttpContext, requested, visible);
            var global = visible.FirstOrDefault(l => l.Equals(resolved, StringComparison.OrdinalIgnoreCase)) ?? visible[0];
            ViewData["SelectedLab"] = global;
            selected = labs.FirstOrDefault(l => l.Equals(global, StringComparison.OrdinalIgnoreCase));
            if (selected is null) notEnabled = global;
        }
        return View(new CashForecastPageViewModel
        {
            Labs = labs, Lab = selected, IsAdmin = admin, NotEnabledLab = notEnabled,
            LabEnabled = selected is not null && _labSettings.Labs[selected].EnableCashForecast,
            CanExportClaims = CanExportClaims(),
            Parameters = CashForecastConfigController.ParamInfo(),
            AiEnabled = _ai.Enabled,
        });
    }

    /// <summary>
    /// AI key insights for one tab of the run shown (headline, 3 to 5 insights). The numbers are the engine's; the model
    /// only explains them (aggregates only, nothing claim-level, see <see cref="CashForecastAi"/>).
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> AiInsights([FromBody] CashForecastAiRequest request, CancellationToken ct) =>
        Handle(request, async (lab, asOf, ct2) =>
        {
            if (!_ai.Enabled) throw new CashForecastRequestException("The AI insights are not switched on. Please contact your administrator.");
            var tab = CashForecastAi.TabKey(request.Tab);
            if (tab == "claims" && !CanExportClaims()) throw new CashForecastRequestException("Your role cannot see the Claim detail tab.");
            var run = await _service.RunAsync(lab, asOf, request.Params, false, ct2);
            var view = ForecastQueries.Forecast(run.Lab.Prepared, run.Run);
            ForecastSheetsView? sheets = null;
            if (tab is "nyb" or "rates" or "nc" or "trend" or "how" or "forecast")
            {
                try { sheets = _service.Sheets(run); } catch (CashForecastRequestException) { if (tab is not ("rates" or "forecast")) throw; }
            }
            var backtests = new List<BacktestView>();
            if (tab == "forecast")
                foreach (var d in (request.BacktestAsOf ?? []).Take(2))
                {
                    try { backtests.Add(await _service.BacktestAsync(lab, ParseDate(d, "backtestAsOf"), run.Run.AsOf, request.Params, ct2)); }
                    catch (CashForecastRequestException) { /* a date before the data: written without it */ }
                }
            PerformanceView? perf = null;
            if (tab == "performance")
            {
                var q = PerformanceQueryFor(run.Lab.Prepared, request.Dim, request.By, null, 0, null, null, int.MaxValue);
                perf = ForecastQueries.Performance(_service.Performance(run, q.Dim, q.By), run.Run.Params, q);
            }
            return (run.Lab, (object)await _ai.InsightsAsync(tab, run, new CashForecastAiInput(view, sheets, backtests, perf), ct2));
        }, ct);

    /// <summary>The 13-week forecast: cards, weekly rows, last 13 weeks' actuals, payer groups, classes, patterns.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Run([FromBody] CashForecastRunRequest request, CancellationToken ct) =>
        Handle(request, async (lab, asOf, ct2) =>
        {
            // Re-reading a lab database is heavy: admins only; everyone else gets the 30-minute copy.
            var refresh = request.Refresh && IsAdmin;
            var run = await _service.RunAsync(lab, asOf, request.Params, refresh, ct2);
            return (run.Lab, (object)ForecastQueries.Forecast(run.Lab.Prepared, run.Run));
        }, ct);

    /// <summary>The model re-run as of a past date with only what was known then, against what was paid.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Backtest([FromBody] CashForecastBacktestRequest request, CancellationToken ct) =>
        Handle(request, async (lab, asOf, ct2) =>
        {
            var past = ParseDate(request.BacktestAsOf, "backtestAsOf");
            var ctx = await _service.GetLabAsync(lab, false, ct2);
            return (ctx, (object)await _service.BacktestAsync(lab, past, asOf, request.Params, ct2));
        }, ct);

    /// <summary>A performance view (dimension, optional breakdown) with the table's filters applied and the KPI cards.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Performance([FromBody] CashForecastPerformanceRequest request, CancellationToken ct) =>
        Handle(request, async (lab, asOf, ct2) =>
        {
            var run = await _service.RunAsync(lab, asOf, request.Params, false, ct2);
            var prepared = run.Lab.Prepared;
            var q = PerformanceQueryFor(prepared, request.Dim, request.By, request.Show, request.MinMatured, request.Search, request.Sort,
                Math.Clamp(request.Limit ?? 300, 1, 5000));
            var view = ForecastQueries.Performance(_service.Performance(run, q.Dim, q.By), run.Run.Params, q);
            return (run.Lab, (object)new { dimensions = prepared.Dimensions, view });
        }, ct);

    /// <summary>One value's detail: its row, monthly trend and up to three breakdowns.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Drill([FromBody] CashForecastDrillRequest request, CancellationToken ct) =>
        Handle(request, async (lab, asOf, ct2) =>
        {
            var run = await _service.RunAsync(lab, asOf, request.Params, false, ct2);
            var dim = request.Dim?.Trim() ?? "";
            if (!run.Lab.Prepared.Dimensions.Contains(dim)) throw new CashForecastRequestException($"'{dim}' is not a dimension of this lab's data.");
            if (request.Value is null) throw new CashForecastRequestException("Value is required.");
            var drill = ForecastQueries.Drill(run.Lab.Prepared, dim, request.Value, (d, b) => _service.Performance(run, d, b))
                ?? throw new CashForecastNotFoundException($"'{request.Value}' is not a {dim} in this view.");
            return (run.Lab, (object)drill);
        }, ct);

    /// <summary>
    /// The reporting team's other workbook sheets for the run shown: Assumptions, Not Yet Billed, Weekly Rates, Payment
    /// Chance, Monthly Trend and, for a lab with not-credentialed payers, their impact.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Sheets([FromBody] CashForecastRequest request, CancellationToken ct) =>
        Handle(request, async (lab, asOf, ct2) =>
        {
            var run = await _service.RunAsync(lab, asOf, request.Params, false, ct2);
            return (run.Lab, (object)_service.Sheets(run));
        }, ct);

    /// <summary>One page of the Claim Detail tab: claim-level, so the same right as the claim downloads.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ClaimRows([FromBody] CashForecastClaimRowsRequest request, CancellationToken ct)
    {
        if (!CanExportClaims()) return Refuse("Your role cannot see claim-level detail. Please contact your administrator.");
        var result = await Handle(request, async (lab, asOf, ct2) =>
        {
            var run = await _service.RunAsync(lab, asOf, request.Params, false, ct2);
            return (run.Lab, (object)ForecastSheets.ClaimDetail(run.Lab.Prepared, run.Run, request.Page, request.PageSize,
                request.Search, request.Class, request.Group, request.Sort));
        }, ct);
        Response.Headers.CacheControl = "no-store";
        return result;
    }

    // ------------------------------------------------------------------ downloads (Part 12)

    /// <summary>
    /// The workbook: Summary, Weekly, By insurer group, Open claims, Insurers that do not pay, Payment patterns, Back-test,
    /// the Performance tab's current view and, for users allowed claim-level data, Claim detail.
    /// </summary>
    [HttpGet]
    public Task<IActionResult> ExportExcel([FromQuery] CashForecastExportQuery query, CancellationToken ct) =>
        Export(query, async (lab, asOf, overrides, ct2) =>
        {
            var pastAsOf = ParseDate(query.BacktestAsOf, "backtestAsOf");
            var claims = CanExportClaims();
            var built = await CashForecastWorkbookBuilder.BuildAsync(_service, lab, _labSettings.Labs[lab].EnableCashForecast,
                asOf, overrides, pastAsOf,
                prepared => PerformanceQueryFor(prepared, query.Dim, query.By, query.Show, query.MinMatured, query.Search, query.Sort,
                    CashForecastExport.PerformanceSheetRows),
                claims, refresh: false, ct2, backtestAsOf2: ParseDate(query.BacktestAsOf2, "backtestAsOf2"));
            if (claims) LogClaimExport(lab, "workbook", built.Run.Run.Detail.Count);
            return File(built.Bytes, CashForecastExport.XlsxContentType,
                CashForecastExport.FileName(lab, "cash_forecast", built.Run.Run.AsOf, "xlsx"));
        }, claimLevel: false, ct);

    /// <summary>Reference weekly CSV (cash_forecast_weekly_{asOf}.csv).</summary>
    [HttpGet]
    public Task<IActionResult> WeeklyCsv([FromQuery] CashForecastExportQuery query, CancellationToken ct) =>
        Export(query, async (lab, asOf, overrides, ct2) =>
        {
            var run = await _service.RunAsync(lab, asOf, overrides, false, ct2);
            return File(CashForecastExport.WeeklyCsv(run.Run), CashForecastExport.CsvContentType,
                CashForecastExport.FileName(lab, "cash_forecast_weekly", run.Run.AsOf, "csv"));
        }, claimLevel: false, ct);

    /// <summary>Reference claim-detail CSV (cash_forecast_claims_{asOf}.csv): one row per open billed claim. Role-gated.</summary>
    [HttpGet]
    public Task<IActionResult> ClaimDetailCsv([FromQuery] CashForecastExportQuery query, CancellationToken ct) =>
        Export(query, async (lab, asOf, overrides, ct2) =>
        {
            var run = await _service.RunAsync(lab, asOf, overrides, false, ct2);
            LogClaimExport(lab, "claim CSV", run.Run.Detail.Count);
            return File(CashForecastExport.ClaimDetailCsv(run.Run), CashForecastExport.CsvContentType,
                CashForecastExport.FileName(lab, "cash_forecast_claims", run.Run.AsOf, "csv"));
        }, claimLevel: true, ct);

    /// <summary>Reference performance CSV: every row of the current view that passes its filters.</summary>
    [HttpGet]
    public Task<IActionResult> PerformanceCsv([FromQuery] CashForecastExportQuery query, CancellationToken ct) =>
        Export(query, async (lab, asOf, overrides, ct2) =>
        {
            var run = await _service.RunAsync(lab, asOf, overrides, false, ct2);
            var q = PerformanceQueryFor(run.Lab.Prepared, query.Dim, query.By, query.Show, query.MinMatured, query.Search, query.Sort, int.MaxValue);
            var view = ForecastQueries.Performance(_service.Performance(run, q.Dim, q.By), run.Run.Params, q);
            return File(CashForecastExport.PerformanceCsv(view), CashForecastExport.CsvContentType,
                CashForecastExport.FileName(lab, "performance_" + q.Dim + (q.By is null ? "" : "_by_" + q.By), run.Run.AsOf, "csv"));
        }, claimLevel: false, ct);

    // ------------------------------------------------------------------ weekly workbooks (Part 13)

    /// <summary>Weeks listed in the Download menu.</summary>
    public const int WeeklyWorkbooksListed = 8;

    /// <summary>
    /// The workbooks LRN.SnapshotGenerator stored for this lab's last weeks (no claim detail in them), newest first.
    /// Same lab access as the page; an index that is not installed or unreachable lists nothing.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> WeeklyWorkbooks(string? lab, CancellationToken ct)
    {
        if (Admit(lab, IsAdmin, out var key, out _) is { } refused) return refused;
        IReadOnlyList<CashForecastWeeklyRow> rows;
        try { rows = await _weekly.ListAsync(key, _labConfig.DisplayNameFor(key), WeeklyWorkbooksListed, ct); }
        catch (SqlException ex)
        {
            _logger.LogWarning(ex, "Cash forecast weekly workbooks could not be listed for {Lab}.", key);
            return new JsonResult(new { lab = key, workbooks = Array.Empty<object>(), error = "The stored weekly workbooks could not be listed." }, JsonOut);
        }
        Response.Headers.CacheControl = "no-store";
        return new JsonResult(new
        {
            lab = key,
            workbooks = rows.Select(r => new
            {
                id = r.SnapshotFileId, weekFolder = r.WeekFolder, runId = r.RunId, snapshotDate = DateOnly.FromDateTime(r.SnapshotDate),
                builtOn = r.BuiltOn, asOf = r.Info?.AsOf, expectedTotal = r.Info?.ExpectedTotal, horizonWeeks = r.Info?.HorizonWeeks,
                configVersion = r.Info?.ConfigVersion, sizeBytes = r.SizeBytes,
            }),
        }, JsonOut);
    }

    /// <summary>One stored weekly workbook, as it was built that week.</summary>
    [HttpGet]
    public async Task<IActionResult> WeeklyWorkbook(string? lab, long id, CancellationToken ct)
    {
        if (Admit(lab, IsAdmin, out var key, out _) is { } refused) return refused;
        try
        {
            var found = await _weekly.ReadAsync(key, _labConfig.DisplayNameFor(key), id, ct);
            if (found is not { } f) return NotFound(new { error = "That weekly workbook is not stored any more." });
            Response.Headers.CacheControl = "no-store";
            var asOf = f.Row.Info?.AsOf ?? DateOnly.FromDateTime(f.Row.SnapshotDate);
            return File(f.Bytes, CashForecastExport.XlsxContentType, CashForecastWeeklyInfo.DownloadFileName(key, asOf));
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException or Azure.RequestFailedException)
        {
            _logger.LogError(ex, "Cash forecast weekly workbook {Id} could not be read for {Lab}.", id, key);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "The stored workbook could not be read. Try again, or contact your administrator." });
        }
    }

    // ------------------------------------------------------------------ helpers

    private sealed class CashForecastNotFoundException(string message) : Exception(message);

    /// <summary>The reference panel opens on clinic when the data has clinics (shared with the weekly workbook).</summary>
    private static PerformanceQuery PerformanceQueryFor(PreparedLab prepared, string? dim, string? by, string? show, int minMatured,
        string? search, string? sort, int limit) =>
        CashForecastWorkbookBuilder.PerformanceQueryFor(prepared, dim, by, show, minMatured, search, sort, limit);

    /// <summary>
    /// Labs this user may open here: the labs they can see anywhere in the app (their LabName claims; full admins
    /// every lab but demo labs they are not assigned) that have a database. Not yet filtered on EnableCashForecast.
    /// </summary>
    private List<string> PageLabs(bool admin) =>
        VisibleLabs(admin)
            .Where(k => _labSettings.Labs.TryGetValue(k, out var c) && !string.IsNullOrWhiteSpace(c.DbConnectionString))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The labs of the lab menu at the top (_Layout): the same list, in the same order.</summary>
    private List<string> VisibleLabs(bool admin)
    {
        var claimed = User.Claims.Where(c => c.Type == "LabName").Select(c => c.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return _labConfig.VisibleLabs(_labSettings.Labs.Keys.OrderBy(x => x).ToList(), claimed, admin).ToList();
    }

    /// <summary>Full admins, and anyone holding a role in <c>CashForecast:ClaimExportRoles</c> (spacing and case ignored).</summary>
    private bool CanExportClaims()
    {
        if (IsAdmin) return true;
        var roles = _configuration.GetSection(ClaimExportRolesKey).Get<string[]>() ?? [];
        return roles.Length > 0 && ViewOnlyRoleFilter.HoldsViewOnlyRole(
            User.Claims.Where(c => c.Type == ClaimTypes.Role).Select(c => (string?)c.Value), roles);
    }

    private void LogClaimExport(string lab, string kind, int claims) =>
        _logger.LogInformation("Cash forecast claim-level {Kind} downloaded for {Lab} ({Claims} claims) by {User}.",
            kind, lab, claims, User.Identity?.Name ?? "(unknown)");

    private static DateOnly? ParseDate(string? s, string name)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        throw new CashForecastRequestException($"{name} must be a date (yyyy-MM-dd).");
    }

    /// <summary>
    /// Lab access shared by every endpoint: a lab this user can see, with a database, and the page switched on
    /// (full admins: or not). Returns the refusal, or null with the lab's canonical name.
    /// </summary>
    private IActionResult? Admit(string? requested, bool admin, out string lab, out bool labEnabled)
    {
        lab = "";
        labEnabled = false;
        var match = string.IsNullOrWhiteSpace(requested) ? null
            : PageLabs(admin).FirstOrDefault(k => k.Equals(requested.Trim(), StringComparison.OrdinalIgnoreCase));
        if (match is null) return BadRequest(new { error = "Unknown lab, or you do not have access to it." });
        lab = match;
        labEnabled = _labSettings.Labs[match].EnableCashForecast;
        if (!labEnabled && !admin) return Refuse($"Cash Forecast is not enabled for {lab}. Please contact your administrator.");
        return null;
    }

    private async Task<IActionResult> Handle(CashForecastRequest? request,
        Func<string, DateOnly?, CancellationToken, Task<(CashForecastLabContext Lab, object Body)>> work, CancellationToken ct)
    {
        if (request is null) return BadRequest(new { error = "A JSON body is required." });
        var admin = IsAdmin;
        if (Admit(request.Lab, admin, out var lab, out var labEnabled) is { } refused) return refused;

        try
        {
            var (ctx, body) = await work(lab, ParseDate(request.AsOf, "asOf"), ct);
            if (!ctx.MappingReady && !admin) return NotReady(lab);
            return new JsonResult(new
            {
                lab,
                configVersion = ctx.ConfigVersion,
                mappingReady = ctx.MappingReady,
                labEnabled,
                preview = !(labEnabled && ctx.MappingReady),
                dataReadAtUtc = ctx.DataReadAtUtc,
                result = body,
            }, JsonOut);
        }
        catch (Exception ex) when (MapError(ex, lab) is { } mapped) { return mapped; }
    }

    /// <summary>
    /// The downloads: same access as the JSON endpoints, checked before any work (the mapping must be ready unless
    /// the user is a full admin); <paramref name="claimLevel"/> also needs <see cref="CanExportClaims"/>.
    /// Errors come back as JSON with a status, which the page shows.
    /// </summary>
    private async Task<IActionResult> Export(CashForecastExportQuery? query,
        Func<string, DateOnly?, IReadOnlyDictionary<string, JsonElement>?, CancellationToken, Task<IActionResult>> work,
        bool claimLevel, CancellationToken ct)
    {
        CashForecastRequest request;
        try { request = (query ?? new CashForecastExportQuery()).ToRequest(); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }

        var admin = IsAdmin;
        if (Admit(request.Lab, admin, out var lab, out _) is { } refused) return refused;
        if (claimLevel && !CanExportClaims()) return Refuse("Your role cannot download claim-level detail. Please contact your administrator.");

        try
        {
            var asOf = ParseDate(request.AsOf, "asOf");
            var ctx = await _service.GetLabAsync(lab, false, ct);
            if (!ctx.MappingReady && !admin) return NotReady(lab);
            var result = await work(lab, asOf, request.Params, ct);
            Response.Headers.CacheControl = "no-store";
            return result;
        }
        catch (Exception ex) when (MapError(ex, lab) is { } mapped) { return mapped; }
    }

    /// <summary>The error responses of every endpoint; null leaves the exception unhandled.</summary>
    private IActionResult? MapError(Exception ex, string lab)
    {
        switch (ex)
        {
            case CashForecastRequestException: return BadRequest(new { error = ex.Message });
            case CashForecastNotFoundException: return NotFound(new { error = ex.Message });
            case CashForecastNotConfiguredException: return NotFound(new { error = ex.Message });
            case LRN.Foundry.Shared.FoundryException fe:
                // The message names the failure only, never the prompt or the answer.
                _logger.LogWarning("Cash forecast AI summary failed for {Lab}: {Failure} {Message}", lab, fe.Failure, fe.Message);
                return StatusCode(fe.Failure == LRN.Foundry.Shared.FoundryFailure.Configuration ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status502BadGateway,
                    new { error = fe.Failure == LRN.Foundry.Shared.FoundryFailure.Configuration
                        ? "The AI service is not set up on this server (Foundry key or endpoint). Please contact your administrator."
                        : "The AI service did not give a summary this time. Try again in a minute." });
            case SqlException { Number: 208 }:
                _logger.LogWarning(ex, "Cash forecast tables missing.");
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = SetupMissing });
            case SqlException or InvalidOperationException:
                _logger.LogError(ex, "Cash forecast read failed for {Lab}.", lab);
                return StatusCode(StatusCodes.Status502BadGateway, new { error = "The lab's data could not be read. Try again, or contact your administrator." });
            default: return null;
        }
    }

    private ObjectResult NotReady(string lab) => Refuse($"Cash Forecast for {lab} is still being set up. Please contact your administrator.");

    private ObjectResult Refuse(string message) => StatusCode(StatusCodes.Status403Forbidden, new { error = message });
}
