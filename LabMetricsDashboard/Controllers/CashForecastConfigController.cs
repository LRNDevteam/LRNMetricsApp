using System.Text.Json;
using System.Text.Json.Serialization;
using LabMetricsDashboard.Filters;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Services;
using LabMetricsDashboard.Services.CashForecast;
using LRN.CashForecast;
using LRN.CashForecast.Source;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace LabMetricsDashboard.Controllers;

/// <summary>
/// Master Values &gt; Cash Forecast Mapping (design Â§6, plan Part 8). Per lab: every raw claim status,
/// AR Workbench queue, payer type, denial code and panel found in the lab's data with its mapping
/// (unmapped highlighted), parameter overrides, and a forecast run on the lab's data with the mapping
/// as edited, so onboarding can bring every unmapped count to 0 before the forecast page is switched on.
/// Full admins only: the mapping decides what the forecast counts.
/// </summary>
[Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
public sealed class CashForecastConfigController : Controller
{
    private const string SetupMissing = "The Cash Forecast configuration tables are not installed. Run Database/CashForecast/LRNMaster/01_CashForecast_LabConfig.sql on LRNMaster.";

    private static readonly JsonSerializerOptions JsonOut = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly LabSettings _labSettings;
    private readonly ICashForecastConfigRepository _configs;
    private readonly ICashForecastSourceCache _source;
    private readonly IDenialCategoryMasterRepository _denialMasters;
    private readonly ILogger<CashForecastConfigController> _logger;
    private readonly ICashForecastPayerGroupSource _payerGroups;

    public CashForecastConfigController(LabSettings labSettings, ICashForecastConfigRepository configs, ICashForecastSourceCache source,
        IDenialCategoryMasterRepository denialMasters, ILogger<CashForecastConfigController> logger, ICashForecastPayerGroupSource payerGroups)
    {
        _labSettings = labSettings;
        _configs = configs;
        _source = source;
        _denialMasters = denialMasters;
        _logger = logger;
        _payerGroups = payerGroups;
    }

    private IReadOnlyList<string> Labs() => _labSettings.Labs
        .Where(kv => !string.IsNullOrWhiteSpace(kv.Value.DbConnectionString))
        .Select(kv => kv.Key).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    private string? ResolveLab(string? lab) =>
        string.IsNullOrWhiteSpace(lab) ? null : Labs().FirstOrDefault(l => l.Equals(lab.Trim(), StringComparison.OrdinalIgnoreCase));

    [HttpGet]
    public async Task<IActionResult> Index(string? lab, CancellationToken ct)
    {
        ViewData["Title"] = "Cash Forecast Mapping";
        ViewData["PageLabel"] = "Cash Forecast Mapping";
        var labs = Labs();
        var selected = ResolveLab(lab) ?? labs.FirstOrDefault();
        var parameters = ParamInfo();
        if (selected is null) return View(new CashForecastConfigViewModel { Labs = labs, Parameters = parameters });

        try
        {
            var stored = await _configs.GetAsync(selected, ct);
            var history = await _configs.GetHistoryAsync(selected, 25, ct);
            var config = stored?.Config ?? new LabForecastConfig { Client = selected };
            return View(new CashForecastConfigViewModel
            {
                Labs = labs, Lab = selected, Stored = stored, ConfigJson = config.ToJson(), History = history,
                Parameters = parameters, LabFlagEnabled = _labSettings.Labs[selected].EnableCashForecast,
                NewPayers = await CashForecastAdminController.NewPayersAsync(_payerGroups, _logger, ct),
            });
        }
        catch (SqlException ex) when (ex.Number == 208)
        {
            _logger.LogWarning(ex, "dbo.CashForecastLabConfig is missing.");
            return View(new CashForecastConfigViewModel { Labs = labs, Lab = selected, Parameters = parameters, SetupError = SetupMissing });
        }
    }

    /// <summary>
    /// The review of the lab's data under the configuration being edited (nothing is saved): rows per map,
    /// the engine's issue counts, the source checks, a forecast run, and suggestions for unmapped values.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Review([FromBody] CashForecastReviewRequest request, CancellationToken ct)
    {
        var lab = ResolveLab(request.Lab);
        if (lab is null) return BadRequest(new { error = "Unknown lab, or the lab has no database connection." });
        if (!TryParse(request.Config, out var config, out var parseError)) return BadRequest(new { error = parseError });

        CashForecastSourceData data;
        try
        {
            data = await _source.GetAsync(lab, request.Refresh, ct);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            _logger.LogError(ex, "Cash forecast source read failed for {Lab}.", lab);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = $"The lab's data could not be read: {ex.Message}" });
        }

        LRN.CashForecast.Source.PayerGroupMap? groups;
        try { groups = await CashForecastService.PayerGroupsForAsync(config, _payerGroups, ct); }
        catch (CashForecastRequestException ex) { return BadRequest(new { error = ex.Message }); }
        catch (SqlException ex)
        {
            _logger.LogError(ex, "Payer groups could not be read for the {Lab} review.", lab);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "The payer groups could not be read from LRNMaster." });
        }
        var review = MappingReview.Build(data.Map(config, groups), config);
        IReadOnlyList<string> nonCollectible;
        try { nonCollectible = (await _denialMasters.GetNonCollectibleAsync(ct)).Select(r => r.DenialCode).ToList(); }
        catch (SqlException ex)
        {
            _logger.LogWarning(ex, "Non-Collectible denial master could not be read; denial suggestions use PR-1/2/3 only.");
            nonCollectible = [];
        }

        return new JsonResult(new
        {
            source = new { readAtUtc = data.ReadAtUtc, readMs = data.ReadMilliseconds, claims = data.Claims.Count, lines = data.Lines.Count, feeScheduleRates = data.FeeSchedule.Count },
            review,
            unmappedTotal = review.UnmappedTotal,
            suggestions = MappingSuggestions.For(review, nonCollectible),
        }, JsonOut);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Save([FromBody] CashForecastSaveRequest request, CancellationToken ct)
    {
        // Any configured lab can hold a mapping; only reading its data needs a connection.
        var lab = _labSettings.Labs.Keys.FirstOrDefault(k => k.Equals(request.Lab?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (lab is null) return BadRequest(new { error = "Unknown lab." });
        if (!TryParse(request.Config, out var config, out var parseError)) return BadRequest(new { error = parseError });

        try
        {
            var version = await _configs.SaveAsync(lab, config, request.IsEnabled, request.ExpectedVersion, User.Identity?.Name, ct);
            _logger.LogInformation("Cash forecast config for {Lab} saved by {User}: version {Version}, enabled {Enabled}.",
                lab, User.Identity?.Name, version, request.IsEnabled);
            return new JsonResult(new { ok = true, version }, JsonOut);
        }
        catch (CashForecastConfigInvalidException ex)
        {
            return BadRequest(new { error = "The configuration is not valid.", errors = ex.Errors });
        }
        catch (CashForecastConfigConflictException ex)
        {
            return Conflict(new { error = ex.Message + " Reload the page to see the current version; your edits are not saved.", actualVersion = ex.ActualVersion });
        }
        catch (SqlException ex)
        {
            _logger.LogError(ex, "Cash forecast config save failed for {Lab}.", lab);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Number == 208 ? SetupMissing : "The configuration could not be saved. Nothing was changed." });
        }
    }

    /// <summary>A saved version's JSON, to load it back into the editor (undo).</summary>
    [HttpGet]
    public async Task<IActionResult> Version(string lab, int version, CancellationToken ct)
    {
        var resolved = _labSettings.Labs.Keys.FirstOrDefault(k => k.Equals(lab?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (resolved is null) return BadRequest(new { error = "Unknown lab." });
        var row = (await _configs.GetHistoryAsync(resolved, 1000, ct)).FirstOrDefault(h => h.Version == version);
        if (row is null) return NotFound(new { error = $"Version {version} not found." });
        return new JsonResult(new { version = row.Version, isEnabled = row.IsEnabled, config = JsonDocument.Parse(row.ConfigJson).RootElement }, JsonOut);
    }

    /// <summary>The stored configuration as a JSON file (the reference engine's client_config format plus the LRN keys).</summary>
    [HttpGet]
    public async Task<IActionResult> Download(string lab, CancellationToken ct)
    {
        var resolved = _labSettings.Labs.Keys.FirstOrDefault(k => k.Equals(lab?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (resolved is null) return BadRequest();
        var stored = await _configs.GetAsync(resolved, ct);
        if (stored is null) return NotFound();
        return File(System.Text.Encoding.UTF8.GetBytes(stored.Config.ToJson()), "application/json",
            $"CashForecast_{resolved}_v{stored.Version}.json");
    }

    // ------------------------------------------------------------------ helpers

    private static bool TryParse(JsonElement element, out LabForecastConfig config, out string? error)
    {
        config = new LabForecastConfig();
        error = null;
        if (element.ValueKind != JsonValueKind.Object) { error = "The configuration must be a JSON object."; return false; }
        try
        {
            config = LabForecastConfig.Parse(element.GetRawText());
            return true;
        }
        catch (JsonException ex)
        {
            error = "The configuration is not valid JSON for this schema: " + ex.Message;
            return false;
        }
    }

    internal static IReadOnlyList<CashForecastParamInfo> ParamInfo()
    {
        var defaults = new ForecastParams().ToDictionary();
        return ForecastParams.Names.Select(n => new CashForecastParamInfo(n, defaults[n], ForecastParams.Descriptions[n],
            n == "history_start" ? "date" : ForecastParams.ChoiceNames.ContainsKey(n) ? "choice" : ForecastParams.IntegerNames.Contains(n) ? "int" : "number",
            ForecastParams.ChoiceNames.GetValueOrDefault(n))).ToList();
    }
}
