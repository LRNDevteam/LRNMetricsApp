using LabMetricsDashboard.Models;
using LabMetricsDashboard.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LabMetricsDashboard.Controllers;

[Authorize]
public sealed class MasterValuesController : Controller
{
    private readonly IMasterValuesApiClient _api;
    private readonly IMasterProcessorRerunRepository _rerun;
    private readonly IDenialDatabaseRerunRepository _denialRerun;
    private readonly ILogger<MasterValuesController> _logger;
    private readonly IMenuService _menuService;

    public MasterValuesController(
        IMasterValuesApiClient api,
        IMasterProcessorRerunRepository rerun,
        IDenialDatabaseRerunRepository denialRerun,
        ILogger<MasterValuesController> logger,
        IMenuService menuService)
    {
        _api = api;
        _rerun = rerun;
        _denialRerun = denialRerun;
        _logger = logger;
        _menuService = menuService;
    }

    // ── Payer Master roles (Requirements Spec §2) ─────────────────────────────
    private bool HasAnyRole(params string[] roles) => roles.Any(r => User.IsInRole(r));
    // Admin, Super Admin or LRN Admin, ignoring case and spaces (MenuAccessFilter's rule).
    private bool IsLrnAdmin => LabMetricsDashboard.Filters.MenuAccessFilter.IsFullAdmin(User);
    private bool IsPayerPolicyAdmin => HasAnyRole("Payer Policy Admin", "PayerPolicyAdmin");
    private bool IsReportsAnalyst => HasAnyRole("Reports Analyst", "ReportsAnalyst");
    private bool IsReportsManager => HasAnyRole("Reports Manager", "ReportsManager");
    private bool IsEtl => HasAnyRole("ETL", "Etl");

    // Payer Policy Insurance Master: LRN Admin / Payer Policy Admin full; Reports Analyst subject to approval; ETL view-only; Reports Manager no access.
    private bool CanViewPolicy => IsLrnAdmin || IsPayerPolicyAdmin || IsReportsAnalyst || IsEtl;
    private bool CanWritePolicy => IsLrnAdmin || IsPayerPolicyAdmin || IsReportsAnalyst;
    private bool PolicyRequiresApproval => IsReportsAnalyst && !IsLrnAdmin && !IsPayerPolicyAdmin;

    // Lab Insurance Master: LRN Admin / Reports Manager full; Reports Analyst subject to approval; ETL view-only; Payer Policy Admin no access.
    private bool CanViewLab => IsLrnAdmin || IsReportsManager || IsReportsAnalyst || IsEtl;
    private bool CanWriteLab => IsLrnAdmin || IsReportsManager || IsReportsAnalyst;
    private bool LabRequiresApproval => IsReportsAnalyst && !IsLrnAdmin && !IsReportsManager;

    private string RoleLabel =>
        IsLrnAdmin ? "LRN Admin"
        : IsPayerPolicyAdmin && IsReportsManager ? "Payer Policy Admin / Reports Manager"
        : IsPayerPolicyAdmin ? "Payer Policy Admin"
        : IsReportsManager ? "Reports Manager"
        : IsReportsAnalyst ? "Reports Analyst"
        : IsEtl ? "ETL (view only)"
        : "User";

    [HttpGet]
    public IActionResult InsurancePayerMaster()
    {
        if (!CanViewLab) return Forbid();
        ViewData["PageLabel"] = "Lab Insurance Master";
        return View(new MasterValuesPageViewModel
        {
            Title = "Lab Insurance Master",
            ApiBasePath = Url.Action(nameof(InsurancePayersData)) ?? string.Empty,
            RoleLabel = RoleLabel,
            CanWrite = CanWriteLab,
            RequiresApproval = LabRequiresApproval
        });
    }

    [HttpGet]
    public IActionResult PayerPolicyInsuranceMaster()
    {
        if (!CanViewPolicy) return Forbid();
        ViewData["PageLabel"] = "Payer Policy Insurance Master";
        return View(new MasterValuesPageViewModel
        {
            Title = "Payer Policy Insurance Master",
            IsPolicy = true,
            ApiBasePath = Url.Action(nameof(PolicyPayersData)) ?? string.Empty,
            RoleLabel = RoleLabel,
            CanWrite = CanWritePolicy,
            RequiresApproval = PolicyRequiresApproval
        });
    }

    [HttpGet]
    public async Task<IActionResult> InsurancePayersData(CancellationToken ct)
    {
        if (!CanViewLab) return Forbid();
        return Json(await _api.GetInsurancePayersAsync(Request.Query, ct));
    }

    [HttpGet]
    public async Task<IActionResult> PolicyPayersData(CancellationToken ct)
    {
        if (!CanViewPolicy) return Forbid();
        return Json(await _api.GetPolicyPayersAsync(Request.Query, ct));
    }

    // ── Payer Mapping Rules admin (single page CRUD over the 6 rule tables) ──────
    // Rule edits change matching behavior globally, so writes are LRN Admin / Payer
    // Policy Admin only (no analyst approval flow); master viewers may read.
    private bool CanViewRules => CanViewPolicy || CanViewLab;
    private bool CanWriteRules => IsLrnAdmin || IsPayerPolicyAdmin;

    private static bool ValidRuleTableKey(string? table)
        => !string.IsNullOrWhiteSpace(table) && table.Length <= 40 && table.All(c => char.IsLetterOrDigit(c) || c == '-');

    [HttpGet]
    public IActionResult PayerRules()
    {
        if (!CanViewRules) return Forbid();
        ViewData["PageLabel"] = "Payer Mapping Rules";
        return View(new MasterValuesPageViewModel
        {
            Title = "Payer Mapping Rules",
            RoleLabel = RoleLabel,
            CanWrite = CanWriteRules
        });
    }

    [HttpGet]
    public async Task<IActionResult> PayerRulesTables(CancellationToken ct)
    {
        if (!CanViewRules) return Forbid();
        return Content(await _api.GetPayerRulesRawAsync("tables", ct), "application/json");
    }

    [HttpGet]
    public async Task<IActionResult> PayerRulesData(string table, CancellationToken ct)
    {
        if (!CanViewRules) return Forbid();
        if (!ValidRuleTableKey(table)) return BadRequest(new { message = "Unknown rule table." });
        return Content(await _api.GetPayerRulesRawAsync(Uri.EscapeDataString(table), ct), "application/json");
    }

    [HttpPost]
    public async Task<IActionResult> SavePayerRule(string table, string? id, CancellationToken ct)
    {
        if (!CanWriteRules) return Forbid();
        if (!ValidRuleTableKey(table)) return BadRequest(new { message = "Unknown rule table." });
        using var reader = new StreamReader(Request.Body);
        var body = await reader.ReadToEndAsync(ct);
        var path = Uri.EscapeDataString(table) + (string.IsNullOrWhiteSpace(id) ? string.Empty : "/" + Uri.EscapeDataString(id));
        try
        {
            var result = await _api.SendPayerRulesRawAsync(string.IsNullOrWhiteSpace(id) ? HttpMethod.Post : HttpMethod.Put, path, body, ct);
            return Content(result, "application/json");
        }
        catch (InvalidOperationException ex) { return BadRequest(ErrorPayload(ex.Message)); }
    }

    [HttpPost]
    public async Task<IActionResult> PayerRuleStatus(string table, string id, [FromBody] MasterValueStatusBody request, CancellationToken ct)
    {
        if (!CanWriteRules) return Forbid();
        if (!ValidRuleTableKey(table) || string.IsNullOrWhiteSpace(id)) return BadRequest(new { message = "Unknown rule table or record." });
        try
        {
            var payload = System.Text.Json.JsonSerializer.Serialize(new { isActive = request?.IsActive ?? false });
            var result = await _api.SendPayerRulesRawAsync(HttpMethod.Patch, $"{Uri.EscapeDataString(table)}/{Uri.EscapeDataString(id)}/status", payload, ct);
            return Content(result, "application/json");
        }
        catch (InvalidOperationException ex) { return BadRequest(ErrorPayload(ex.Message)); }
    }

    public sealed class MasterValueStatusBody { public bool IsActive { get; set; } }

    /// <summary>The API error body is already JSON ({"message":...}); pass it through, else wrap plain text.</summary>
    private static object ErrorPayload(string message)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(message);
            if (doc.RootElement.TryGetProperty("message", out var m)) return new { message = m.GetString() };
        }
        catch (System.Text.Json.JsonException) { }
        return new { message };
    }

    // ── Payer mapping intelligence (pipeline suggestions / typeahead / explicit actions) ──
    // Mapping confirmations write directly (Global Payer ID + PayerAlias + audit), so the three
    // actions follow the same authority as bulk import; approval-routed roles keep the legacy
    // Confirm Mapping flow which goes through the approval queue.
    private bool CanMapDirect => CanWriteLab && !LabRequiresApproval;

    /// <summary>Counts for the navbar notification bell (Mapped / Pending Review / No Match / Unmapped).</summary>
    [HttpGet]
    public async Task<IActionResult> MappingSummary(CancellationToken ct)
    {
        if (!CanViewLab) return Forbid();
        // The navbar payer-mapping bell polls this on every page. When LRN.ReportsApi is unreachable
        // or DenialWorkflowApi:BaseUrl is unset, GetMappingSummaryAsync throws — which used to bubble
        // up as an unhandled 500 on every poll, flooding the logs with a "continuous exception". This
        // widget is best-effort (the client JS already ignores a non-OK/empty response), so return an
        // empty summary and log a warning instead of failing the request.
        try
        {
            return Json(await _api.GetMappingSummaryAsync(ct));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Payer mapping summary unavailable (Reports API unreachable/misconfigured); returning empty summary.");
            return Json(new MappingStatusSummaryDto());
        }
    }

    [HttpGet]
    public async Task<IActionResult> MappingSuggestions(int id, CancellationToken ct)
    {
        if (!CanViewLab) return Forbid();
        var response = await _api.GetMappingSuggestionsAsync(id, ct);
        return response is null ? NotFound() : Json(response);
    }

    [HttpGet]
    public async Task<IActionResult> MappingSearch(string? q, CancellationToken ct)
    {
        if (!CanViewLab) return Forbid();
        if (string.IsNullOrWhiteSpace(q)) return Json(Array.Empty<PayerPolicySearchResultDto>());
        return Json(await _api.SearchPolicyPayersRankedAsync(q, ct));
    }

    [HttpPost]
    public async Task<IActionResult> ApproveMapping(int id, [FromBody] PayerMappingActionRequest request, CancellationToken ct)
    {
        if (!CanMapDirect) return Forbid();
        try { return Json(await _api.ApproveMappingAsync(id, request, ct)); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [HttpPost]
    public async Task<IActionResult> ManualMapping(int id, [FromBody] PayerMappingActionRequest request, CancellationToken ct)
    {
        if (!CanMapDirect) return Forbid();
        try { return Json(await _api.ManualMapAsync(id, request, ct)); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [HttpPost]
    public async Task<IActionResult> RejectMapping(int id, CancellationToken ct)
    {
        if (!CanMapDirect) return Forbid();
        try { return Json(await _api.RejectMappingAsync(id, ct)); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [HttpPost]
    public async Task<IActionResult> UnmapMapping(int id, CancellationToken ct)
    {
        if (!CanMapDirect) return Forbid();
        try { return Json(await _api.UnmapMappingAsync(id, ct)); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    // ── Payer Service Audit: worker run history + manual trigger ─────────────

    [HttpGet]
    public IActionResult PayerServiceAudit()
    {
        if (!CanViewLab) return Forbid();
        ViewData["PageLabel"] = "Payer Service Audit";
        return View(new MasterValuesPageViewModel
        {
            Title = "Payer Service Audit",
            RoleLabel = RoleLabel,
            CanWrite = CanWriteLab && !LabRequiresApproval // gates the Run Service button
        });
    }

    [HttpGet]
    public async Task<IActionResult> PayerServiceRuns(int page = 1, int pageSize = 25, CancellationToken ct = default)
    {
        if (!CanViewLab) return Forbid();
        return Json(await _api.GetPayerServiceRunsAsync(page, pageSize, ct));
    }

    [HttpGet]
    public async Task<IActionResult> PayerServiceRunDetails(Guid id, CancellationToken ct)
    {
        if (!CanViewLab) return Forbid();
        var response = await _api.GetPayerServiceRunAsync(id, ct);
        return response is null ? NotFound() : Json(response);
    }

    [HttpPost]
    public async Task<IActionResult> TriggerPayerService(string? scope, CancellationToken ct)
    {
        if (!CanMapDirect) return Forbid();
        var effectiveScope = string.Equals(scope, "All", StringComparison.OrdinalIgnoreCase) ? "All" : "UnmappedPending";
        try { return Json(await _api.TriggerPayerServiceRunAsync(effectiveScope, ct)); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    // Lightweight lookup used by the Lab Insurance Master "Review Match" flow.
    // Reports Manager has no access to the Payer Policy master screen, but per spec §5.2
    // may still confirm Global Payer ID mappings, so this is gated on either master.
    [HttpGet]
    public async Task<IActionResult> PolicyPayerLookup(CancellationToken ct)
    {
        if (!CanViewLab && !CanViewPolicy) return Forbid();
        var result = await _api.GetPolicyPayersAsync(Request.Query, ct);
        return Json(new
        {
            items = result.Items.Select(x => new
            {
                x.PPInsuranceMasterId,
                x.PayerNameRaw,
                x.PayerNameNormalized,
                x.GlobalPayerId,
                x.GlobalPayerCode,
                x.PayerGroupCode,
                x.BenefitAdminCode,
                x.BenefitAdministrator,
                x.PlanType,
                x.PayerState,
                x.PayerShortCode,
                x.IsActive
            })
        });
    }

    [HttpGet]
    public async Task<IActionResult> Labs(CancellationToken ct)
    {
        if (!CanViewLab && !CanViewPolicy) return Forbid();
        return Json(await _api.GetLabsAsync(ct));
    }

    [HttpGet]
    public async Task<IActionResult> InsurancePayer(int id, CancellationToken ct)
    {
        if (!CanViewLab) return Forbid();
        var row = await _api.GetInsurancePayerAsync(id, ct);
        return row is null ? NotFound() : Json(row);
    }

    [HttpGet]
    public async Task<IActionResult> PolicyPayer(int id, CancellationToken ct)
    {
        if (!CanViewPolicy) return Forbid();
        var row = await _api.GetPolicyPayerAsync(id, ct);
        return row is null ? NotFound() : Json(row);
    }

    // Next Global Payer ID a new Payer Policy record would take (MAX + 1) - pre-fills the add form.
    [HttpGet]
    public async Task<IActionResult> PolicyNextGlobalPayerId(CancellationToken ct)
    {
        if (!CanWritePolicy) return Forbid();
        return Json(new { nextGlobalPayerId = await _api.GetPolicyNextGlobalPayerIdAsync(ct) });
    }

    [HttpPost]
    public async Task<IActionResult> SaveInsurancePayer([FromBody] InsurancePayerMasterDto dto, int? id, CancellationToken ct)
    {
        if (!CanWriteLab) return Forbid();
        try
        {
            await _api.SaveInsurancePayerAsync(id, dto, ct);
            return Json(new { success = true, pendingApproval = LabRequiresApproval });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost]
    public async Task<IActionResult> SavePolicyPayer([FromBody] PayerPolicyInsuranceMasterDto dto, int? id, CancellationToken ct)
    {
        if (!CanWritePolicy) return Forbid();
        try
        {
            await _api.SavePolicyPayerAsync(id, dto, ct);
            return Json(new { success = true, pendingApproval = PolicyRequiresApproval });
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    // Spec §5.3: deactivation only — deactivated payers are never reactivated.
    // Re-adding a payer creates a new record with a new Global Payer ID.
    [HttpPost]
    public async Task<IActionResult> InsuranceStatus(int id, string? isActive, CancellationToken ct)
    {
        if (!CanWriteLab) return Forbid();
        if (!string.Equals(isActive, "Inactive", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "Deactivated payers cannot be reactivated. Re-add the payer as a new record instead." });
        await _api.UpdateInsuranceStatusAsync(id, "Inactive", ct);
        return Json(new { success = true, pendingApproval = LabRequiresApproval });
    }

    [HttpPost]
    public async Task<IActionResult> PolicyStatus(int id, string? isActive, CancellationToken ct)
    {
        if (!CanWritePolicy) return Forbid();
        if (!string.Equals(isActive, "Inactive", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "Deactivated payers cannot be reactivated. Re-add the payer as a new record instead." });
        await _api.UpdatePolicyStatusAsync(id, "Inactive", ct);
        return Json(new { success = true, pendingApproval = PolicyRequiresApproval });
    }

    [HttpPost]
    public async Task<IActionResult> ImportInsurance(IFormFile file, CancellationToken ct)
    {
        if (!CanWriteLab || LabRequiresApproval) return Forbid();
        var uploadError = await FileUploadGuard.ValidateExcelAsync(file, 25 * 1024 * 1024, ct);
        if (uploadError != null) return BadRequest(new { message = uploadError });
        return Json(await _api.ImportInsuranceAsync(file, ct));
    }

    [HttpPost]
    public async Task<IActionResult> ResolveInsuranceConflicts([FromBody] GlobalPayerIdConflictResolutionRequest request, CancellationToken ct)
    {
        if (!CanWriteLab || LabRequiresApproval) return Forbid();
        return Json(await _api.ResolveInsuranceConflictsAsync(request, ct));
    }

    [HttpPost]
    public async Task<IActionResult> ImportPolicy(IFormFile file, CancellationToken ct)
    {
        if (!CanWritePolicy || PolicyRequiresApproval) return Forbid();
        var uploadError = await FileUploadGuard.ValidateExcelAsync(file, 25 * 1024 * 1024, ct);
        if (uploadError != null) return BadRequest(new { message = uploadError });
        return Json(await _api.ImportPolicyAsync(file, ct));
    }

    // ── Payer Master workflow: approval queue, audit trail, notifications ───

    private bool CanApprovePolicy => IsLrnAdmin || IsPayerPolicyAdmin;
    private bool CanApproveLab => IsLrnAdmin || IsReportsManager;
    private bool IsApprover => CanApprovePolicy || CanApproveLab;
    private bool HasAnyMasterAccess => CanViewSnapshots(User);

    /// <summary>
    /// Anyone who can view either master (CanViewPolicy or CanViewLab): LRN Admin, Payer Policy Admin,
    /// Reports Manager, Reports Analyst, ETL. Also the snapshot viewer's rule (ReportSnapshotViewerController).
    /// </summary>
    internal static bool CanViewSnapshots(System.Security.Claims.ClaimsPrincipal user) =>
        LabMetricsDashboard.Filters.MenuAccessFilter.IsFullAdmin(user)
        || new[] { "Payer Policy Admin", "PayerPolicyAdmin", "Reports Analyst", "ReportsAnalyst",
                   "Reports Manager", "ReportsManager", "ETL", "Etl" }.Any(user.IsInRole);

    [HttpGet]
    public IActionResult ApprovalQueue()
    {
        if (!IsApprover && !IsReportsAnalyst) return Forbid();
        ViewData["PageLabel"] = "Approval Queue";
        return View(new MasterValuesPageViewModel
        {
            Title = "Approval Queue",
            RoleLabel = RoleLabel,
            CanWrite = IsApprover // approvers can act; analysts see their own submissions read-only
        });
    }

    /// <summary>
    /// The read-only Master Values pages: the Master Values roles, and any other role (e.g. Lab Admin) an
    /// administrator maps to <paramref name="page"/> in Role Menu Mapping. This only opens the page - a
    /// mapped role sees its own labs' rows, which each page's data call (or the Reports API) enforces.
    /// </summary>
    private async Task<bool> CanOpenPageAsync(string page, CancellationToken ct) =>
        HasAnyMasterAccess
        || await _menuService.CanAccessAsync(User, null, "MasterValues", page, ct);

    [HttpGet]
    public async Task<IActionResult> AuditTrail(CancellationToken ct)
    {
        if (!await CanOpenPageAsync(nameof(AuditTrail), ct)) return Forbid();
        ViewData["PageLabel"] = "Payer Master Audit Trail";
        ViewData["OwnLabsOnly"] = !HasAnyMasterAccess;
        return View(new MasterValuesPageViewModel { Title = "Audit Trail", RoleLabel = RoleLabel });
    }

    [HttpGet]
    public IActionResult PayerMasterNotifications()
    {
        if (!HasAnyMasterAccess) return Forbid();
        ViewData["PageLabel"] = "Payer Master Notifications";
        return View(new MasterValuesPageViewModel { Title = "Notifications", RoleLabel = RoleLabel });
    }

    [HttpGet]
    public async Task<IActionResult> ApprovalsData(CancellationToken ct)
    {
        if (!IsApprover && !IsReportsAnalyst) return Forbid();
        return Json(await _api.GetApprovalsAsync(Request.Query, ct));
    }

    [HttpPost]
    public async Task<IActionResult> ApproveRequests([FromBody] PayerMasterApprovalDecisionRequest request, CancellationToken ct)
    {
        if (!IsApprover) return Forbid();
        try { return Json(await _api.ApproveRequestsAsync(request, ct)); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [HttpPost]
    public async Task<IActionResult> RejectRequests([FromBody] PayerMasterApprovalDecisionRequest request, CancellationToken ct)
    {
        if (!IsApprover) return Forbid();
        if (string.IsNullOrWhiteSpace(request.Reason)) return BadRequest(new { message = "A rejection reason is required." });
        try { return Json(await _api.RejectRequestsAsync(request, ct)); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
    }

    [HttpGet]
    public async Task<IActionResult> AuditData(CancellationToken ct)
    {
        if (!await CanOpenPageAsync(nameof(AuditTrail), ct)) return Forbid();
        return Json(await _api.GetAuditAsync(Request.Query, ct));
    }

    [HttpGet]
    public async Task<IActionResult> NotificationsData(int take, CancellationToken ct)
    {
        if (!HasAnyMasterAccess) return Forbid();
        // Same navbar bell as MappingSummary — best-effort, must not 500 when the Reports API is down.
        try
        {
            return Json(await _api.GetNotificationsAsync(take <= 0 ? 50 : take, ct));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Payer master notifications unavailable (Reports API unreachable/misconfigured); returning none.");
            return Json(Array.Empty<PayerMasterNotificationDto>());
        }
    }

    // ── Report Audit Log: every report run's status by Run ID, plus that run's error log ──
    // Read-only screen; anyone with a Master Values screen may view it and download the logs, and so
    // may any other role (e.g. Lab Admin) an administrator maps to the page in Role Menu Mapping.
    // The page's data calls are not menu items, so they repeat the same check here; the Reports
    // API applies it again (ReportAuditLogController), and limits a mapped role to its own labs' runs.

    private Task<bool> CanViewReportAuditAsync(CancellationToken ct) => CanOpenPageAsync(nameof(ReportAuditLog), ct);

    [HttpGet]
    public async Task<IActionResult> ReportAuditLog(CancellationToken ct)
    {
        if (!await CanViewReportAuditAsync(ct)) return Forbid();
        ViewData["PageLabel"] = "Report Audit Log";

        // CanWrite drives the re-run control only. Everything else on this screen is read-only for
        // every role that can reach it.
        return View(new MasterValuesPageViewModel
        {
            Title = "Report Audit Log",
            RoleLabel = RoleLabel,
            CanWrite = CanRerunMasterProcessor
        });
    }

    [HttpGet]
    public async Task<IActionResult> ReportAuditRuns(CancellationToken ct)
    {
        if (!await CanViewReportAuditAsync(ct)) return Forbid();
        try { return Content(await _api.GetReportAuditRawAsync("runs", Request.Query, ct), "application/json"); }
        catch (InvalidOperationException ex) { return BadRequest(ErrorPayload(ex.Message)); }
    }

    [HttpGet]
    public async Task<IActionResult> ReportAuditLogs(CancellationToken ct)
    {
        if (!await CanViewReportAuditAsync(ct)) return Forbid();
        try { return Content(await _api.GetReportAuditRawAsync("logs", Request.Query, ct), "application/json"); }
        catch (InvalidOperationException ex) { return BadRequest(ErrorPayload(ex.Message)); }
    }

    [HttpGet]
    public async Task<IActionResult> ReportAuditLogsExport(CancellationToken ct)
    {
        if (!await CanViewReportAuditAsync(ct)) return Forbid();
        try
        {
            var result = await _api.ExportReportAuditLogsAsync(Request.Query, ct);
            return File(result.Content, "text/csv", result.FileName);
        }
        catch (InvalidOperationException ex) { return BadRequest(ErrorPayload(ex.Message)); }
    }

    // ── Master Data Snapshots: the weekly Parquet snapshots of each lab's Line Level, Claim Level
    // and LIMS tables (master file processor step 88), grouped by lab, then Run ID / week. Read-only.
    // A role mapped to the page (Lab Admin) sees its own labs' runs, and the files it can open.

    [HttpGet]
    public async Task<IActionResult> MasterDataSnapshots(CancellationToken ct)
    {
        if (!await CanOpenPageAsync(nameof(MasterDataSnapshots), ct)) return Forbid();
        ViewData["PageLabel"] = "Master Data Snapshots";
        return View(new MasterValuesPageViewModel { Title = "Master Data Snapshots", RoleLabel = RoleLabel });
    }

    // ── Report Snapshots: the clients' historical reports. Each lab's last weeks, the latest run of each
    // week only, and its report views only (no Parquet sections, no master data - that is Master Data
    // Snapshots). A report opens in its own window as the report page itself (ReportSnapshotViewer/Report).
    // Open to the lab's own users (their LabName claims) as well as the snapshot admins; which roles see
    // the menu item is Admin > Role Menu Mapping.

    private const int ReportSnapshotWeekCount = 6;

    /// <summary>The lab the pages show: the header's lab selector (?lab=, else its cookie), as the report pages resolve it.</summary>
    private string ResolveSnapshotLab(string? lab, LabSettings labSettings)
    {
        var selected = LabSelectionHelper.Resolve(HttpContext, lab, labSettings.Labs.Keys.OrderBy(x => x).ToList());
        ViewData["SelectedLab"] = selected;
        return selected;
    }

    [HttpGet]
    public IActionResult ReportSnapshots(string? lab, [FromServices] LabSettings labSettings)
    {
        ViewData["PageLabel"] = "Report Snapshots";
        ViewData["SnapshotLab"] = ResolveSnapshotLab(lab, labSettings);
        return View(new MasterValuesPageViewModel { Title = "Report Snapshots", RoleLabel = RoleLabel });
    }

    /// <summary>
    /// Compare two weeks of one report side by side (<paramref name="a"/>, <paramref name="b"/>: the two weeks'
    /// report snapshot files). The page loads its week lists from <see cref="ReportSnapshotWeeks"/> and the
    /// comparison from ReportSnapshotViewer/CompareData, which check the lab.
    /// </summary>
    [HttpGet]
    public IActionResult ReportSnapshotCompare(string? lab, string? report, long? a, long? b, [FromServices] LabSettings labSettings)
    {
        ViewData["PageLabel"] = "Compare Reports";
        ViewData["CompareLab"] = ResolveSnapshotLab(lab, labSettings);
        ViewData["CompareReport"] = report;
        ViewData["CompareA"] = a;
        ViewData["CompareB"] = b;
        return View(new MasterValuesPageViewModel { Title = "Compare Reports", RoleLabel = RoleLabel });
    }

    [HttpGet]
    public async Task<IActionResult> ReportSnapshotWeeks(string? lab,
        [FromServices] IMasterDataSnapshotRepository snapshots, [FromServices] LabConfigOptions labConfig, CancellationToken ct)
    {
        try
        {
            var weeks = await snapshots.GetReportWeeksAsync(ReportSnapshotWeekCount, ct);
            // ?lab= is the header's lab (its LabConfig name): a run is that lab's by its LabId, or by its own LabName.
            var visible = (weeks ?? [])
                .Where(w => ReportSnapshotViewerController.CanViewLab(User, labConfig, w.LabId, w.LabName))
                .Where(w => string.IsNullOrWhiteSpace(lab)
                            || string.Equals(labConfig.GetLabNameById(w.LabId), lab, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(w.LabName, lab, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return Json(new { installed = weeks is not null, weeks = ReportSnapshotWeekCount, rows = visible });
        }
        catch (Microsoft.Data.SqlClient.SqlException ex)
        {
            _logger.LogError(ex, "Report snapshots could not be read from LRNMaster.");
            return StatusCode(500, ErrorPayload("The report snapshots could not be loaded."));
        }
    }

    [HttpGet]
    public async Task<IActionResult> MasterDataSnapshotRuns([FromServices] IMasterDataSnapshotRepository snapshots,
        [FromServices] LabConfigOptions labConfig, CancellationToken ct)
    {
        if (!await CanOpenPageAsync(nameof(MasterDataSnapshots), ct)) return Forbid();
        try
        {
            var runs = await snapshots.GetRunsAsync(ct);
            var visible = (runs ?? [])
                .Where(r => ReportSnapshotViewerController.CanViewLab(User, labConfig, r.LabId, r.LabName))
                .ToList();
            return Json(new { installed = runs is not null, runs = visible });
        }
        catch (Microsoft.Data.SqlClient.SqlException ex)
        {
            _logger.LogError(ex, "Master data snapshots could not be read from LRNMaster.");
            return StatusCode(500, ErrorPayload("The snapshot list could not be loaded."));
        }
    }

    [HttpGet]
    public async Task<IActionResult> MasterDataSnapshotFiles(long snapshotRunId, [FromServices] IMasterDataSnapshotRepository snapshots,
        [FromServices] LabConfigOptions labConfig, CancellationToken ct)
    {
        if (!await CanOpenPageAsync(nameof(MasterDataSnapshots), ct)) return Forbid();
        try
        {
            var files = await snapshots.GetFilesAsync(snapshotRunId, ct);
            if (HasAnyMasterAccess || files.Count == 0) return Json(files);

            // The file rows carry no lab; a file's detail has its run's.
            var run = await snapshots.GetFileAsync(files[0].SnapshotFileId, ct);
            if (run is null || !ReportSnapshotViewerController.CanViewLab(User, labConfig, run.LabId, run.LabName)) return Forbid();

            // Only what ReportSnapshotViewer opens for a lab's own users, without LRN's report logic notes.
            var own = files
                .Where(f => f.ResultSetName == SqlMasterDataSnapshotRepository.PageModelResultSet
                            || ReportSnapshotViewerController.IsMasterData(f.ReportCode, f.ResultSetName))
                .ToList();
            foreach (var f in own) { f.LogicChanges = []; f.LogicObjects = null; }
            return Json(own);
        }
        catch (Microsoft.Data.SqlClient.SqlException ex)
        {
            _logger.LogError(ex, "Master data snapshot files could not be read for snapshot run {SnapshotRunId}.", snapshotRunId);
            return StatusCode(500, ErrorPayload("The snapshot files could not be loaded."));
        }
    }

    // ── Re-run the master file processor ──────────────────────────────────────
    // Restricted to LRN Admin. A re-run truncates and reloads a lab's line, claim and LIS tables
    // and republishes its reports, so it is destructive in a way the rest of this read-only screen
    // is not. Viewing the audit log is not authority to rebuild a week of data.

    private bool CanRerunMasterProcessor => IsLrnAdmin;

    /// <summary>The labs that may be re-run, for the dialog's checkbox list.</summary>
    [HttpGet]
    public async Task<IActionResult> MasterProcessorRerunLabs(CancellationToken ct)
    {
        if (!CanRerunMasterProcessor) return Forbid();

        try
        {
            var labs = await _api.GetLabsAsync(ct);
            return Json(labs.Select(l => new { labId = l.LabId, labName = l.LabName })
                            .OrderBy(l => l.labName, StringComparer.OrdinalIgnoreCase));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ErrorPayload(ex.Message));
        }
    }

    /// <summary>Recent re-run requests and what became of them.</summary>
    [HttpGet]
    public async Task<IActionResult> MasterProcessorRerunHistory(int take, CancellationToken ct)
    {
        if (!CanRerunMasterProcessor) return Forbid();

        try { return Json(await _rerun.GetRecentAsync(take <= 0 ? 25 : take, ct)); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read the master processor re-run history.");
            return BadRequest(ErrorPayload("The re-run history is unavailable."));
        }
    }

    /// <summary>
    /// Queues a re-run for each selected lab. The worker picks the requests up on its next poll.
    ///
    /// <para>
    /// The requester, their role and the origin of the request are taken from the authenticated
    /// context and the connection, never from the posted body. Only the free-text note comes from
    /// the browser, because only the requester knows why they are doing this.
    /// </para>
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MasterProcessorRerun(
        [FromBody] MasterProcessorRerunRequestBody body, CancellationToken ct)
    {
        if (!CanRerunMasterProcessor) return Forbid();

        var requestedIds = (body?.LabIds ?? new List<int>()).Distinct().ToList();
        if (requestedIds.Count == 0)
            return BadRequest(ErrorPayload("Select at least one lab to re-run."));

        // Resolved against the real lab list rather than trusted from the body, so a posted id that
        // is not a lab cannot reach the queue and sit there as a request the worker never matches.
        IReadOnlyList<MasterValueLabOption> known;
        try { known = await _api.GetLabsAsync(ct); }
        catch (InvalidOperationException ex) { return BadRequest(ErrorPayload(ex.Message)); }

        var selected = known
            .Where(l => requestedIds.Contains(l.LabId))
            .Select(l => new MasterProcessorRerunLabSelection { LabId = l.LabId, LabName = l.LabName })
            .ToList();

        if (selected.Count == 0)
            return BadRequest(ErrorPayload("None of the selected labs could be resolved."));

        var context = new MasterProcessorRerunContext
        {
            RequestedBy = User.Identity?.Name ?? "unknown",
            RequestedByRole = RoleLabel,
            App = "LabMetricsDashboard",
            Host = Environment.MachineName,
            ClientIp = HttpContext.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Request.Headers.UserAgent.ToString(),
            Notes = body?.Notes
        };

        var result = await _rerun.RequestAsync(selected, context, ct);

        // Logged on the web server as well as in the table: if the queue write itself is what goes
        // wrong later, the application log still shows the request was made and by whom.
        _logger.LogWarning(
            "Master processor re-run requested by {User} ({Role}) from {Host}/{Ip} for lab(s) {Labs}. Batch {Batch}. Notes: {Notes}",
            context.RequestedBy, context.RequestedByRole, context.Host, context.ClientIp,
            string.Join(", ", selected.Select(l => l.LabName)), result.BatchId, context.Notes);

        return Json(new
        {
            batchId = result.BatchId,
            queued = result.Queued,
            alreadyQueued = result.AlreadyQueued,
            failed = result.Failed
        });
    }

    // ── Re-run the Denial Database service ──────────────────────────────────
    // Same gate and shape as the master file processor re-run above, targeting
    // LRN.DenialDatabaseWorker instead: it reprocesses one lab's denial data with its
    // already-processed gates bypassed, without touching the master file processor's queue.

    /// <summary>The labs that may be re-run, for the dialog's checkbox list.</summary>
    [HttpGet]
    public async Task<IActionResult> DenialDatabaseRerunLabs(CancellationToken ct)
    {
        if (!CanRerunMasterProcessor) return Forbid();

        try
        {
            var labs = await _api.GetLabsAsync(ct);
            return Json(labs.Select(l => new { labId = l.LabId, labName = l.LabName })
                            .OrderBy(l => l.labName, StringComparer.OrdinalIgnoreCase));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(ErrorPayload(ex.Message));
        }
    }

    /// <summary>Recent Denial Database re-run requests and what became of them.</summary>
    [HttpGet]
    public async Task<IActionResult> DenialDatabaseRerunHistory(int take, CancellationToken ct)
    {
        if (!CanRerunMasterProcessor) return Forbid();

        try { return Json(await _denialRerun.GetRecentAsync(take <= 0 ? 25 : take, ct)); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read the denial database re-run history.");
            return BadRequest(ErrorPayload("The re-run history is unavailable."));
        }
    }

    /// <summary>Queues a Denial Database Service re-run for each selected lab.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DenialDatabaseRerun(
        [FromBody] DenialDatabaseRerunRequestBody body, CancellationToken ct)
    {
        if (!CanRerunMasterProcessor) return Forbid();

        var requestedIds = (body?.LabIds ?? new List<int>()).Distinct().ToList();
        if (requestedIds.Count == 0)
            return BadRequest(ErrorPayload("Select at least one lab to re-run."));

        IReadOnlyList<MasterValueLabOption> known;
        try { known = await _api.GetLabsAsync(ct); }
        catch (InvalidOperationException ex) { return BadRequest(ErrorPayload(ex.Message)); }

        var selected = known
            .Where(l => requestedIds.Contains(l.LabId))
            .Select(l => new DenialDatabaseRerunLabSelection { LabId = l.LabId, LabName = l.LabName })
            .ToList();

        if (selected.Count == 0)
            return BadRequest(ErrorPayload("None of the selected labs could be resolved."));

        var context = new DenialDatabaseRerunContext
        {
            RequestedBy = User.Identity?.Name ?? "unknown",
            RequestedByRole = RoleLabel,
            App = "LabMetricsDashboard",
            Host = Environment.MachineName,
            ClientIp = HttpContext.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Request.Headers.UserAgent.ToString(),
            Notes = body?.Notes
        };

        var result = await _denialRerun.RequestAsync(selected, context, ct);

        _logger.LogWarning(
            "Denial database re-run requested by {User} ({Role}) from {Host}/{Ip} for lab(s) {Labs}. Batch {Batch}. Notes: {Notes}",
            context.RequestedBy, context.RequestedByRole, context.Host, context.ClientIp,
            string.Join(", ", selected.Select(l => l.LabName)), result.BatchId, context.Notes);

        return Json(new
        {
            batchId = result.BatchId,
            queued = result.Queued,
            alreadyQueued = result.AlreadyQueued,
            failed = result.Failed
        });
    }

    [HttpGet]
    public async Task<IActionResult> ExportInsurance(CancellationToken ct)
    {
        if (!CanViewLab) return Forbid();
        var result = await _api.ExportInsuranceAsync(Request.Query, ct);
        return File(result.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", result.FileName);
    }

    [HttpGet]
    public async Task<IActionResult> ExportPolicy(CancellationToken ct)
    {
        if (!CanViewPolicy) return Forbid();
        var result = await _api.ExportPolicyAsync(Request.Query, ct);
        return File(result.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", result.FileName);
    }
}
