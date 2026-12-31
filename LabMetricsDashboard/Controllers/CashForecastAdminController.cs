using System.Text.Json;
using System.Text.Json.Serialization;
using LabMetricsDashboard.Filters;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Services;
using LabMetricsDashboard.Services.CashForecast;
using LRN.CashForecast;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace LabMetricsDashboard.Controllers;

/// <summary>
/// Admin &gt; Forecasting Summary (brief "Update Expected Payment Calculation" of 2026-12-24, section 6). Two tabs:
/// <list type="bullet">
/// <item>Calculation settings, per lab: the expected-amount method, the lookback (date, weeks or months), the
/// minimum payments and what counts as written off. Saved as a new version of the lab's config
/// (LRNMaster.dbo.CashForecastLabConfig), which the forecast page, the mapping screen and the weekly workbook read.</item>
/// <item>Payer grouping, shared by all labs (LRNMaster.dbo.CashForecastPayerGroup*): the groups and their payers,
/// a search that also finds payers through a group's rules, moving several payers at once, confirming the
/// automatic grouping, new groups, and grouping the new payers found in a lab's data.</item>
/// </list>
/// Full admins only (Admin, Super Admin, LRN Admin), whatever the role menu mapping says.
/// </summary>
[Authorize(Policy = MenuAccessFilter.FullAdminPolicy)]
public sealed class CashForecastAdminController : Controller
{
    private const string ConfigMissing = "The Cash Forecast configuration tables are not installed. Run Database/CashForecast/LRNMaster/01_CashForecast_LabConfig.sql on LRNMaster.";
    private const string GroupsMissing = "The payer groups are not installed. Run Database/CashForecast/LRNMaster/02_CashForecast_PayerGroups.sql on LRNMaster.";

    private static readonly JsonSerializerOptions JsonOut = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly LabSettings _labSettings;
    private readonly ICashForecastConfigRepository _configs;
    private readonly ICashForecastSourceCache _source;
    private readonly ICashForecastPayerGroupRepository _groups;
    private readonly ICashForecastPayerGroupSource _groupSource;
    private readonly ILogger<CashForecastAdminController> _logger;

    public CashForecastAdminController(LabSettings labSettings, ICashForecastConfigRepository configs, ICashForecastSourceCache source,
        ICashForecastPayerGroupRepository groups, ICashForecastPayerGroupSource groupSource, ILogger<CashForecastAdminController> logger)
    {
        _labSettings = labSettings;
        _configs = configs;
        _source = source;
        _groups = groups;
        _groupSource = groupSource;
        _logger = logger;
    }

    private IReadOnlyList<string> Labs() => _labSettings.Labs
        .Where(kv => !string.IsNullOrWhiteSpace(kv.Value.DbConnectionString))
        .Select(kv => kv.Key).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

    private string? ResolveLab(string? lab) =>
        string.IsNullOrWhiteSpace(lab) ? null : Labs().FirstOrDefault(l => l.Equals(lab.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <param name="tab">settings (default) or grouping.</param>
    /// <param name="show">On the grouping tab: new = the automatically grouped payers waiting for a check.</param>
    [HttpGet]
    public async Task<IActionResult> Index(string? lab, string? tab, string? show, CancellationToken ct)
    {
        ViewData["Title"] = "Forecasting Summary";
        ViewData["PageLabel"] = "Forecasting Summary";
        var labs = Labs();
        var selected = ResolveLab(lab) ?? labs.FirstOrDefault();

        CashForecastConfigRecord? stored = null;
        string? configError = null;
        if (selected is not null)
        {
            try { stored = await _configs.GetAsync(selected, ct); }
            catch (SqlException ex) when (ex.Number == 208)
            {
                _logger.LogWarning(ex, "dbo.CashForecastLabConfig is missing.");
                configError = ConfigMissing;
            }
        }

        PayerGroupSnapshot? snapshot = null;
        string? groupError = null;
        try { snapshot = await _groupSource.GetAsync(ct); }
        catch (SqlException ex) when (ex.Number == 208)
        {
            _logger.LogWarning(ex, "The Cash Forecast payer-group tables are missing.");
            groupError = GroupsMissing;
        }

        return View(new CashForecastAdminViewModel
        {
            Labs = labs,
            Lab = selected,
            Stored = stored,
            Settings = stored is null ? null : CashForecastSettings.From(stored.Config),
            Tab = string.Equals(tab, "grouping", StringComparison.OrdinalIgnoreCase) ? "grouping" : "settings",
            ShowNew = string.Equals(show, "new", StringComparison.OrdinalIgnoreCase),
            ConfigError = configError,
            GroupError = groupError,
            Groups = snapshot?.Groups ?? [],
            NewPayers = snapshot?.NewPayers ?? 0,
            GroupedPayers = snapshot?.Members.Count ?? 0,
        });
    }

    // ------------------------------------------------------------------ tab 1: calculation settings

    /// <summary>Saves the tab's settings as a new version of the lab's config; every other key and Mapping ready are kept.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SaveSettings([FromBody] CashForecastSettingsRequest request, CancellationToken ct)
    {
        var lab = _labSettings.Labs.Keys.FirstOrDefault(k => k.Equals(request.Lab?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (lab is null) return BadRequest(new { error = "Unknown lab." });

        try
        {
            var stored = await _configs.GetAsync(lab, ct);
            if (stored is null)
                return BadRequest(new { error = $"{lab} has no Cash Forecast configuration yet. Set it up under Master Values > Cash Forecast Mapping first." });
            if (stored.Version != request.ExpectedVersion)
                return Conflict(new { error = $"The configuration for {lab} was changed by someone else (now version {stored.Version}, you edited version {request.ExpectedVersion}). Reload the page; your changes are not saved.", actualVersion = stored.Version });

            var config = CashForecastSettings.Apply(stored.Config, request);
            var version = await _configs.SaveAsync(lab, config, stored.IsEnabled, stored.Version, User.Identity?.Name, ct);
            _logger.LogInformation("Forecasting Summary settings for {Lab} saved by {User}: config version {Version}.", lab, User.Identity?.Name, version);
            return new JsonResult(new { ok = true, version, settings = CashForecastSettings.From(config) }, JsonOut);
        }
        catch (CashForecastConfigInvalidException ex)
        {
            return BadRequest(new { error = "The settings are not valid.", errors = ex.Errors });
        }
        catch (CashForecastConfigConflictException ex)
        {
            return Conflict(new { error = ex.Message + " Reload the page; your changes are not saved.", actualVersion = ex.ActualVersion });
        }
        catch (SqlException ex)
        {
            _logger.LogError(ex, "Forecasting Summary settings save failed for {Lab}.", lab);
            return StatusCode(StatusCodes.Status500InternalServerError, new { error = ex.Number == 208 ? ConfigMissing : "The settings could not be saved. Nothing was changed." });
        }
    }

    /// <summary>The Status / Claim status / line Status values in the lab's data (read-only; the rows are cached for 30 minutes).</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> StatusValues([FromBody] CashForecastAdminLabRequest request, CancellationToken ct)
    {
        var lab = ResolveLab(request.Lab);
        if (lab is null) return BadRequest(new { error = "Unknown lab, or the lab has no database connection." });
        CashForecastSourceData data;
        try { data = await _source.GetAsync(lab, request.Refresh, ct); }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            _logger.LogError(ex, "Cash forecast source read failed for {Lab}.", lab);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = $"The lab's data could not be read: {ex.Message}" });
        }
        return new JsonResult(new { readAtUtc = data.ReadAtUtc, claims = data.Claims.Count, values = CashForecastSettings.StatusValues(data) }, JsonOut);
    }

    // ------------------------------------------------------------------ tab 2: payer grouping

    /// <summary>The payers of one group, the new payers (<paramref name="show"/> = new) or those not confirmed (unconfirmed).</summary>
    [HttpGet]
    public async Task<IActionResult> Members(int? groupId, string? show, CancellationToken ct)
    {
        var snapshot = await SnapshotOrNullAsync(ct);
        if (snapshot is null) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = GroupsMissing });
        IEnumerable<PayerGroupMemberRow> rows = snapshot.Members;
        if (string.Equals(show, "new", StringComparison.OrdinalIgnoreCase)) rows = rows.Where(m => m.IsNew);
        else if (string.Equals(show, "unconfirmed", StringComparison.OrdinalIgnoreCase)) rows = rows.Where(m => !m.IsConfirmed);
        if (groupId is { } g) rows = rows.Where(m => m.GroupId == g);
        return new JsonResult(new
        {
            version = snapshot.Version,
            members = rows.OrderBy(m => m.PayerName, StringComparer.OrdinalIgnoreCase)
                .Select(m => Row(m, snapshot)).ToList(),
        }, JsonOut);
    }

    /// <summary>Payers matching the text, by name and through the groups it names (BCBS → every Blue Cross payer).</summary>
    [HttpGet]
    public async Task<IActionResult> Search(string? q, CancellationToken ct)
    {
        var snapshot = await SnapshotOrNullAsync(ct);
        if (snapshot is null) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = GroupsMissing });
        var found = PayerGroupSearch.Find(snapshot, q);
        return new JsonResult(new { q, limit = PayerGroupSearch.DefaultLimit, suggestions = found }, JsonOut);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Assign([FromBody] CashForecastPayerAssignRequest request, CancellationToken ct) =>
        ChangeAsync(async () =>
        {
            var n = await _groups.AssignAsync(request.PayerKeys ?? [], request.GroupId, User.Identity?.Name, ct);
            _logger.LogInformation("Payer groups: {Count} payer(s) moved to group {Group} by {User}.", n, request.GroupId, User.Identity?.Name);
            return new { ok = true, changed = n };
        });

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Confirm([FromBody] CashForecastPayerAssignRequest request, CancellationToken ct) =>
        ChangeAsync(async () =>
        {
            var n = await _groups.ConfirmAsync(request.PayerKeys ?? [], User.Identity?.Name, ct);
            _logger.LogInformation("Payer groups: {Count} payer(s) confirmed by {User}.", n, User.Identity?.Name);
            return new { ok = true, changed = n };
        });

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> AddGroup([FromBody] CashForecastPayerGroupAddRequest request, CancellationToken ct) =>
        ChangeAsync(async () =>
        {
            var id = await _groups.AddGroupAsync(request.Name ?? "", request.Description, User.Identity?.Name, ct);
            _logger.LogInformation("Payer groups: group {Name} ({Id}) added by {User}.", request.Name, id, User.Identity?.Name);
            return new { ok = true, groupId = id };
        });

    /// <summary>
    /// Groups the payers in the lab's data that are not grouped yet (best rule, else Other Payers), marked as
    /// automatic until confirmed. Never changes a payer that is already grouped.
    /// </summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> GroupFromLab([FromBody] CashForecastAdminLabRequest request, CancellationToken ct)
    {
        var lab = ResolveLab(request.Lab);
        if (lab is null) return BadRequest(new { error = "Unknown lab, or the lab has no database connection." });
        CashForecastSourceData data;
        try { data = await _source.GetAsync(lab, request.Refresh, ct); }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            _logger.LogError(ex, "Cash forecast source read failed for {Lab}.", lab);
            return StatusCode(StatusCodes.Status502BadGateway, new { error = $"The lab's data could not be read: {ex.Message}" });
        }
        var names = data.PayerNames();
        return await ChangeAsync(async () =>
        {
            var added = await _groups.AutoAssignAsync(names, lab, User.Identity?.Name, ct);
            _logger.LogInformation("Payer groups: {Added} new payer(s) of {Lab} grouped by {User} ({Names} names checked).", added.Count, lab, User.Identity?.Name, names.Count);
            return new { ok = true, lab, checkedNames = names.Count, added };
        });
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The new-payer notice: payers grouped automatically and not checked yet. 0 when the groups are not installed or cannot be read.</summary>
    internal static async Task<int> NewPayersAsync(ICashForecastPayerGroupSource source, ILogger logger, CancellationToken ct)
    {
        try { return (await source.GetAsync(ct)).NewPayers; }
        catch (SqlException ex)
        {
            logger.LogDebug(ex, "Payer groups not read for the new-payer notice.");
            return 0;
        }
    }

    private async Task<PayerGroupSnapshot?> SnapshotOrNullAsync(CancellationToken ct)
    {
        try { return await _groupSource.GetAsync(ct); }
        catch (SqlException ex) when (ex.Number == 208) { return null; }
    }

    private static object Row(PayerGroupMemberRow m, PayerGroupSnapshot s) => new
    {
        m.PayerKey, m.PayerName, m.GroupId, groupName = s.GroupName(m.GroupId), m.Source, m.MatchedPhrase,
        m.IsConfirmed, isNew = m.IsNew, m.FirstSeenLab, m.CreatedOn, m.ModifiedOn, m.ModifiedBy,
    };

    /// <summary>Runs a payer-group change, then drops the cached groups so the next forecast prices with the change.</summary>
    private async Task<IActionResult> ChangeAsync(Func<Task<object>> change)
    {
        try
        {
            var result = await change();
            _groupSource.Invalidate();
            return new JsonResult(result, JsonOut);
        }
        catch (PayerGroupException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (SqlException ex)
        {
            _logger.LogError(ex, "Payer-group change failed.");
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                error = ex.Number switch
                {
                    208 or 2812 => GroupsMissing,
                    229 => "The web app's login may not change the payer groups (EXECUTE on dbo.usp_CashForecastPayerGroup_AutoAssign, or INSERT / UPDATE on the tables, is missing).",
                    _ => "The change could not be saved. Nothing was changed.",
                },
            });
        }
    }
}
