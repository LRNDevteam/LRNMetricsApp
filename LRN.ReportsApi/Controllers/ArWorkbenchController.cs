using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using LRN.ReportsApi.Models;
using LRN.ReportsApi.Security;
using LRN.ReportsApi.Services;
using LRN.ReportsApi.Services.ArWorkbench;
using LRN.ReportsApi.Services.UserMail;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace LRN.ReportsApi.Controllers;

/// <summary>
/// AR Workbench (new denial application, React app LRN.ARWorkbench). Reads the dbo.ARWB_* tables in
/// each lab database, populated from dbo.ClaimLevelData / dbo.LineLevelData by
/// dbo.ARWB_usp_LoadClaimsFromSource. Separate from the Denial Workflow (/api/denialworkflow) and its
/// dbo.Denial* tables, which are left unchanged.
///
/// /api/ar-workbench is listed in the workflow JWT gate in Program.cs. Anything outside that list
/// runs with no authentication at all.
///
/// Two layers of access on every call:
///   1. lab access   - the JWT lab_id claims (or the user's dbo.UserLabs list)
///   2. AR Workbench role - one of the 8 'AR Workbench - ...' roles in LRNMaster dbo.Roles (via
///      dbo.UserRoles), with permissions in dbo.RoleFeatureAccess and the clinic / provider in
///      dbo.ARWorkbenchUserScope. Scope is applied inside the SQL. The one exception is the site
///      admin roles: Super Admin (and Admin / LRN Admin) and Lab Admin get every page, with no
///      AR Workbench role needed.
/// </summary>
[ApiController]
[Route("api/ar-workbench")]
public sealed class ArWorkbenchController : ControllerBase
{
    private readonly IArWorkbenchRepository _repository;
    private readonly IDenialWorkflowService _workflowService;
    private readonly IDenialMapperRepository _mapper;
    private readonly IDenialMapperExcelService _mapperExcel;
    private readonly IWorkflowMasterValuesRepository _mapperMasters;
    private readonly IUserInvitationService _invitations;
    private readonly IUserMailRepository _userMail;
    private readonly IArWorkbenchExportJobService _exports;
    private readonly ILogger<ArWorkbenchController> _logger;

    public ArWorkbenchController(IArWorkbenchRepository repository, IDenialWorkflowService workflowService,
        IDenialMapperRepository mapper, IDenialMapperExcelService mapperExcel, IWorkflowMasterValuesRepository mapperMasters,
        IUserInvitationService invitations, IUserMailRepository userMail, IArWorkbenchExportJobService exports, ILogger<ArWorkbenchController> logger)
    {
        _exports = exports;
        _repository = repository;
        _workflowService = workflowService;
        _mapper = mapper;
        _mapperExcel = mapperExcel;
        _mapperMasters = mapperMasters;
        _invitations = invitations;
        _userMail = userMail;
        _logger = logger;
    }

    [HttpGet("health")]
    [Microsoft.AspNetCore.Authorization.AllowAnonymous]
    public IActionResult Health() => Ok("LRN.ReportsApi AR Workbench running");

    [HttpGet("labs")]
    public async Task<ActionResult<IReadOnlyList<DenialWorkflowLabOption>>> Labs(CancellationToken ct)
    {
        IReadOnlyList<DenialWorkflowLabOption> labs = LabsFromToken();
        if (labs.Count == 0) labs = await _workflowService.GetLabsForUserAsync(CurrentUserName(), ct);
        // A lab switched off in LRN Metrics (Admin > Manage Labs) is hidden from everyone.
        var disabled = await _repository.GetDisabledLabIdsAsync(ct);
        labs = labs.Where(l => !disabled.Contains(l.LabId)).ToList();
        // T068: a deactivated client is hidden except from those who can reactivate it.
        if (IsClientAdminByRole()) return Ok(labs);
        var inactive = await _repository.GetInactiveClientLabIdsAsync(ct);
        return Ok(labs.Where(l => !inactive.Contains(l.LabId)).ToList());
    }

    // Site admins and AR Workbench System Administrators (role names in the token).
    private bool IsClientAdminByRole() =>
        SiteAdminRole() is not null
        || User.Claims.Any(c => (c.Type == ClaimTypes.Role || string.Equals(c.Type, "role", StringComparison.OrdinalIgnoreCase))
                                && c.Value.Contains("System Administrator", StringComparison.OrdinalIgnoreCase));

    [HttpGet("me")]
    public async Task<ActionResult<ArWorkbenchUserContext>> Me([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        return denied ?? Ok(user);
    }

    /// <summary>
    /// User menu > Change password: any signed-in workbench user changes their OWN password (the LRN
    /// Metrics login, dbo.LabUsers). The current password is required; the user comes from the token.
    /// A Microsoft (Azure AD) account has no password here: it is changed at Microsoft.
    /// </summary>
    [HttpPost("me/password")]
    public async Task<ActionResult> ChangeOwnPassword([FromQuery] int labId, [FromBody] ArWorkbenchChangePasswordRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (user!.IsMicrosoftAccount) return Conflict(new { message = MicrosoftPasswordMessage });
        if (user.LabUserId is not int labUserId) return BadRequest(new { message = "Your user account was not found." });
        var error = ArWorkbenchUserRules.ValidatePasswordChange(request?.CurrentPassword, request?.NewPassword);
        if (error is not null) return BadRequest(new { message = error });

        var result = await _repository.ChangeOwnPasswordAsync(labUserId, request!.CurrentPassword!, request.NewPassword!, user.UserName, ct);
        _logger.LogInformation("AR Workbench own password change by {User}: {Status}", user.UserName, result.Status);
        return ToResult(result);
    }

    [HttpGet("queues")]
    public async Task<ActionResult<ArWorkbenchQueueSummary>> Queues([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetQueueSummaryAsync(labId, user!, ct));
    }

    /// <summary>The Dashboard screen: KPI tiles, charts and tables, all within the caller's scope.</summary>
    [HttpGet("dashboard")]
    public async Task<ActionResult<ArWorkbenchDashboard>> Dashboard([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var dashboard = await _repository.GetDashboardAsync(labId, user!, ct);
        await ApplyCurrentWeekInsightsAsync(dashboard, labId, user!, ct);
        return Ok(dashboard);
    }

    /// <summary>
    /// FR-DASH-02 / FR-DASH-03 (DEF-23): the Control Plan (Open / In Progress / Closed by denial classification
    /// and by action / task) and the SLA attainment and Appeal Success Rate tiles. Separate from GET dashboard so
    /// the main dashboard stays fast. Client users get the classification view only.
    /// </summary>
    [HttpGet("dashboard/control-plan")]
    public async Task<ActionResult<ArWorkbenchControlPlan>> DashboardControlPlan([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var plan = await _repository.GetControlPlanAsync(labId, user!, ct);
        if (!ArWorkbenchClientVisibility.IsClientUser(user!))
        {
            const int slaDays = 30;
            var today = DateTime.UtcNow.Date;
            var (range, _) = ArWorkbenchReportRules.ResolveRange(today.AddDays(-(slaDays - 1)), today, today);
            var report = range is null ? null : await _repository.GetReportAsync(labId, ArWorkbenchReportRules.OperationalSla, range, user!, ct);
            if (report is not null)
                plan.Sla = ArWorkbenchControlPlanRules.SlaSummary(report, slaDays, (await _repository.GetSlaSettingsAsync(labId, ct)).Confirmed);
        }
        return Ok(plan);
    }

    /// <summary>
    /// T071 Recovery &amp; Financial Analytics: recovered vs outstanding by client, payer, panel,
    /// denial category, agent and AR queue, plus the Follow-Up Comments Breakdown. Every role opens
    /// it; the figures are limited to the caller's scope in SQL.
    /// </summary>
    [HttpGet("analytics")]
    public async Task<ActionResult<ArWorkbenchAnalytics>> Analytics([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetAnalyticsAsync(labId, user!, ct));
    }

    // ---- Reports (T073 / T074 / T075) - every role; the internal reports are refused to viewers ---

    /// <summary>The reports this user can open, and where each of RPT-01..09 lives in the AR Workbench.</summary>
    [HttpGet("reports")]
    public async Task<ActionResult<ArWorkbenchReportCatalog>> Reports([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(new ArWorkbenchReportCatalog
        {
            Reports = ArWorkbenchReportRules.Catalog.Where(r => CanOpenReport(user!, r.Id)).ToList(),
            Rpt = ArWorkbenchReportRules.RptCatalog.Where(r => r.ReportId is null || CanOpenReport(user!, r.ReportId)).ToList()
        });
    }

    /// <param name="from">Event reports only: first day (default 30 days before <paramref name="to"/>).</param>
    /// <param name="to">Event reports only: last day, inclusive (default today).</param>
    [HttpGet("reports/{reportId}")]
    public async Task<ActionResult<ArWorkbenchReport>> Report([FromRoute] string reportId, [FromQuery] int labId, [FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken ct)
    {
        var (report, denied) = await LoadReportAsync(reportId, labId, from, to, ct);
        return denied ?? Ok(report);
    }

    /// <summary>The report as Excel: title, data date, the table (totals bold, detail rows indented), insights and note.</summary>
    [HttpGet("reports/{reportId}/export")]
    public async Task<ActionResult> ReportExport([FromRoute] string reportId, [FromQuery] int labId, [FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken ct)
    {
        var (report, denied) = await LoadReportAsync(reportId, labId, from, to, ct);
        if (denied is not null) return denied;
        var bytes = ArWorkbenchReportExcel.Build(report!);
        _logger.LogInformation("AR Workbench report {Report} exported for lab {LabId} by {User}", report!.Id, labId, CurrentUserName());
        return File(bytes, XlsxContentType, $"ARWorkbench_{report.Title.Replace(" ", string.Empty)}_{DateTime.Now:yyyyMMdd_HHmm}.xlsx");
    }

    private static bool CanOpenReport(ArWorkbenchUserContext user, string reportId)
        => user.SiteAdmin || user.RoleCode != "viewer" || !ArWorkbenchReportRules.InternalOnly.Contains(reportId);

    private async Task<(ArWorkbenchReport? Report, ActionResult? Denied)> LoadReportAsync(string reportId, int labId, DateTime? from, DateTime? to, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return (null, denied);
        if (!CanOpenReport(user!, reportId)) return (null, Forbidden("This report is only available to the AR team."));
        var (range, rangeError) = ArWorkbenchReportRules.ResolveRange(from, to, DateTime.UtcNow.Date);
        if (rangeError is not null) return (null, BadRequest(new { message = rangeError }));
        var report = await _repository.GetReportAsync(labId, reportId, range!, user!, ct);
        return report is null ? (null, NotFound(new { message = "Report not found." })) : (report, null);
    }

    // ---- Operational SLA targets (RPT-09) - ARWorkbench.ManageSettings, like the TFL limits -------

    [HttpGet("settings/sla")]
    public async Task<ActionResult<ArWorkbenchSlaSettings>> SlaSettings([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetSlaSettingsAsync(labId, ct));
    }

    [HttpPut("settings/sla")]
    public async Task<ActionResult> SaveSlaSettings([FromQuery] int labId, [FromBody] ArWorkbenchSlaSettingsRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        var (values, error) = ArWorkbenchReportRules.ValidateSlaTargets(request?.Targets);
        if (error is not null) return BadRequest(new { message = error });
        return ToResult(await _repository.SaveSlaSettingsAsync(labId, values!, request!.Confirmed, user!.UserName, ct));
    }

    [HttpGet("claims")]
    public async Task<ActionResult<ArWorkbenchPagedResult<ArWorkbenchClaimRow>>> Claims([FromQuery] ArWorkbenchClaimFilter filter, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        var page = await _repository.GetClaimsAsync(filter, user!, ct);
        ArWorkbenchClientVisibility.Apply(page.Items, user!);
        return Ok(page);
    }

    /// <summary>
    /// Option lists (with counts) for the multi-select filters, over the caller's scope. With
    /// cascade=true the query string carries the page's current filters (same names as GET claims)
    /// and each list is narrowed by the others (T047).
    /// </summary>
    [HttpGet("claims/filter-options")]
    public async Task<ActionResult<ArWorkbenchFilterOptions>> ClaimFilterOptions([FromQuery] ArWorkbenchClaimFilter filter, [FromQuery] bool cascade, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        return Ok(await _repository.GetFilterOptionsAsync(filter.LabId, user!, ct, cascade ? filter : null));
    }

    [HttpGet("claims/{claimKey:long}")]
    public async Task<ActionResult<ArWorkbenchClaimDetail>> ClaimDetail([FromRoute] long claimKey, [FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var detail = await _repository.GetClaimDetailAsync(labId, claimKey, user!, ct);
        // Out-of-scope and missing look the same, so a scoped user cannot probe for claim keys.
        if (detail is null) return NotFound(new { message = "Claim not found." });
        detail.DenialCodeInfo = (await CodeMasterInfoForClaimAsync(detail, ct)).ToList();
        // Client users never see QA notes, internal follow-ups, the activity timeline, Awaiting QA /
        // Pending Approval cases or internal requests (§9.2, DEF-15) - not even by opening the URL.
        if (!ArWorkbenchClientVisibility.IsClientUser(user!))
        {
            detail.QaReview = await _repository.GetCurrentQaReviewAsync(labId, claimKey, ct);
            detail.CipCases = await _repository.GetClaimCipCasesAsync(labId, claimKey, ct);
            detail.AgentRequests = await _repository.GetClaimAgentRequestsAsync(labId, claimKey, ct);
        }
        ArWorkbenchClientVisibility.Apply(detail, user!);
        return Ok(detail);
    }

    // ---- Escalation & Reassignment Requests ----------------------------------------------------
    // Raised by an AR agent on a claim in their caseload (ARWorkbench.EditClaim); answered by a Team
    // Lead, RCM Manager or System Administrator (ARWorkbench.Assign), who can also reassign.

    [HttpPost("claims/{claimKey:long}/agent-requests")]
    public async Task<ActionResult> CreateAgentRequest([FromRoute] long claimKey, [FromQuery] int labId, [FromBody] ArWorkbenchAgentRequestCreate? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!user!.Permissions.EditClaim) return Forbidden("Your role cannot raise escalation or reassignment requests.");
        var (type, reason, note, error) = ArWorkbenchAgentRequestRules.ValidateCreate(request);
        if (error is not null) return BadRequest(new { message = error });

        var (status, message, id) = await _repository.CreateAgentRequestAsync(labId, claimKey, type!, reason!, note!, user, ct);
        return status switch
        {
            ArWorkbenchSaveStatus.Ok => Ok(new { message, agentRequestId = id }),
            ArWorkbenchSaveStatus.NotFound => NotFound(new { message }),
            ArWorkbenchSaveStatus.Invalid => BadRequest(new { message }),
            _ => Conflict(new { message })
        };
    }

    [HttpGet("agent-requests")]
    public async Task<ActionResult<ArWorkbenchAgentRequestQueue>> AgentRequests([FromQuery] ArWorkbenchAgentRequestFilter filter, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if (!user!.Permissions.Assign) return Forbidden("Only a Team Lead, RCM Manager or Administrator can view escalation and reassignment requests.");
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        return Ok(await _repository.GetAgentRequestsAsync(filter, user, ct));
    }

    /// <summary>Resolve one or many pending requests with one shared response note.</summary>
    [HttpPost("agent-requests/resolve")]
    public async Task<ActionResult<ArWorkbenchAgentRequestResolveResult>> ResolveAgentRequests([FromQuery] int labId, [FromBody] ArWorkbenchAgentRequestResolve? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!user!.Permissions.Assign) return Forbidden("Only a Team Lead, RCM Manager or Administrator can respond to requests.");
        var (ids, note, error) = ArWorkbenchAgentRequestRules.ValidateResolve(request);
        if (error is not null) return BadRequest(new { message = error });
        var result = await _repository.ResolveAgentRequestsAsync(labId, ids!, note!, user, ct);
        _logger.LogInformation("AR Workbench agent requests resolved in lab {LabId} by {User}: {Resolved} resolved, {Skipped} skipped", labId, user.UserName, result.Resolved, result.Skipped);
        return Ok(result);
    }

    [HttpGet("master-data")]
    public async Task<ActionResult<ArWorkbenchMasterData>> MasterData([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetMasterDataAsync(labId, ct));
    }

    [HttpGet("data-processing/runs")]
    public async Task<ActionResult<IReadOnlyList<ArWorkbenchRefreshRun>>> RefreshRuns([FromQuery] int labId, [FromQuery] int top = 10, CancellationToken ct = default)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can view data processing.");
        return Ok(await _repository.GetRefreshRunsAsync(labId, top, ct));
    }

    /// <summary>T038: the nightly queue snapshots on file (Data Processing), newest first.</summary>
    [HttpGet("data-processing/snapshots")]
    public async Task<ActionResult<IReadOnlyList<ArWorkbenchSnapshotDay>>> Snapshots([FromQuery] int labId, [FromQuery] int top, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can view data processing.");
        return Ok(await _repository.GetSnapshotHistoryAsync(labId, top <= 0 ? 14 : top, ct));
    }

    /// <summary>T038: take (or retake) today's snapshot now instead of waiting for the night run.</summary>
    [HttpPost("data-processing/snapshots/run")]
    public async Task<ActionResult> RunSnapshot([FromQuery] int labId, [FromServices] Microsoft.Extensions.Options.IOptions<ArWorkbenchSnapshotOptions> options, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can run a snapshot.");
        var date = options.Value.LocalNow(DateTime.UtcNow).Date;
        try
        {
            var rows = await _repository.RunSnapshotAsync(labId, date, ct);
            _logger.LogInformation("AR Workbench snapshot {Date:yyyy-MM-dd} for lab {LabId} run by {User}: {Rows} claims", date, labId, user!.UserName, rows);
            return Ok(new { rows, message = $"Snapshot for {date:MM/dd/yyyy} taken: {rows:N0} claims (claims recalculated first)." });
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("already running", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new { message = ex.Message });
        }
    }

    /// <summary>Runs dbo.ARWB_usp_LoadClaimsFromSource: every claim-level row -> dbo.ARWB_Claim, every line -> dbo.ARWB_ClaimLine.</summary>
    [HttpPost("data-processing/run")]
    public async Task<ActionResult<ArWorkbenchRefreshRun>> RunRefresh([FromQuery] int labId, [FromBody] ArWorkbenchRunRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can run data processing.");
        if ((request?.Note?.Length ?? 0) > 1000) return BadRequest(new { message = "Note must be 1000 characters or fewer." });

        _logger.LogInformation("AR Workbench refresh requested for lab {LabId} by {User}", labId, user!.UserName);
        return Ok(await _repository.RunRefreshAsync(labId, user.UserName, request?.Note, ct));
    }

    public sealed class ArWorkbenchRunRequest
    {
        public string? Note { get; set; }
    }

    /// <summary>
    /// Run Master File Load: queues LRN.MasterFileProcessorWorker for this lab (the LRNMaster re-run
    /// queue). On its next poll the worker pulls the lab's latest line-level and claim-level master
    /// files from SharePoint, reloads dbo.LineLevelData / dbo.ClaimLevelData with the denial data,
    /// and runs the AR Workbench sync. The request returns at once; progress is read from
    /// GET data-processing/master-file-runs.
    /// </summary>
    [HttpPost("data-processing/master-file-run")]
    public async Task<ActionResult<ArWorkbenchMasterFileQueueResult>> QueueMasterFileRun([FromQuery] int labId, [FromBody] ArWorkbenchRunRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can run the master file load.");
        if ((request?.Note?.Length ?? 0) > 1000) return BadRequest(new { message = "Note must be 1000 characters or fewer." });

        var context = new ArWorkbenchMasterFileRequestContext
        {
            RequestedBy = user!.UserName,
            RequestedByRole = user.SiteAdmin ? SiteAdminRole() : user.RoleCode,
            ClientIp = HttpContext.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Request.Headers.UserAgent.ToString(),
            Note = request?.Note
        };
        var result = await _repository.QueueMasterFileRunAsync(labId, await LabNameAsync(labId, ct), context, ct);
        if (!result.Installed)
            return Conflict(new { message = "The master file load queue (LRNMaster dbo.MasterFileProcessorRerunRequest) is not installed. Run Database/LRN.MasterFileProcessorWorker/Create_RerunRequests.sql." });
        if (!result.Queued)
            return Conflict(new { message = result.ExistingStatus == "Claimed"
                ? "A master file load for this lab is already in progress. Wait for it to finish."
                : "A master file load for this lab is already queued. The Master File Processor picks it up on its next poll." });

        _logger.LogInformation("AR Workbench master file load queued for lab {LabId} by {User} (request {RequestId})", labId, user.UserName, result.RequestId);
        return Ok(result);
    }

    /// <summary>The lab's master file load requests, newest first (queued / in progress / completed / failed).</summary>
    [HttpGet("data-processing/master-file-runs")]
    public async Task<ActionResult<ArWorkbenchMasterFileRunList>> MasterFileRuns([FromQuery] int labId, [FromQuery] int top = 25, CancellationToken ct = default)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can view data processing.");
        return Ok(await _repository.GetMasterFileRunsAsync(labId, top, ct));
    }

    // ==========================================================================================
    // Upload Master File - for a lab whose master file does not reach the SharePoint master folder
    // (a client that takes only the AR Workbench), or any lab loading a file by hand. The user fills
    // the standard template (one workbook: Claim Level + Line Level sheets) and uploads it; it is
    // validated here, stored in LRNMaster dbo.MasterFileUpload and queued for the Master File
    // Processor, which loads it through the same pipeline as a SharePoint file (standardize, denial
    // enrichment, dbo.LineLevelData / dbo.ClaimLevelData, AR Workbench sync). Progress shows under
    // Master File Loads, like Run Master File Load.
    // ==========================================================================================

    private const long MasterFileUploadMaxBytes = 90L * 1024 * 1024;

    // Matches the worker's PhiFileNameGuard: a file name is copied into every log and loaded row.
    private static readonly System.Text.RegularExpressions.Regex SsnInName = new(@"(?<!\d)\d{3}[-_ ]\d{2}[-_ ]\d{4}(?!\d)");
    private static readonly System.Text.RegularExpressions.Regex LongNumberInName = new(@"\d{9,}");

    public sealed class ArWorkbenchMasterFileUploadRequest
    {
        public IFormFile? File { get; set; }
        public DateTime? PeriodStart { get; set; }
        public DateTime? PeriodEnd { get; set; }
        public string? Note { get; set; }
    }

    [HttpGet("data-processing/master-file-template")]
    public async Task<ActionResult> MasterFileTemplate([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can upload a master file.");
        return File(ArWorkbenchMasterFileTemplate.Build(), XlsxContentType, $"ARWorkbench_MasterFile_Template_v{ArWorkbenchMasterFileTemplate.Version}.xlsx");
    }

    /// <summary>Checks a filled template without storing or queuing anything.</summary>
    [HttpPost("data-processing/master-file-upload/validate")]
    [RequestSizeLimit(104_857_600)]
    [RequestFormLimits(MultipartBodyLengthLimit = 104_857_600)]
    public async Task<ActionResult<MasterFileValidationResult>> ValidateMasterFileUpload([FromQuery] int labId, [FromForm] ArWorkbenchMasterFileUploadRequest request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can upload a master file.");

        var (content, error) = await ReadMasterFileAsync(request.File, ct);
        if (error is not null) return BadRequest(new { message = error });

        using var stream = new MemoryStream(content!, writable: false);
        return Ok(ArWorkbenchMasterFileTemplate.Validate(stream));
    }

    /// <summary>Validates the filled template, stores it and queues the Master File Processor for this lab.</summary>
    [HttpPost("data-processing/master-file-upload")]
    [RequestSizeLimit(104_857_600)]
    [RequestFormLimits(MultipartBodyLengthLimit = 104_857_600)]
    public async Task<ActionResult<ArWorkbenchMasterFileQueueResult>> UploadMasterFile([FromQuery] int labId, [FromForm] ArWorkbenchMasterFileUploadRequest request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can upload a master file.");
        if ((request.Note?.Length ?? 0) > 1000) return BadRequest(new { message = "Note must be 1000 characters or fewer." });

        if (request.PeriodStart is not DateTime start || request.PeriodEnd is not DateTime end)
            return BadRequest(new { message = "Choose the week the data belongs to (period start and end)." });
        start = start.Date;
        end = end.Date;
        if (end < start) return BadRequest(new { message = "The period end is before its start." });
        if ((end - start).TotalDays > 31) return BadRequest(new { message = "The period can be at most 31 days: one master file is one week's (or month's) data." });
        if (end > DateTime.Today.AddDays(7)) return BadRequest(new { message = "The period cannot end more than a week from today." });

        var (content, error) = await ReadMasterFileAsync(request.File, ct);
        if (error is not null) return BadRequest(new { message = error });

        MasterFileValidationResult validation;
        using (var stream = new MemoryStream(content!, writable: false))
            validation = ArWorkbenchMasterFileTemplate.Validate(stream);
        if (!validation.Valid)
            return UnprocessableEntity(new { message = "The file does not match the standard template. Fix the problems listed and upload it again.", validation });

        var upload = new ArWorkbenchMasterFileUpload
        {
            FileName = Path.GetFileName(request.File!.FileName),
            Content = content!,
            Sha256 = Convert.ToHexString(SHA256.HashData(content!)).ToLowerInvariant(),
            PeriodStart = start,
            PeriodEnd = end,
            ClaimRows = validation.ClaimRows,
            LineRows = validation.LineRows,
            TemplateVersion = validation.TemplateVersion
        };
        var context = new ArWorkbenchMasterFileRequestContext
        {
            RequestedBy = user!.UserName,
            RequestedByRole = user.SiteAdmin ? SiteAdminRole() : user.RoleCode,
            ClientIp = HttpContext.Connection.RemoteIpAddress?.ToString(),
            UserAgent = Request.Headers.UserAgent.ToString(),
            Note = request.Note
        };

        var result = await _repository.QueueMasterFileUploadAsync(labId, await LabNameAsync(labId, ct), upload, context, ct);
        if (!result.Installed)
            return Conflict(new { message = "Master file upload is not installed in LRNMaster. Run Database/LRN.MasterFileProcessorWorker/Create_RerunRequests.sql, then Create_MasterFileUploads.sql." });
        if (!result.Queued)
            return Conflict(new { message = result.ExistingStatus == "Claimed"
                ? "A master file load for this lab is in progress. Wait for it to finish, then upload."
                : "A master file load for this lab is already queued. Wait for it to finish, then upload." });

        result.Validation = validation;
        _logger.LogInformation("AR Workbench master file uploaded for lab {LabId} by {User} (upload {UploadId}, request {RequestId}, {Claims} claims, {Lines} lines)",
            labId, user.UserName, result.UploadId, result.RequestId, validation.ClaimRows, validation.LineRows);
        return Ok(result);
    }

    private static async Task<(byte[]? Content, string? Error)> ReadMasterFileAsync(IFormFile? file, CancellationToken ct)
    {
        var uploadError = await FileUploadGuard.ValidateExcelAsync(file, MasterFileUploadMaxBytes, ct);
        if (uploadError is not null) return (null, uploadError);

        var name = Path.GetFileNameWithoutExtension(file!.FileName);
        var withoutDates = System.Text.RegularExpressions.Regex.Replace(name, @"\d{1,2}[.\-_/]\d{1,2}[.\-_/]\d{2,4}|\d{8}", "");
        if (SsnInName.IsMatch(name) || LongNumberInName.IsMatch(withoutDates))
            return (null, "The file name looks like it contains a patient identifier. Rename the file (lab, report and week only) and upload it again.");

        await using var source = file.OpenReadStream();
        using var buffer = new MemoryStream((int)file.Length);
        await source.CopyToAsync(buffer, ct);
        return (buffer.ToArray(), null);
    }

    // ==========================================================================================
    // Follow-up notes - ARWorkbench.EditClaim. An agent reaches only their own claims (scope is
    // applied in SQL); the claim must not already be waiting for QA.
    // ==========================================================================================

    /// <summary>My Work quick-filter tiles and Follow-Up Management window tiles, over the caller's scope.</summary>
    [HttpGet("work-summary")]
    public async Task<ActionResult<ArWorkbenchWorkSummary>> WorkSummary([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetWorkSummaryAsync(labId, user!, ct));
    }

    // ==========================================================================================
    // CIP - Client Escalations - T061 / T062. The internal queue and decisions need
    // ARWorkbench.Approve (System Administrator, RCM Manager, Team Lead); the client's response
    // comes from a viewer (client) user, within their clinic / provider scope.
    // ==========================================================================================

    [HttpGet("cip")]
    public async Task<ActionResult<ArWorkbenchCipQueue>> CipQueue([FromQuery] ArWorkbenchCipFilter filter, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if (!user!.Permissions.Approve) return Forbidden("Only a Team Lead, RCM Manager or System Administrator can manage CIP escalations.");
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        return Ok(await _repository.GetCipQueueAsync(filter, user, clientView: false, ct));
    }

    /// <summary>The client's Escalation Requests: cases sent to them, what they answered, and what was sent back.</summary>
    [HttpGet("client-cip")]
    public async Task<ActionResult<ArWorkbenchCipQueue>> ClientCipQueue([FromQuery] ArWorkbenchCipFilter filter, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if (!CanViewClientCip(user!)) return Forbidden("Escalation Requests are for client users.");
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        return Ok(await _repository.GetCipQueueAsync(filter, user!, clientView: true, ct));
    }

    [HttpPost("cip/{caseId:long}/action")]
    public async Task<ActionResult> CipAction([FromRoute] long caseId, [FromQuery] int labId, [FromBody] ArWorkbenchCipActionRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (ArWorkbenchCipRules.Parse(request?.Action) is not { } action) return BadRequest(new { message = "Unknown CIP action." });
        if (ArWorkbenchCipRules.IsClientAction(action) ? !CanRespondToCip(user!) : !user!.Permissions.Approve)
            return Forbidden(ArWorkbenchCipRules.IsClientAction(action) ? "Only a client user can respond to an escalation." : "Only a Team Lead, RCM Manager or System Administrator can decide CIP escalations.");
        var noteError = ArWorkbenchCipRules.ValidateNote(action, request!.Note);
        if (noteError is not null) return BadRequest(new { message = noteError });

        var (outcome, caseNumber, status) = await _repository.CipActionAsync(labId, caseId, action, request.Note?.Trim() is { Length: > 0 } n ? n : null, user!, null, ct);
        return outcome switch
        {
            "notfound" => NotFound(new { message = "That escalation was not found or is outside your access." }),
            "wrongstage" => Conflict(new { message = $"{caseNumber} is now {status}; it may have just been decided. Reload." }),
            _ => Ok(new { message = CipMessage(action, caseNumber), status })
        };
    }

    /// <summary>Bulk Approve / Bulk Reject-Send Back over a mixed selection: each case gets the action for its own stage.</summary>
    [HttpPost("cip/bulk")]
    public async Task<ActionResult<ArWorkbenchCipBulkResult>> CipBulk([FromQuery] int labId, [FromBody] ArWorkbenchCipBulkRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!user!.Permissions.Approve) return Forbidden("Only a Team Lead, RCM Manager or System Administrator can decide CIP escalations.");
        var positive = (request?.Decision ?? string.Empty).Trim().ToLowerInvariant() switch { "approve" => true, "sendback" => false, _ => (bool?)null };
        if (positive is null) return BadRequest(new { message = "Decision must be approve or sendback." });
        var ids = (request!.CaseIds ?? []).Where(i => i > 0).Distinct().ToList();
        if (ids.Count == 0) return BadRequest(new { message = "Select the escalations." });
        if (ids.Count > 1000) return BadRequest(new { message = "At most 1,000 escalations at a time." });
        var note = request.Note?.Trim();
        if (positive == false && string.IsNullOrEmpty(note)) return BadRequest(new { message = "Add a reason - it is applied to every case sent back." });
        if (note is { Length: > ArWorkbenchCipRules.NoteMaxLength }) return BadRequest(new { message = "The note is too long." });
        var tagged = string.IsNullOrEmpty(note) ? "Bulk action - no additional note." : $"Bulk action: {note}";

        var stages = await _repository.GetCipStatusesAsync(labId, ids, user, ct);
        var batch = Guid.NewGuid();
        var result = new ArWorkbenchCipBulkResult();
        foreach (var id in ids)
        {
            if (!stages.TryGetValue(id, out var stage) || ArWorkbenchCipRules.ForStage(stage, positive.Value) is not { } action) { result.Skipped++; continue; }
            var (outcome, _, _) = await _repository.CipActionAsync(labId, id, action, tagged, user, batch, ct);
            if (outcome != "ok") { result.Skipped++; continue; }
            switch (action)
            {
                case ArWorkbenchCipAction.Approve: result.SentToClient++; break;
                case ArWorkbenchCipAction.Insufficient: result.ResentToClient++; break;
                default: result.ReturnedToAgent++; break;
            }
        }
        var parts = new List<string>();
        if (result.SentToClient > 0) parts.Add($"{result.SentToClient:N0} sent to the client");
        if (result.ReturnedToAgent > 0) parts.Add($"{result.ReturnedToAgent:N0} returned to the agent");
        if (result.ResentToClient > 0) parts.Add($"{result.ResentToClient:N0} re-sent to the client");
        if (result.Skipped > 0) parts.Add($"{result.Skipped:N0} skipped (not awaiting a decision)");
        result.Message = parts.Count == 0 ? "Nothing selected was awaiting a decision." : string.Join(" · ", parts) + ".";
        _logger.LogInformation("AR Workbench CIP bulk {Decision} lab {LabId} by {User}: {Message}", request.Decision, labId, user.UserName, result.Message);
        return Ok(result);
    }

    /// <summary>T063: bring the Denial Workflow's external escalations / responses into CIP Escalations (preview first).</summary>
    [HttpPost("cip/convert-legacy")]
    public async Task<ActionResult<ArWorkbenchLegacyCipResult>> ConvertLegacyCip([FromQuery] int labId, [FromQuery] bool preview, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can convert legacy escalations.");
        try
        {
            var r = await _repository.ConvertLegacyEscalationsAsync(labId, user!.UserName, preview, ct);
            r.Message = r.Note ?? (preview
                ? $"{r.Candidates:N0} external escalation(s) not yet converted: {r.SentToClient:N0} would be Sent to Client, {r.ClientResponded:N0} Client Responded, {r.ReturnedToAgent:N0} Returned to Agent; {r.NoMatchingClaim:N0} have no matching claim in the workbench and would be skipped."
                : $"{r.Converted:N0} escalation(s) converted ({r.SentToClient:N0} Sent to Client, {r.ClientResponded:N0} Client Responded, {r.ReturnedToAgent:N0} Returned to Agent); {r.NoMatchingClaim:N0} skipped - no matching claim.");
            if (!preview) _logger.LogInformation("AR Workbench legacy CIP conversion lab {LabId} by {User}: {Message}", labId, user.UserName, r.Message);
            return Ok(r);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not installed", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    // ---- Client Management (T068) - ARWorkbench.ViewClientMgmt; activation also ManageSettings ---

    [HttpGet("clients")]
    public async Task<ActionResult<IReadOnlyList<ArWorkbenchClientCard>>> Clients([FromQuery] int labId, CancellationToken ct)
    {
        var (user, labs, denied) = await ResolveClientAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var statuses = await _repository.GetClientStatusesAsync(ct);
        var cards = new List<ArWorkbenchClientCard>();
        foreach (var lab in labs)
        {
            var status = statuses.GetValueOrDefault(lab.LabId);
            cards.Add(new ArWorkbenchClientCard
            {
                LabId = lab.LabId, LabName = lab.LabName, IsActive = status?.IsActive ?? true, StatusNote = status?.StatusNote,
                ChangedBy = status?.ChangedBy, ChangedOn = status?.ChangedOn, Config = status?.Config ?? new(),
                Stats = await _repository.GetClientStatsAsync(lab.LabId, ct)
            });
        }
        return Ok(cards.OrderBy(c => c.LabName, StringComparer.OrdinalIgnoreCase).ToList());
    }

    [HttpPost("clients/{targetLabId:int}/active")]
    public async Task<ActionResult> SetClientActive([FromRoute] int targetLabId, [FromQuery] int labId, [FromBody] ArWorkbenchClientActiveRequest? request, CancellationToken ct)
    {
        var (user, labs, denied) = await ResolveClientAdminAsync(labId, ct);
        if (denied is not null) return denied;
        if (!user!.SiteAdmin && !user.Permissions.ManageSettings) return Forbidden("Only an administrator can activate or deactivate a client.");
        if (!labs.Any(l => l.LabId == targetLabId)) return Forbidden("You can only change clients you manage.");
        if (request is null) return BadRequest(new { message = "Send the new status." });
        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > 500 }) return BadRequest(new { message = "The note must be 500 characters or fewer." });
        if (!request.IsActive && note is null) return BadRequest(new { message = "Add a reason for deactivating the client." });
        var result = await _repository.SetClientActiveAsync(targetLabId, request.IsActive, note, user.UserName, ct);
        if (result.Status == ArWorkbenchSaveStatus.Ok)
            _logger.LogWarning("AR Workbench client lab {Target} {State} by {User}: {Note}", targetLabId, request.IsActive ? "reactivated" : "deactivated", user.UserName, note);
        return ToResult(result);
    }

    /// <summary>FR-CM-03: SharePoint source folder, onboarding status and primary account manager of one client.</summary>
    [HttpPut("clients/{targetLabId:int}/config")]
    public async Task<ActionResult> SetClientConfig([FromRoute] int targetLabId, [FromQuery] int labId, [FromBody] ArWorkbenchClientConfig? request, CancellationToken ct)
    {
        var (user, labs, denied) = await ResolveClientAdminAsync(labId, ct);
        if (denied is not null) return denied;
        if (!user!.SiteAdmin && !user.Permissions.ManageSettings) return Forbidden("Only an administrator can change a client's configuration.");
        if (!labs.Any(l => l.LabId == targetLabId)) return Forbidden("You can only change clients you manage.");
        if (request is null) return BadRequest(new { message = "Send the configuration." });

        static string? Clean(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();
        var config = new ArWorkbenchClientConfig
        {
            SharePointFolder = Clean(request.SharePointFolder),
            OnboardingStatus = Clean(request.OnboardingStatus),
            AccountManager = Clean(request.AccountManager)
        };
        if (config.SharePointFolder is { Length: > 1000 }) return BadRequest(new { message = "The SharePoint folder must be 1,000 characters or fewer." });
        if (config.AccountManager is { Length: > 256 }) return BadRequest(new { message = "The account manager must be 256 characters or fewer." });
        if ((config.SharePointFolder + config.AccountManager)?.Any(char.IsControl) == true) return BadRequest(new { message = "Remove line breaks from the folder and account manager." });
        if (config.OnboardingStatus is { } s)
        {
            var match = ArWorkbenchClientConfig.OnboardingStatuses.FirstOrDefault(x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase));
            if (match is null) return BadRequest(new { message = $"Onboarding status must be one of: {string.Join(", ", ArWorkbenchClientConfig.OnboardingStatuses)}." });
            config.OnboardingStatus = match;
        }

        var result = await _repository.SetClientConfigAsync(targetLabId, config, user.UserName, ct);
        if (result.Status == ArWorkbenchSaveStatus.Ok)
            _logger.LogInformation("AR Workbench client lab {Target} configuration updated by {User}", targetLabId, user.UserName);
        return ToResult(result);
    }

    // Super Admin: every lab configured for the AR Workbench; others: their own dbo.UserLabs among those.
    private async Task<(ArWorkbenchUserContext? User, IReadOnlyList<ArWorkbenchLabOption> Labs, ActionResult? Denied)> ResolveClientAdminAsync(int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return (null, [], denied);
        if (!user!.Permissions.ViewClientMgmt) return (null, [], Forbidden("Only an AR Workbench System Administrator can manage clients."));
        var configured = _repository.GetConfiguredLabIds().ToHashSet();
        var every = (await _repository.GetAllLabsAsync(ct)).Where(l => configured.Contains(l.LabId)).ToList();
        var site = SiteAdminRole();
        var allLabs = site is not null && AllLabAdminRoles.Contains(site.Replace(" ", string.Empty).ToUpperInvariant());
        if (allLabs) return (user, every, null);
        var mine = user.LabUserId is int id ? await _repository.GetUserLabIdsAsync(id, ct) : new HashSet<int>();
        return (user, every.Where(l => mine.Contains(l.LabId)).ToList(), null);
    }

    // ---- Audit Logs (T067) - ARWorkbench.ViewAudit (System Administrator, RCM Manager) ---------

    [HttpGet("audit")]
    public async Task<ActionResult<ArWorkbenchAuditPage>> AuditLog([FromQuery] ArWorkbenchAuditFilter filter, [FromQuery] bool options, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if (!user!.Permissions.ViewAudit) return Forbidden("Only a System Administrator or RCM Manager can view the audit log.");
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        filter.PageSize = Math.Clamp(filter.PageSize, 5, 1000);
        return Ok(await _repository.GetAuditLogAsync(filter, user, options, ct));
    }

    /// <summary>Every matching entry (up to 50,000) as Excel.</summary>
    [HttpGet("audit/export")]
    public async Task<ActionResult> AuditExport([FromQuery] ArWorkbenchAuditFilter filter, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if (!user!.Permissions.ViewAudit) return Forbidden("Only a System Administrator or RCM Manager can view the audit log.");
        var output = await BuildAuditExportAsync(_repository, filter, user, ct);
        _logger.LogInformation("AR Workbench audit export lab {LabId} by {User}: {Rows} rows", filter.LabId, user.UserName, output.RowCount);
        return File(output.Content, XlsxContentType, $"ARWorkbench_AuditLog_{DateTime.Now:yyyyMMdd_HHmm}.xlsx");
    }

    private static async Task<ArWorkbenchExportOutput> BuildAuditExportAsync(IArWorkbenchRepository repository, ArWorkbenchAuditFilter filter, ArWorkbenchUserContext user, CancellationToken ct)
    {
        filter.Page = 1;
        filter.PageSize = 50_000;
        var page = await repository.GetAuditLogAsync(filter, user, false, ct);

        using var wb = new ClosedXML.Excel.XLWorkbook();
        var ws = wb.Worksheets.Add("Audit Log");
        string[] headers = ["Timestamp (UTC)", "Claim ID", "Client", "User", "Role", "Action", "Previous Value", "New Value", "Description", "System"];
        for (var i = 0; i < headers.Length; i++) DenialExcelTheme.StyleHeaderCell(ws.Cell(1, i + 1).SetValue(headers[i]));
        var row = 2;
        foreach (var a in page.Rows.Items)
        {
            ws.Cell(row, 1).Value = a.ActivityOn;
            ws.Cell(row, 2).SetValue(a.ClaimID);
            ws.Cell(row, 3).Value = a.LabName;
            ws.Cell(row, 4).Value = a.UserName;
            ws.Cell(row, 5).Value = a.RoleCode;
            ws.Cell(row, 6).Value = a.ActionType;
            ws.Cell(row, 7).Value = a.PreviousValue;
            ws.Cell(row, 8).Value = a.NewValue;
            ws.Cell(row, 9).Value = a.Detail;
            ws.Cell(row, 10).Value = a.IsSystem ? "Yes" : "No";
            row++;
        }
        ws.Column(1).Style.DateFormat.Format = "yyyy-mm-dd hh:mm:ss";
        ws.SheetView.FreezeRows(1);
        ws.Columns().AdjustToContents(1, 200);
        ws.Column(9).Width = Math.Min(ws.Column(9).Width, 90);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return new ArWorkbenchExportOutput(ms.ToArray(), page.Rows.Items.Count);
    }

    // ---- Client portal (T064 / T065 / T066) ------------------------------------------------------

    public const int MaxCipAttachments = 3;

    /// <summary>T064: the client's response with up to 3 attachments (multipart: note + files).</summary>
    [HttpPost("cip/{caseId:long}/respond")]
    [RequestSizeLimit(80_000_000)]
    public async Task<ActionResult> CipRespond([FromRoute] long caseId, [FromQuery] int labId, [FromForm] string? note, [FromForm] List<IFormFile>? files,
        [FromServices] IArWorkbenchDocumentStore store, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!CanRespondToCip(user!)) return Forbidden(CipReadOnlyMessage(user!));
        var noteError = ArWorkbenchCipRules.ValidateNote(ArWorkbenchCipAction.Respond, note);
        if (noteError is not null) return BadRequest(new { message = noteError });

        var uploads = (files ?? []).Where(f => f.Length > 0).ToList();
        if (uploads.Count > MaxCipAttachments) return BadRequest(new { message = $"Attach at most {MaxCipAttachments} files." });
        var (maxBytes, allowed) = await AttachmentRulesAsync(labId, ct);
        foreach (var f in uploads)
        {
            var ext = Path.GetExtension(f.FileName).TrimStart('.').ToLowerInvariant();
            if (!allowed.Contains(ext)) return BadRequest(new { message = $"{Path.GetFileName(f.FileName)}: file type .{ext} is not allowed ({string.Join(", ", allowed)})." });
            var error = await FileUploadGuard.ValidateArWorkbenchDocumentAsync(f, maxBytes, ct);
            if (error is not null) return BadRequest(new { message = $"{Path.GetFileName(f.FileName)}: {error}" });
        }

        // Files first; if the response is refused (wrong stage, not found) they are removed again.
        var stored = new List<(string FileName, string? ContentType, StoredDocument Stored)>();
        try
        {
            foreach (var f in uploads)
            {
                await using var s = f.OpenReadStream();
                stored.Add((Path.GetFileName(f.FileName), f.ContentType, await store.SaveAsync(labId, s, Path.GetExtension(f.FileName), ct)));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var s in stored) await store.DeleteAsync(s.Stored.Container, s.Stored.Path, CancellationToken.None);
            _logger.LogError(ex, "AR Workbench attachment storage failed for lab {LabId}", labId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { message = "The attachments could not be stored. Please contact support." });
        }

        var (outcome, caseNumber, status) = await _repository.CipActionAsync(labId, caseId, ArWorkbenchCipAction.Respond, note!.Trim(), user!, null, ct);
        if (outcome != "ok")
        {
            foreach (var s in stored) await store.DeleteAsync(s.Stored.Container, s.Stored.Path, CancellationToken.None);
            return outcome == "notfound"
                ? NotFound(new { message = "That escalation was not found or is outside your access." })
                : Conflict(new { message = $"{caseNumber} is {status}; it is no longer waiting for your response." });
        }
        if (stored.Count > 0)
            await _repository.AddCipResponseDocumentsAsync(labId, caseId, stored, user!, HttpContext.Connection.RemoteIpAddress?.ToString(), ct);
        return Ok(new { message = $"Response submitted for {caseNumber}{(stored.Count > 0 ? $" with {stored.Count} attachment(s)" : "")} - your AR team will review it.", status });
    }

    public const int MaxClaimAttachments = 5;
    public const int MaxDocumentDescriptionLength = 500;

    /// <summary>The upload's Document Type dropdown (LRNMaster dbo.ARDocumentTypeMaster, active rows).</summary>
    [HttpGet("document-types")]
    public async Task<ActionResult<IReadOnlyList<ArWorkbenchDocumentType>>> DocumentTypes([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetDocumentTypesAsync(ct));
    }

    /// <summary>
    /// Handoff §8.2 (DEF-13): attach files to a claim - with a follow-up note (followUpId) or on their
    /// own. Each file carries a document type from LRNMaster dbo.ARDocumentTypeMaster (mandatory; its
    /// category is stored as the document category) and optional notes: documents is a JSON array
    /// [{ documentTypeId, description }] in the same order as files; a single documentTypeId applies to
    /// every file without its own. Size and type follow the AttachmentMaxBytes / AttachmentAllowedTypes
    /// settings. AR users only (an agent: their own claims).
    /// </summary>
    [HttpPost("claims/{claimKey:long}/documents")]
    [RequestSizeLimit(120_000_000)]
    public async Task<ActionResult> UploadClaimDocuments([FromRoute] long claimKey, [FromQuery] int labId, [FromForm] int? documentTypeId,
        [FromForm] string? documents, [FromForm] long? followUpId, [FromForm] List<IFormFile>? files,
        [FromServices] IArWorkbenchDocumentStore store, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (ArWorkbenchClientVisibility.IsClientUser(user!) || !(user!.Permissions.EditClaim || user.Permissions.Assign))
            return Forbidden("Only the AR team can attach documents to a claim. Client users attach documents to their escalation responses.");

        List<ArWorkbenchDocumentUploadInfo> details = [];
        if (!string.IsNullOrWhiteSpace(documents))
        {
            try { details = JsonSerializer.Deserialize<List<ArWorkbenchDocumentUploadInfo>>(documents, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? []; }
            catch (JsonException) { return BadRequest(new { message = "The document details could not be read." }); }
        }

        // details[i] belongs to files[i]; empty files are dropped only after pairing.
        var uploads = (files ?? []).Select((f, i) => (File: f,
                TypeId: i < details.Count && details[i].DocumentTypeId is int own ? own : documentTypeId,
                Description: i < details.Count ? details[i].Description?.Trim() : null))
            .Where(u => u.File.Length > 0).ToList();
        if (uploads.Count == 0) return BadRequest(new { message = "Choose at least one file to attach." });
        if (uploads.Count > MaxClaimAttachments) return BadRequest(new { message = $"Attach at most {MaxClaimAttachments} files at a time." });

        var types = await _repository.GetDocumentTypesAsync(ct);
        if (types.Count == 0)
            return BadRequest(new { message = "No document types are set up. Run Database/LRN.ReportsApi/ArWorkbench/LRNMaster/LRNMaster_04_ARDocumentTypeMaster.sql in LRNMaster." });

        var (maxBytes, allowed) = await AttachmentRulesAsync(labId, ct);
        var checkedUploads = new List<(IFormFile File, ArWorkbenchDocumentType Type, string? Description)>();
        foreach (var (f, typeId, description) in uploads)
        {
            var name = Path.GetFileName(f.FileName);
            var chosen = types.FirstOrDefault(t => t.DocumentTypeId == typeId);
            if (chosen is null) return BadRequest(new { message = $"{name}: choose a document type." });
            if ((description?.Length ?? 0) > MaxDocumentDescriptionLength)
                return BadRequest(new { message = $"{name}: the notes must be {MaxDocumentDescriptionLength} characters or fewer." });
            var ext = Path.GetExtension(f.FileName).TrimStart('.').ToLowerInvariant();
            if (!allowed.Contains(ext)) return BadRequest(new { message = $"{name}: file type .{ext} is not allowed ({string.Join(", ", allowed)})." });
            var error = await FileUploadGuard.ValidateArWorkbenchDocumentAsync(f, maxBytes, ct);
            if (error is not null) return BadRequest(new { message = $"{name}: {error}" });
            checkedUploads.Add((f, chosen, string.IsNullOrWhiteSpace(description) ? null : description));
        }

        var stored = new List<ArWorkbenchClaimUpload>();
        try
        {
            foreach (var (f, chosen, description) in checkedUploads)
            {
                await using var s = f.OpenReadStream();
                stored.Add(new ArWorkbenchClaimUpload(Path.GetFileName(f.FileName), f.ContentType,
                    await store.SaveAsync(labId, s, Path.GetExtension(f.FileName), ct), chosen, description));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var s in stored) await store.DeleteAsync(s.Stored.Container, s.Stored.Path, CancellationToken.None);
            _logger.LogError(ex, "AR Workbench attachment storage failed for lab {LabId}", labId);
            return StatusCode(StatusCodes.Status500InternalServerError, new { message = "The attachments could not be stored. Please contact support." });
        }

        var ids = await _repository.AddClaimDocumentsAsync(labId, claimKey, followUpId, stored, user, HttpContext.Connection.RemoteIpAddress?.ToString(), ct);
        if (ids.Count == 0)
        {
            foreach (var s in stored) await store.DeleteAsync(s.Stored.Container, s.Stored.Path, CancellationToken.None);
            return NotFound(new { message = "Claim not found, or the follow-up note is not on this claim." });
        }
        _logger.LogInformation("AR Workbench: {Count} document(s) attached to claim {ClaimKey} (lab {LabId}) by {User}", ids.Count, claimKey, labId, user.UserName);
        var used = stored.Select(s => s.Type.DocumentTypeName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return Ok(new { message = $"{ids.Count} document(s) attached{(used.Count == 1 ? $" as {used[0]}" : "")}.", documentIds = ids });
    }

    /// <summary>The claim's documents (Documents tab). Client users see only CIP-response documents.</summary>
    [HttpGet("claims/{claimKey:long}/documents")]
    public async Task<ActionResult<ArWorkbenchPagedResult<ArWorkbenchDocumentRow>>> ClaimDocuments([FromRoute] long claimKey, [FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.SearchDocumentsAsync(new ArWorkbenchDocumentFilter { LabId = labId, ClaimKey = claimKey, PageSize = 500 }, user!, ct));
    }

    /// <summary>Document Vault (handoff §8.2, DEF-14): search documents by claim / visit, patient and category, within scope.</summary>
    [HttpGet("documents")]
    public async Task<ActionResult<ArWorkbenchPagedResult<ArWorkbenchDocumentRow>>> DocumentVault([FromQuery] ArWorkbenchDocumentFilter filter, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        return Ok(await _repository.SearchDocumentsAsync(filter, user!, ct));
    }

    /// <summary>
    /// Document Vault search with the filter in the body: the search accepts patient names, which must
    /// not end up in a URL (IIS / proxy logs, browser history). GET documents stays for compatibility.
    /// </summary>
    [HttpPost("documents/search")]
    public async Task<ActionResult<ArWorkbenchPagedResult<ArWorkbenchDocumentRow>>> SearchDocuments([FromBody] ArWorkbenchDocumentFilter? filter, CancellationToken ct)
    {
        if (filter is null) return BadRequest(new { message = "The search could not be read." });
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        Response.Headers.CacheControl = "no-store";
        return Ok(await _repository.SearchDocumentsAsync(filter, user!, ct));
    }

    /// <summary>
    /// Download an attachment (scope-checked, logged). Clients reach only CIP responses. A Blob file must
    /// have a clean Defender scan, and the SHA-256 recorded at upload is checked again; every refusal after
    /// the scope check is logged as Blocked. The response is never cached.
    /// </summary>
    [HttpGet("documents/{documentId:long}")]
    public async Task<ActionResult> DownloadDocument([FromRoute] long documentId, [FromQuery] int labId, [FromServices] IArWorkbenchDocumentStore store,
        [FromServices] IOptions<ArWorkbenchDocumentStorageOptions> storageOptions, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var doc = await _repository.GetDocumentForDownloadAsync(labId, documentId, user!, ip, ct);
        if (doc is null) return NotFound(new { message = "Document not found." });
        var (info, container, path, sha256) = doc.Value;
        var options = storageOptions.Value;

        // Quarantined (virus found, lab script 11): never served, and storage is not even asked.
        if (info.ScanStatus == "Malicious")
        {
            await BlockDocumentAsync(labId, documentId, "Quarantined: virus detected", user!, ip, ct);
            return StatusCode(StatusCodes.Status423Locked, new { message = "This document contains a virus and has been quarantined. It cannot be downloaded." });
        }

        var scan = await store.GetScanResultAsync(container, path, ct);
        // The monitor may not have reached it yet: quarantine now, so the list turns red and people are notified.
        if (scan == DocumentScanResult.Malicious && info.ScanStatus == "Pending")
            await _repository.RecordDocumentScanResultAsync(labId, documentId, "Malicious", ct);
        if (scan is not (DocumentScanResult.NotApplicable or DocumentScanResult.Clean) && (options.RequireCleanMalwareScan || scan == DocumentScanResult.Malicious))
        {
            await BlockDocumentAsync(labId, documentId, scan switch
            {
                DocumentScanResult.Pending => "Malware scan pending",
                DocumentScanResult.Malicious => "Malware scan: malicious",
                _ => "Malware scan result unavailable"
            }, user!, ip, ct);
            return scan == DocumentScanResult.Pending
                ? Conflict(new { message = "This document is still being scanned for viruses. Try again in a minute." })
                : scan == DocumentScanResult.Malicious
                    ? StatusCode(StatusCodes.Status423Locked, new { message = "This document contains a virus and has been quarantined. It cannot be downloaded." })
                    : StatusCode(StatusCodes.Status423Locked, new { message = "This document was blocked by the virus scan and cannot be downloaded. Contact support." });
        }

        var stream = await store.OpenReadAsync(container, path, ct);
        if (stream is null) return NotFound(new { message = "The file is no longer in storage." });

        Response.Headers.CacheControl = "no-store, no-cache, must-revalidate, private";
        Response.Headers.Pragma = "no-cache";
        var contentType = string.IsNullOrWhiteSpace(info.ContentType) ? "application/octet-stream" : info.ContentType!;

        if (options.VerifyHashOnDownload && !string.IsNullOrWhiteSpace(sha256) && info.SizeBytes <= options.MaxVerifiedDownloadBytes)
        {
            byte[] bytes;
            await using (stream)
            {
                using var buffer = new MemoryStream((int)Math.Clamp(info.SizeBytes, 0, int.MaxValue));
                await stream.CopyToAsync(buffer, ct);
                bytes = buffer.ToArray();
            }
            var actual = Convert.ToHexString(SHA256.HashData(bytes));
            if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogCritical("AR Workbench integrity check failed (SHA-256 mismatch): document {DocumentId}, lab {LabId}.", documentId, labId);
                await BlockDocumentAsync(labId, documentId, "Integrity check failed (SHA-256 mismatch)", user!, ip, ct);
                return Conflict(new { message = "This document failed an integrity check and cannot be opened. Support has been notified." });
            }
            return File(bytes, contentType, info.FileName);
        }
        return File(stream, contentType, info.FileName);
    }

    // Blocked access-log row for a refused download. False from the repository usually means script 10
    // (LabDatabase/10_ARWB_Document_Blob_HIPAA.sql) has not been run, so the CHECK refuses 'Blocked'.
    private async Task BlockDocumentAsync(int labId, long documentId, string reason, ArWorkbenchUserContext user, string? ip, CancellationToken ct)
    {
        if (!await _repository.LogDocumentAccessAsync(labId, documentId, "Blocked", reason, user, ip, ct))
            _logger.LogError("AR Workbench: could not log Blocked for document {DocumentId} in lab {LabId} ({Reason}). Run LabDatabase/10_ARWB_Document_Blob_HIPAA.sql in that lab database.",
                documentId, labId, reason);
    }

    /// <summary>
    /// Site admins: moves a batch of a lab's 'local' documents to Blob. Each file is re-hashed against the
    /// SHA-256 recorded at upload first; a mismatch or missing file is skipped and reported. dryRun (default)
    /// only checks. The local file is never deleted here - the secure wipe is a separate, signed-off step.
    /// </summary>
    [HttpPost("documents/admin/migrate-to-blob")]
    public async Task<ActionResult> MigrateDocumentsToBlob([FromQuery] int labId, [FromServices] RoutingArWorkbenchDocumentStore store,
        CancellationToken ct, [FromQuery] int batchSize = 200, [FromQuery] bool dryRun = true)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!user!.SiteAdmin) return Forbidden("Only a site administrator can migrate documents.");
        if (store.Blob is null)
            return BadRequest(new { message = "Azure Blob storage is not configured. Set ArWorkbenchDocuments:Provider = AzureBlob and ArWorkbenchDocuments:BlobServiceUri, then restart the API." });

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString();
        var rows = await _repository.GetLocalDocumentsAsync(labId, batchSize, ct);
        int moved = 0, missingOnDisk = 0, hashMismatch = 0, failed = 0;
        var problems = new List<long>();
        foreach (var (documentId, path, sha256) in rows)
        {
            StoredDocument? saved = null;
            try
            {
                await using var local = await store.OpenReadAsync(LocalArWorkbenchDocumentStore.ContainerName, path, ct);
                if (local is null) { missingOnDisk++; problems.Add(documentId); continue; }
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(local, ct));
                if (!string.IsNullOrWhiteSpace(sha256) && !string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
                {
                    hashMismatch++; problems.Add(documentId); continue;
                }
                if (dryRun) { moved++; continue; }

                local.Position = 0;
                saved = await store.Blob.SaveAsync(labId, local, Path.GetExtension(path), ct);
                if (await _repository.MoveDocumentToBlobAsync(labId, documentId, saved, user, ip, ct)) moved++;
                else
                {
                    await store.Blob.DeleteAsync(saved.Container, saved.Path, CancellationToken.None);
                    failed++; problems.Add(documentId);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (saved is not null) await store.Blob.DeleteAsync(saved.Container, saved.Path, CancellationToken.None);
                _logger.LogWarning(ex, "AR Workbench migration: document {DocumentId} in lab {LabId} failed.", documentId, labId);
                failed++; problems.Add(documentId);
            }
        }
        _logger.LogInformation("AR Workbench migration lab {LabId} (dry run {DryRun}) by {User}: examined {Examined}, moved {Moved}, missing {Missing}, hash mismatch {Mismatch}, failed {Failed}.",
            labId, dryRun, user.UserName, rows.Count, moved, missingOnDisk, hashMismatch, failed);
        return Ok(new { labId, dryRun, examined = rows.Count, moved, missingOnDisk, hashMismatch, failed, problemDocumentIds = problems });
    }

    private static readonly string[] CipTemplateHeaders =
        ["Case ID", "Claim ID", "Patient Acct", "DOS", "Rendering Provider", "Payer", "CIP Category", "Required Information", "Request From AR Team", "Response", "Attachment Notes"];

    /// <summary>T065: CSV of the requests awaiting the client's response, to fill the Response column.</summary>
    [HttpGet("client-cip/template")]
    public async Task<ActionResult> ClientCipTemplate([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!CanRespondToCip(user!)) return Forbidden(CipReadOnlyMessage(user!));
        var rows = new List<ArWorkbenchCipCaseRow>();
        for (var page = 1; ; page++)
        {
            var q = await _repository.GetCipQueueAsync(new ArWorkbenchCipFilter { LabId = labId, Status = ["Sent to Client"], Page = page, PageSize = 200, SortBy = "requestedOn" }, user!, clientView: true, ct);
            rows.AddRange(q.Rows.Items);
            if (q.Rows.Items.Count < 200 || rows.Count >= 5000) break;
        }
        var csv = ArWorkbenchCsv.Write(CipTemplateHeaders, rows.Select(r => (IReadOnlyList<string?>)new[]
        {
            r.CaseNumber, r.ClaimID, r.PatientID, r.DateOfService?.ToString("MM/dd/yyyy"), r.ReferringProvider, r.PayerName,
            r.CipCategory, r.RequiredInfo, r.CipComment, string.Empty, string.Empty
        }));
        return File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv", $"EscalationRequests_ResponseTemplate_{DateTime.Now:yyyyMMdd}.csv");
    }

    /// <summary>T065: upload the filled template - every row with a Response answers its open request.</summary>
    [HttpPost("client-cip/template")]
    [RequestSizeLimit(10_000_000)]
    public async Task<ActionResult<ArWorkbenchCipBulkResponseResult>> ClientCipUpload([FromQuery] int labId, [FromForm] DenialCodeMasterImportRequest request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!CanRespondToCip(user!)) return Forbidden(CipReadOnlyMessage(user!));
        var uploadError = await FileUploadGuard.ValidateCsvOrExcelAsync(request.File, 5 * 1024 * 1024, ct);
        if (uploadError != null) return BadRequest(new { message = uploadError });

        string text;
        using (var reader = new StreamReader(request.File!.OpenReadStream(), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            text = await reader.ReadToEndAsync(ct);
        var rows = ArWorkbenchCsv.Parse(text);
        if (rows.Count < 2) return BadRequest(new { message = "That file has no rows." });
        var header = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        int iCase = header.IndexOf("case id"), iResp = header.IndexOf("response"), iNote = header.IndexOf("attachment notes");
        if (iCase < 0 || iResp < 0) return BadRequest(new { message = "That doesn't look like the response template - the Case ID / Response columns are missing." });

        var index = await _repository.GetClientCipIndexAsync(labId, user!, ct);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new ArWorkbenchCipBulkResponseResult();
        foreach (var row in rows.Skip(1))
        {
            string Cell(int i) => i >= 0 && i < row.Count ? row[i].Trim() : string.Empty;
            var caseNumber = Cell(iCase);
            if (caseNumber.Length == 0) continue;
            if (!index.TryGetValue(caseNumber, out var c)) { result.SkippedNotFound++; continue; }
            if (!seen.Add(caseNumber) || c.Status != "Sent to Client") { result.SkippedNotOpen++; continue; }
            var response = Cell(iResp);
            if (response.Length == 0) { result.SkippedBlank++; continue; }
            var notes = Cell(iNote);
            var combined = notes.Length > 0 ? $"{response}\n\nAttachment notes: {notes}" : response;
            if (combined.Length > ArWorkbenchCipRules.NoteMaxLength) { result.Errors.Add($"{caseNumber}: the response is longer than {ArWorkbenchCipRules.NoteMaxLength:N0} characters."); continue; }
            var (outcome, _, _) = await _repository.CipActionAsync(labId, c.CipCaseId, ArWorkbenchCipAction.Respond, combined, user!, null, ct);
            if (outcome == "ok") result.Updated++; else result.SkippedNotOpen++;
        }
        var parts = new List<string> { $"{result.Updated:N0} updated" };
        if (result.SkippedBlank > 0) parts.Add($"{result.SkippedBlank:N0} skipped - no response text");
        if (result.SkippedNotOpen > 0) parts.Add($"{result.SkippedNotOpen:N0} skipped - already responded or not awaiting a response");
        if (result.SkippedNotFound > 0) parts.Add($"{result.SkippedNotFound:N0} skipped - case not found (was the Case ID edited?)");
        if (result.Errors.Count > 0) parts.Add($"{result.Errors.Count:N0} with errors");
        result.Message = string.Join(" · ", parts) + ".";
        return Ok(result);
    }

    private async Task<(long MaxBytes, HashSet<string> Allowed)> AttachmentRulesAsync(int labId, CancellationToken ct)
    {
        var settings = (await _repository.GetMasterDataAsync(labId, ct)).Settings;
        var max = settings.TryGetValue("AttachmentMaxBytes", out var m) && long.TryParse(m, out var mb) && mb > 0 ? mb : 15L * 1024 * 1024;
        var types = settings.TryGetValue("AttachmentAllowedTypes", out var t) && !string.IsNullOrWhiteSpace(t) ? t : "pdf,png,jpg,jpeg,tif,tiff,gif,doc,docx,xls,xlsx,csv,txt";
        return (max, types.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.TrimStart('.').ToLowerInvariant()).ToHashSet());
    }

    private static bool CanRespondToCip(ArWorkbenchUserContext user) => ArWorkbenchCipRules.CanRespond(user);

    private static string CipReadOnlyMessage(ArWorkbenchUserContext user) =>
        user.RoleCode == "viewer" ? "Your access is limited to a provider, so escalation requests are read-only for you." : "Only a client user can respond to an escalation.";

    // Viewers (any scope) see their requests; the API decides who may respond.
    private static bool CanViewClientCip(ArWorkbenchUserContext user) => user.RoleCode == "viewer" || user.SiteAdmin || user.Permissions.ManageSettings;

    private static string CipMessage(ArWorkbenchCipAction action, string caseNumber) => action switch
    {
        ArWorkbenchCipAction.Approve => $"{caseNumber} approved - now visible to the client.",
        ArWorkbenchCipAction.Reject => $"{caseNumber} returned to the AR agent (not sent to the client).",
        ArWorkbenchCipAction.Respond => $"Response submitted for {caseNumber} - your AR team will review it.",
        ArWorkbenchCipAction.ApproveResponse => $"{caseNumber}: response approved - the claim is back with the AR agent.",
        _ => $"{caseNumber} marked insufficient - re-sent to the client (next round)."
    };

    // ==========================================================================================
    // QA Verification Queue - T059 / T060. ARWorkbench.QaDecide (System Administrator, RCM
    // Manager, Team Lead, QA Reviewer). Nobody decides their own note or a claim they hold.
    // ==========================================================================================

    [HttpGet("qa")]
    public async Task<ActionResult<ArWorkbenchQaQueue>> QaQueue([FromQuery] ArWorkbenchQaFilter filter, CancellationToken ct)
    {
        var (user, denied) = await ResolveQaUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        return Ok(await _repository.GetQaQueueAsync(filter, user!, ct));
    }

    [HttpPost("qa/{claimKey:long}/decision")]
    public async Task<ActionResult> QaDecision([FromRoute] long claimKey, [FromQuery] int labId, [FromBody] ArWorkbenchQaDecisionRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveQaUserAsync(labId, ct);
        if (denied is not null) return denied;
        var (decision, error) = ArWorkbenchQaRules.Validate(request, await QaErrorTypesAsync(labId, ct));
        if (decision is null) return BadRequest(new { message = error });

        var (outcome, claimId, esc, wo) = await _repository.DecideQaAsync(labId, claimKey, decision, user!, null, ct);
        return outcome switch
        {
            "notfound" => NotFound(new { message = "Claim not found." }),
            "notawaiting" => Conflict(new { message = $"Claim {claimId} has no note waiting for QA (it may have just been decided). Reload." }),
            "ownwork" => Conflict(new { message = "Business rule: you cannot QA your own work (you wrote this note or hold the claim)." }),
            _ => Ok(new
            {
                message = decision.Approve
                    ? $"QA approved {claimId}: claim Completed." + (esc ? " The CIP escalation is now Pending Approval." : "") + (wo ? " The write-off is approved; post it in the PMS." : "")
                    : $"QA rejected {claimId}: returned to the same agent under QA Rejected."
            })
        };
    }

    /// <summary>Approve Selected: each claim on its own; own work and already-decided claims are skipped and counted.</summary>
    [HttpPost("qa/bulk-approve")]
    public async Task<ActionResult<ArWorkbenchQaBulkResult>> QaBulkApprove([FromQuery] int labId, [FromBody] ArWorkbenchQaBulkApproveRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveQaUserAsync(labId, ct);
        if (denied is not null) return denied;
        var keys = (request?.ClaimKeys ?? []).Where(k => k > 0).Distinct().ToList();
        if (keys.Count == 0) return BadRequest(new { message = "Select the claims to approve." });
        if (keys.Count > 1000) return BadRequest(new { message = "Approve at most 1,000 claims at a time." });
        var note = string.IsNullOrWhiteSpace(request!.Note) ? null : request.Note.Trim();
        if (note is { Length: > ArWorkbenchQaRules.NoteMaxLength }) return BadRequest(new { message = "The note is too long." });

        var batch = Guid.NewGuid();
        var result = new ArWorkbenchQaBulkResult();
        foreach (var key in keys)
        {
            var (outcome, _, esc, wo) = await _repository.DecideQaAsync(labId, key, new ArWorkbenchQaDecision(true, null, note, null), user!, batch, ct);
            switch (outcome)
            {
                case "ok": result.Approved++; if (esc) result.EscalationsReleased++; if (wo) result.WriteOffsApproved++; break;
                case "ownwork": result.SkippedOwnWork++; break;
                case "notawaiting": result.SkippedNotAwaiting++; break;
                default: result.SkippedNotFound++; break;
            }
        }
        var parts = new List<string> { $"{result.Approved:N0} approved" };
        if (result.EscalationsReleased > 0) parts.Add($"{result.EscalationsReleased:N0} CIP escalation(s) now Pending Approval");
        if (result.WriteOffsApproved > 0) parts.Add($"{result.WriteOffsApproved:N0} write-off(s) approved");
        if (result.SkippedOwnWork > 0) parts.Add($"{result.SkippedOwnWork:N0} skipped - your own work");
        if (result.SkippedNotAwaiting > 0) parts.Add($"{result.SkippedNotAwaiting:N0} skipped - already decided");
        if (result.SkippedNotFound > 0) parts.Add($"{result.SkippedNotFound:N0} not found");
        result.Message = string.Join(" · ", parts) + ".";
        _logger.LogInformation("AR Workbench QA bulk approve lab {LabId} by {User}: {Message}", labId, user!.UserName, result.Message);
        return Ok(result);
    }

    private async Task<(ArWorkbenchUserContext? User, ActionResult? Denied)> ResolveQaUserAsync(int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return (null, denied);
        if (!user!.Permissions.QaDecide)
            return (null, Forbidden("Only a QA Reviewer, Team Lead, RCM Manager or System Administrator can use the QA Verification Queue."));
        return (user, null);
    }

    // ==========================================================================================
    // Status Change Verification. The claim sync moves an assigned, not-completed claim whose
    // master-file claim status changed to 'Pending Verification' under an RCM Manager of the lab;
    // an RCM Manager or System Administrator decides it here.
    // ==========================================================================================

    [HttpGet("status-verification")]
    public async Task<ActionResult<ArWorkbenchStatusVerificationQueue>> StatusVerificationQueue([FromQuery] ArWorkbenchStatusVerificationFilter filter, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an RCM Manager or System Administrator can open Status Change Verification.");
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        return Ok(await _repository.GetStatusVerificationQueueAsync(filter, user!, ct));
    }

    [HttpPost("status-verification/resolve")]
    public async Task<ActionResult<ArWorkbenchStatusVerificationResolveResult>> ResolveStatusVerification([FromQuery] int labId, [FromBody] ArWorkbenchStatusVerificationResolve? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an RCM Manager or System Administrator can decide status change verifications.");

        var action = ArWorkbenchStatusVerificationActions.Normalize(request?.Action);
        if (action is null) return BadRequest(new { message = "Choose Return to Agent, Release to Unassigned or Complete." });
        var keys = (request!.ClaimKeys ?? []).Where(k => k > 0).Distinct().ToList();
        if (keys.Count == 0) return BadRequest(new { message = "Select the claims to verify." });
        if (keys.Count > 1000) return BadRequest(new { message = "Verify at most 1,000 claims at a time." });
        var note = request.Note?.Trim();
        if (string.IsNullOrEmpty(note)) return BadRequest(new { message = "Add a verification note: it is recorded on the claim and sent to the agent." });
        if (note.Length > 2000) return BadRequest(new { message = "The note must be 2,000 characters or fewer." });

        var result = await _repository.ResolveStatusVerificationAsync(labId, keys, action, note, user!, ct);
        _logger.LogInformation("AR Workbench status verification lab {LabId} by {User}: {Action} {Message}", labId, user!.UserName, action, result.Message);
        return Ok(result);
    }

    // ==========================================================================================
    // Notifications (top bar bell): ARWB_Notification rows addressed to the caller or their role.
    // ==========================================================================================

    [HttpGet("notifications")]
    public async Task<ActionResult<ArWorkbenchNotificationList>> Notifications([FromQuery] int labId, [FromQuery] bool unreadOnly, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetNotificationsAsync(labId, user!, unreadOnly, ct));
    }

    [HttpPost("notifications/read")]
    public async Task<ActionResult> MarkNotificationsRead([FromQuery] int labId, [FromBody] ArWorkbenchNotificationReadRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var marked = await _repository.MarkNotificationsReadAsync(labId, request?.NotificationIds ?? [], request?.All == true, user!, ct);
        return Ok(new { marked });
    }

    private async Task<IReadOnlyCollection<string>> QaErrorTypesAsync(int labId, CancellationToken ct)
    {
        var lists = (await _repository.GetMasterDataAsync(labId, ct)).Lists;
        return lists.TryGetValue("QA_ERROR_TYPE", out var list) && list.Count > 0
            ? list
            : ["Incomplete Documentation", "Incorrect Denial Category", "Missed Follow-Up", "Financial Update Error", "Other"];
    }

    // ==========================================================================================
    // Bulk Update (Excel) - T030. Template (pre-filled with the page's claims, the selection, or
    // blank) with dropdowns, then an upload that runs as a background job (the Denial Workflow's
    // upload job runner) and returns a per-row result with a downloadable log.
    // Assign To needs ARWorkbench.Assign; the follow-up columns need ARWorkbench.EditClaim.
    // ==========================================================================================

    [HttpPost("bulk-update/template")]
    public async Task<ActionResult> BulkUpdateTemplate([FromQuery] int labId, [FromBody] ArWorkbenchBulkTemplateRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!user!.Permissions.Assign && !user.Permissions.EditClaim)
            return Forbidden("Your role cannot assign claims or log follow-up notes.");

        var mode = (request?.Mode ?? "filtered").Trim().ToLowerInvariant();
        var claims = new List<ArWorkbenchClaimRow>();
        if (mode != "blank")
        {
            var filter = request?.Filter ?? new ArWorkbenchClaimFilter();
            filter.LabId = labId;
            if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
            HashSet<long>? wanted = null;
            if (mode == "selected")
            {
                wanted = (request?.ClaimKeys ?? []).Where(k => k > 0).ToHashSet();
                if (wanted.Count == 0) return BadRequest(new { message = "Select the claims to put in the template." });
                if (wanted.Count > ArWorkbenchBulkUpdate.MaxRows) return BadRequest(new { message = $"Select at most {ArWorkbenchBulkUpdate.MaxRows:N0} claims." });
                filter = new ArWorkbenchClaimFilter { LabId = labId, SortBy = filter.SortBy, SortDesc = filter.SortDesc };
                filter.ClaimKeys = wanted.ToList();
            }
            filter.PageSize = 500;
            for (filter.Page = 1; claims.Count < ArWorkbenchBulkUpdate.MaxRows; filter.Page++)
            {
                var page = await _repository.GetClaimsAsync(filter, user, ct);
                claims.AddRange(page.Items);
                if (page.Items.Count < filter.PageSize) break;
            }
            if (claims.Count > ArWorkbenchBulkUpdate.MaxRows) claims.RemoveRange(ArWorkbenchBulkUpdate.MaxRows, claims.Count - ArWorkbenchBulkUpdate.MaxRows);
        }

        var states = await _repository.GetBulkClaimStatesAsync(labId, claims.Select(c => c.ClaimID).ToList(), user, ct);
        var versions = states.Values.ToDictionary(s => s.ClaimKey, s => s.Version);
        var lists = (await _repository.GetMasterDataAsync(labId, ct)).Lists;
        var agents = user.Permissions.Assign ? await _repository.GetAgentsAsync(labId, ct) : [];
        var labName = LabsFromToken().FirstOrDefault(l => l.LabId == labId)?.LabName ?? $"Lab {labId}";
        var bytes = ArWorkbenchBulkUpdate.BuildTemplate(claims, versions, lists, agents,
            $"AR WORKBENCH - BULK UPDATE — {labName} — {claims.Count:N0} claim(s) — downloaded {DateTime.Now:MM/dd/yyyy HH:mm} by {user.UserName}");
        return File(bytes, XlsxContentType, $"ARWorkbench_BulkUpdate_{DateTime.Now:yyyyMMdd_HHmm}.xlsx");
    }

    [HttpPost("bulk-update")]
    [RequestSizeLimit(30_000_000)]
    public async Task<ActionResult<ClaimUploadStartResponse>> BulkUpdateUpload([FromQuery] int labId, [FromForm] DenialCodeMasterImportRequest request,
        [FromServices] IDenialWorkflowUploadJobService jobs, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!user!.Permissions.Assign && !user.Permissions.EditClaim)
            return Forbidden("Your role cannot assign claims or log follow-up notes.");
        var uploadError = await FileUploadGuard.ValidateExcelAsync(request.File, 25 * 1024 * 1024, ct);
        if (uploadError != null) return BadRequest(new { message = uploadError });

        List<ArWorkbenchBulkRow>? rows;
        string? parseError;
        await using (var stream = request.File!.OpenReadStream())
            (rows, parseError) = ArWorkbenchBulkUpdate.Parse(stream);
        if (rows is null) return BadRequest(new { message = parseError });
        if (rows.Count == 0) return BadRequest(new { message = "The file has no rows to update." });

        var fileName = $"AR Workbench bulk update · {request.File.FileName}";
        _logger.LogInformation("AR Workbench bulk update upload by {User} for lab {LabId}: {File}, {Rows} rows", user.UserName, labId, request.File.FileName, rows.Count);
        var start = jobs.StartUpload(labId, fileName, rows.Count, user.UserName,
            (services, token) => ArWorkbenchBulkUpdate.ProcessAsync(services.GetRequiredService<IArWorkbenchRepository>(), labId, rows, user, token));
        return Ok(start);
    }

    [HttpGet("bulk-update/jobs/{jobId}")]
    public async Task<ActionResult<ClaimUploadStatusResponse>> BulkUpdateStatus([FromRoute] string jobId, [FromQuery] int labId,
        [FromServices] IDenialWorkflowUploadJobService jobs, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var status = jobs.GetStatus(jobId, user!.UserName);
        if (status is null) return NotFound(new { message = "That upload is no longer available." });
        status.DownloadUrl = null;      // the workbench downloads the log from bulk-update/jobs/{id}/log
        return Ok(status);
    }

    [HttpGet("bulk-update/jobs/{jobId}/log")]
    public async Task<ActionResult> BulkUpdateLog([FromRoute] string jobId, [FromQuery] int labId,
        [FromServices] IDenialWorkflowUploadJobService jobs, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var log = jobs.GetLogFile(jobId, user!.UserName);
        if (log is null) return NotFound(new { message = "The result log is no longer available." });
        return PhysicalFile(log.FilePath, log.ContentType, log.FileName.Replace("UploadLog_", "ARWorkbench_BulkUpdateLog_"));
    }

    // ==========================================================================================
    // Denial Code Descriptions - the central Denial Code Master (LRNMaster dbo.ARWB_DenialCodeMaster).
    // It serves every lab, so like the Super Master only an administrator maintains it. "Apply
    // Non-Collectible codes" changes one lab and needs ManageSettings there.
    // ==========================================================================================

    [HttpGet("code-master")]
    public async Task<ActionResult<ArWorkbenchCodeMasterData>> CodeMaster([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var (installed, rows) = await _repository.GetCodeMasterAsync(ct);
        return Ok(new ArWorkbenchCodeMasterData { Installed = installed, Rows = rows.ToList(), Options = await CodeMasterOptionsAsync(labId, rows, ct) });
    }

    [HttpPost("code-master")]
    public Task<ActionResult> AddCodeMasterRow([FromQuery] int labId, [FromBody] ArWorkbenchCodeMasterSaveRequest? request, CancellationToken ct)
        => SaveCodeMasterRow(labId, request, isNew: true, ct);

    [HttpPut("code-master")]
    public Task<ActionResult> UpdateCodeMasterRow([FromQuery] int labId, [FromBody] ArWorkbenchCodeMasterSaveRequest? request, CancellationToken ct)
        => SaveCodeMasterRow(labId, request, isNew: false, ct);

    private async Task<ActionResult> SaveCodeMasterRow(int labId, ArWorkbenchCodeMasterSaveRequest? request, bool isNew, CancellationToken ct)
    {
        var (user, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var (row, error) = ArWorkbenchCodeMasterRules.Validate(request);
        if (row is null) return BadRequest(new { message = error });
        return ToResult(await _repository.SaveCodeMasterRowAsync(row, isNew, user!.UserName, ct));
    }

    [HttpDelete("code-master")]
    public async Task<ActionResult> DeleteCodeMasterRow([FromQuery] int labId, [FromQuery] string? code, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var normalized = ArWorkbenchMasterRules.NormalizeDenialCode(code);
        if (normalized is null) return BadRequest(new { message = "Denial Code is required." });
        return ToResult(await _repository.DeleteCodeMasterRowAsync(normalized, ct));
    }

    /// <summary>
    /// Imports the business workbook as it is (any sheet with a "Denial Code" header; a
    /// "Non-collectible" sheet is the complete non-collectible list) or this screen's export.
    /// Nothing is written when any row has an error.
    /// </summary>
    [HttpPost("code-master/import")]
    [RequestSizeLimit(30_000_000)]
    public async Task<ActionResult<ArWorkbenchCodeMasterImportResult>> ImportCodeMaster([FromQuery] int labId, [FromForm] DenialCodeMasterImportRequest request, CancellationToken ct)
    {
        var (user, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var uploadError = await FileUploadGuard.ValidateExcelAsync(request.File, 25 * 1024 * 1024, ct);
        if (uploadError != null) return BadRequest(new { message = uploadError });

        ArWorkbenchCodeMasterParsed? parsed;
        string? parseError;
        await using (var stream = request.File!.OpenReadStream())
            (parsed, parseError) = ArWorkbenchCodeMasterExcel.Parse(stream);
        if (parsed is null) return BadRequest(new { message = parseError });

        var (installed, rows) = await _repository.GetCodeMasterAsync(ct);
        if (!installed) return BadRequest(new { message = "The Denial Code master is not installed. Run Database/LRN.ReportsApi/ArWorkbench/LRNMaster/LRNMaster_02_ARWB_DenialCodeMaster.sql in LRNMaster." });

        var options = await CodeMasterOptionsAsync(labId, rows, ct);
        var merge = ArWorkbenchCodeMasterRules.Merge(rows.ToDictionary(r => r.DenialCode, StringComparer.OrdinalIgnoreCase), parsed, options);
        var result = new ArWorkbenchCodeMasterImportResult
        {
            RowsRead = merge.RowsRead, Inserted = merge.Inserts.Count, Updated = merge.Updates.Count, Unchanged = merge.Unchanged,
            NonCollectibleCodes = merge.NonCollectibleCodes, Errors = merge.Errors.Take(200).ToList(), Warnings = merge.Warnings.Take(200).ToList()
        };
        if (merge.Errors.Count > 0)
        {
            result.Inserted = result.Updated = 0;
            result.Message = $"Nothing was imported: {merge.Errors.Count} row(s) have errors. Fix them and import again.";
            return BadRequest(result);
        }

        var saved = await _repository.ApplyCodeMasterImportAsync(merge, user!.UserName, ct);
        if (saved.Status != ArWorkbenchSaveStatus.Ok) return ToResult(saved);
        _logger.LogInformation("AR Workbench code master import by {User}: {File}, {Inserted} added, {Updated} updated", user.UserName, request.File.FileName, result.Inserted, result.Updated);
        result.Message = $"{result.Inserted:N0} code(s) added, {result.Updated:N0} updated, {result.Unchanged:N0} unchanged."
            + (parsed.NonCollectibleCodes is not null ? $" Non-collectible list set to {merge.NonCollectibleCodes:N0} code(s) - use Apply to Lab to route claims." : "");
        return Ok(result);
    }

    [HttpGet("code-master/export")]
    public async Task<ActionResult> ExportCodeMaster([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var (_, rows) = await _repository.GetCodeMasterAsync(ct);
        return File(ArWorkbenchCodeMasterExcel.Build(rows, await CodeMasterOptionsAsync(labId, rows, ct)), XlsxContentType, "ARWorkbench_DenialCodeDescriptions.xlsx");
    }

    [HttpGet("code-master/template")]
    public async Task<ActionResult> CodeMasterTemplate([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var (_, rows) = await _repository.GetCodeMasterAsync(ct);
        return File(ArWorkbenchCodeMasterExcel.Build([], await CodeMasterOptionsAsync(labId, rows, ct)), XlsxContentType, "ARWorkbench_DenialCodeDescriptions_Template.xlsx");
    }

    /// <summary>Preview: how this lab's Non-Collectible list differs from the master.</summary>
    [HttpGet("code-master/non-collectible-sync")]
    public async Task<ActionResult<ArWorkbenchNonCollectibleSync>> NonCollectibleSyncPreview([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await PlanNonCollectibleSyncAsync(labId, ct));
    }

    [HttpPost("code-master/non-collectible-sync")]
    public async Task<ActionResult<ArWorkbenchNonCollectibleSync>> ApplyNonCollectibleSync([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        var plan = await PlanNonCollectibleSyncAsync(labId, ct);
        if (plan.MasterCodes.Count == 0)
            return BadRequest(new { message = "The Denial Code master has no active Non-Collectible codes; applying it would empty this lab's list." });

        (plan.ClaimsRecalculated, plan.ClaimsWithNonCollectibleDenial) =
            await _repository.ApplyNonCollectibleCodesAsync(labId, plan.ToAdd, plan.ToDeactivate, user!.UserName, ct);
        _logger.LogInformation("AR Workbench non-collectible sync lab {LabId} by {User}: +{Add} -{Off}", labId, user.UserName, plan.ToAdd.Count, plan.ToDeactivate.Count);
        plan.Message = $"Non-Collectible list updated ({plan.ToAdd.Count} added, {plan.ToDeactivate.Count} switched off). "
            + $"{plan.ClaimsRecalculated:N0} claims recalculated; {plan.ClaimsWithNonCollectibleDenial:N0} have a non-collectible denial.";
        return Ok(plan);
    }

    private async Task<ArWorkbenchNonCollectibleSync> PlanNonCollectibleSyncAsync(int labId, CancellationToken ct)
    {
        var (_, rows) = await _repository.GetCodeMasterAsync(ct);
        var masterCodes = rows.Where(r => r.IsActive && r.IsNonCollectible).Select(r => r.DenialCode).ToList();
        var labCodes = await _repository.GetLabNonCollectibleCodesAsync(labId, ct);
        var (toAdd, toDeactivate, unchanged) = ArWorkbenchCodeMasterRules.PlanNonCollectibleSync(masterCodes, labCodes);
        return new ArWorkbenchNonCollectibleSync
        {
            MasterCodes = masterCodes.OrderBy(ArWorkbenchCodeMasterRules.SortKey, StringComparer.Ordinal).ToList(),
            ToAdd = toAdd, ToDeactivate = toDeactivate, Unchanged = unchanged
        };
    }

    /// <summary>Dropdowns: Denial Mapper lists (active values) and Action Categories in use plus the lab's Denial Root Causes.</summary>
    private async Task<ArWorkbenchCodeMasterOptions> CodeMasterOptionsAsync(int labId, IReadOnlyList<ArWorkbenchCodeMasterRow> rows, CancellationToken ct)
    {
        var mapper = await _mapperMasters.GetAllAsync(ct);
        List<string> Active(string type) => mapper.Lists.FirstOrDefault(l => string.Equals(l.Type, type, StringComparison.OrdinalIgnoreCase))?
            .Values.Where(v => v.IsActive).OrderBy(v => v.SortOrder).ThenBy(v => v.Value).Select(v => v.Value).ToList() ?? [];

        var masterData = await _repository.GetMasterDataAsync(labId, ct);
        var rootCauses = masterData.Lists.TryGetValue("DENIAL_ROOT_CAUSE", out var rc) ? rc : [];
        var actions = rows.Select(r => r.ActionCategory).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!)
            .Concat(rootCauses).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToList();
        return new ArWorkbenchCodeMasterOptions
        {
            ActionCategories = actions,
            DenialClassifications = Active("DenialClassification"),
            CoverageStatuses = Active("CoverageStatus"),
            ICDComplianceStatuses = Active("ICDComplianceStatus"),
            DenialValidities = Active("DenialValidity")
        };
    }

    /// <summary>The master rows for a claim's primary and line-level codes (normalized). Never fails the claim view.</summary>
    private async Task<IReadOnlyList<ArWorkbenchCodeMasterRow>> CodeMasterInfoForClaimAsync(ArWorkbenchClaimDetail detail, CancellationToken ct)
    {
        var codes = new List<string>();
        if (detail.Claim.TryGetValue("PrimaryDenialCode", out var primary) && primary is string p) codes.Add(p);
        if (detail.Claim.TryGetValue("LineDenialCodes", out var lineCodes) && lineCodes is string l)
            codes.AddRange(l.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var normalized = codes.Select(ArWorkbenchMasterRules.NormalizeDenialCode).Where(c => c is not null).Select(c => c!).ToList();
        try
        {
            return await _repository.GetCodeMasterInfoAsync(normalized, ct);
        }
        catch (Exception ex) when (ex is Microsoft.Data.SqlClient.SqlException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "AR Workbench: Denial Code master lookup failed; the claim view shows the claim without it.");
            return [];
        }
    }

    // ==========================================================================================
    // Automatic Adjustment (non-collectible / auto-adjust denials) - run by a System
    // Administrator, RCM Manager or Team Lead (ARWorkbench.Assign), as in the mockup's Work Queue.
    // ==========================================================================================

    private const int MaxAdjustmentKeys = 5000;

    /// <summary>The confirmation figures: how many claims and how much would be adjusted.</summary>
    [HttpPost("auto-adjustments/preview")]
    public Task<ActionResult<ArWorkbenchAdjustmentResult>> PreviewAutoAdjustments([FromQuery] int labId, [FromBody] ArWorkbenchAdjustmentRequest? request, CancellationToken ct)
        => RunAutoAdjustments(labId, request, previewOnly: true, ct);

    /// <summary>Single (one claim key), selected, or every eligible claim (no keys).</summary>
    [HttpPost("auto-adjustments/process")]
    public Task<ActionResult<ArWorkbenchAdjustmentResult>> ProcessAutoAdjustments([FromQuery] int labId, [FromBody] ArWorkbenchAdjustmentRequest? request, CancellationToken ct)
        => RunAutoAdjustments(labId, request, previewOnly: false, ct);

    private async Task<ActionResult<ArWorkbenchAdjustmentResult>> RunAutoAdjustments(int labId, ArWorkbenchAdjustmentRequest? request, bool previewOnly, CancellationToken ct)
    {
        var (user, denied) = await ResolveAssignerAsync(labId, ct);
        if (denied is not null) return denied;
        var keys = request?.ClaimKeys?.Where(k => k > 0).Distinct().ToList();
        if (keys is { Count: 0 }) return BadRequest(new { message = "Select the claims to adjust, or send none to adjust every eligible claim." });
        if (keys is { Count: > MaxAdjustmentKeys }) return BadRequest(new { message = $"Adjust at most {MaxAdjustmentKeys:N0} selected claims at a time." });

        var result = await _repository.ProcessAutoAdjustmentsAsync(labId, keys, previewOnly, user!, ct);
        if (!previewOnly)
        {
            _logger.LogInformation("AR Workbench auto-adjustment: lab {LabId}, {Count} claims, {Amount} by {User}", labId, result.ClaimCount, result.TotalAmount, user!.UserName);
            result.Message = result.ClaimCount == 0
                ? "No eligible claims to adjust."
                : $"{result.ClaimCount:N0} claim(s) totaling ${result.TotalAmount.ToString("N2", System.Globalization.CultureInfo.InvariantCulture)} automatically adjusted and moved to Auto Adjustments. Post the adjustments in the PMS, then Mark as Posted.";
        }
        return Ok(result);
    }

    [HttpPost("auto-adjustments/mark-posted")]
    public async Task<ActionResult> MarkAdjustmentsPosted([FromQuery] int labId, [FromBody] ArWorkbenchAdjustmentRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var keys = request?.ClaimKeys?.Where(k => k > 0).Distinct().ToList() ?? [];
        if (keys.Count == 0) return BadRequest(new { message = "Select the claims whose adjustment was posted." });
        if (keys.Count > MaxAdjustmentKeys) return BadRequest(new { message = $"Mark at most {MaxAdjustmentKeys:N0} claims at a time." });

        // Team Lead / RCM Manager / Administrator post anything pending. The AR Agent posts the approved
        // write-offs assigned to them (handoff §8.3, DEF-17); system auto-adjustments stay with the leads.
        if (!user!.Permissions.Assign)
        {
            if (!user.Permissions.EditClaim)
                return Forbidden("Only the assigned AR agent, a Team Lead, RCM Manager or System Administrator can mark an adjustment as posted.");
            keys = (await _repository.GetAgentPostableWriteOffsAsync(labId, keys, user.UserName, ct)).ToList();
            if (keys.Count == 0)
                return Forbidden("You can mark as posted only the approved write-offs assigned to you. System auto-adjustments are posted by a Team Lead or RCM Manager.");
        }

        var posted = await _repository.MarkAdjustmentsPostedAsync(labId, keys, user!, ct);
        var skipped = keys.Count - posted;
        return Ok(new
        {
            postedClaims = posted,
            message = posted == 0
                ? "None of the selected claims has an adjustment waiting to be posted."
                : $"{posted:N0} claim(s) marked as posted in the PMS.{(skipped > 0 ? $" {skipped:N0} skipped (no adjustment pending)." : "")}"
        });
    }

    // ==========================================================================================
    // User Management - ARWorkbench.ManageUsers. Super Admin manages every lab; an AR Workbench
    // System Administrator (or Lab Admin) manages the labs assigned to them in dbo.UserLabs.
    // ==========================================================================================

    [HttpGet("users")]
    public async Task<ActionResult<ArWorkbenchUserManagement>> Users([FromQuery] int labId, CancellationToken ct)
    {
        var (manager, denied) = await ResolveUserManagerAsync(labId, ct);
        if (denied is not null) return denied;
        var users = (await _repository.GetManagedUsersAsync(manager!.User.LabUserId, manager.AllLabs, manager.Labs, ct)).ToList();
        var invites = await _userMail.GetInviteStatusesAsync(users.Select(u => u.LabUserId).ToList(), ct);
        foreach (var u in users) u.Invite = invites.GetValueOrDefault(u.LabUserId);
        return Ok(new ArWorkbenchUserManagement
        {
            Users = users,
            Labs = manager.Labs.ToList(),
            Roles = (await _repository.GetAssignableRolesAsync(ct)).ToList(),
            Managers = ManagerOptions(users),
            Teams = users.Select(u => u.TeamName).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList(),
            AllLabs = manager.AllLabs,
            CanSetPasswords = CanSetPasswords(manager)
        });
    }

    /// <summary>T054 access picker: the clinics or referring providers on one lab's claims.</summary>
    [HttpGet("users/scope-options")]
    public async Task<ActionResult<IReadOnlyList<string>>> UserScopeOptions([FromQuery] int labId, [FromQuery] int targetLabId, [FromQuery] string? level, CancellationToken ct)
    {
        var (manager, denied) = await ResolveUserManagerAsync(labId, ct);
        if (denied is not null) return denied;
        if (!manager!.LabIds.Contains(targetLabId)) return Forbidden("You can only set access for labs you manage.");
        var lvl = string.Equals(level, "provider", StringComparison.OrdinalIgnoreCase) ? "provider" : "clinic";
        try
        {
            return Ok(await _repository.GetScopeOptionsAsync(targetLabId, lvl, ct));
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = $"That lab has no AR Workbench claims to choose from yet ({ex.Message})" });
        }
    }

    // Managers: active AR Workbench System Administrators, RCM Managers and Team Leads the caller can see.
    private static List<ArWorkbenchManagerOption> ManagerOptions(IEnumerable<ArWorkbenchManagedUser> users) => users
        .Where(u => u.IsActive && u.Roles.Any(r => ArWorkbenchUserRules.ManagerRoleLabels.Contains(r.Label, StringComparer.OrdinalIgnoreCase)))
        .Select(u => new ArWorkbenchManagerOption { LabUserId = u.LabUserId, UserName = u.UserName, Label = $"{u.UserName} ({string.Join(", ", u.Roles.Select(r => r.Label))})" })
        .OrderBy(m => m.UserName, StringComparer.OrdinalIgnoreCase).ToList();

    private async Task<(ArWorkbenchUserProfile? Profile, string? Error)> ValidateUserProfileAsync(UserManager manager, int roleId, IReadOnlyList<int> labIds,
        IReadOnlyList<ArWorkbenchUserScopeValue>? scopes, int? managerUserId, string? teamName, int? targetLabUserId, CancellationToken ct)
    {
        var roleScope = (await _repository.GetAssignableRolesAsync(ct)).FirstOrDefault(r => r.RoleId == roleId)?.Scope;
        var choices = new Dictionary<int, IReadOnlyList<string>>();
        if (roleScope is not null)
        {
            foreach (var lab in labIds)
            {
                try { choices[lab] = await _repository.GetScopeOptionsAsync(lab, roleScope, ct); }
                catch (InvalidOperationException) { return (null, $"Lab {manager.Labs.FirstOrDefault(l => l.LabId == lab)?.LabName ?? lab.ToString()} has no AR Workbench claims yet, so a clinic / provider cannot be chosen there."); }
            }
        }
        var allowedManagers = ManagerOptions(await _repository.GetManagedUsersAsync(manager.User.LabUserId, manager.AllLabs, manager.Labs, ct)).Select(m => m.LabUserId).ToHashSet();
        return ArWorkbenchUserRules.ValidateProfile(roleScope, labIds, scopes, choices, managerUserId, allowedManagers, targetLabUserId, teamName);
    }

    [HttpPost("users")]
    public async Task<ActionResult> CreateUser([FromQuery] int labId, [FromBody] ArWorkbenchCreateUserRequest? request, CancellationToken ct)
    {
        var (manager, denied) = await ResolveUserManagerAsync(labId, ct);
        if (denied is not null) return denied;
        if (request is null) return BadRequest(new { message = "Send the user to create." });

        // Two kinds of account, and the username is always the email address (unique across every
        // LRN user): Microsoft = a Lab Revenue Navigator address, signs in with Microsoft + MFA, no
        // password and no invitation; External = any other address, gets the invitation (one-time
        // password + link to create a password) and an emailed sign-in code on every sign-in.
        var configuration = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var accountType = ArWorkbenchUserRules.NormalizeAccountType(request.AccountType);
        var (email, emailError) = ArWorkbenchUserRules.ValidateAccountEmail(accountType, request.Email,
            ArWorkbenchUserRules.OrganizationDomains(configuration));
        if (email is null) return BadRequest(new { message = emailError });
        var microsoft = accountType == ArWorkbenchUserRules.MicrosoftAccount;
        var userName = email;
        var roleError = await ValidateAssignableRoleAsync(request.RoleId, ct);
        if (roleError is not null) return BadRequest(new { message = roleError });
        var (labIds, labError) = ArWorkbenchUserRules.ValidateLabs(request.LabIds, manager!.LabIds);
        if (labIds is null) return BadRequest(new { message = labError });
        var (profile, profileError) = await ValidateUserProfileAsync(manager, request.RoleId!.Value, labIds, request.Scopes, request.ManagerUserId, request.TeamName, null, ct);
        if (profile is null) return BadRequest(new { message = profileError });

        var (result, id) = await _repository.CreateWorkbenchUserAsync(userName, null, email, microsoft,
            request.RoleId!.Value, labIds, profile, manager.LabIds, manager.User.UserName, ct);
        if (result.Status != ArWorkbenchSaveStatus.Ok || id is null) return ToResult(result);
        _logger.LogInformation("AR Workbench {Kind} user {NewUser} (LabUserID {Id}) created by {Admin} for labs {Labs}",
            microsoft ? "Microsoft" : "external", userName, id, manager.User.UserName, string.Join(",", labIds));

        if (microsoft)
        {
            return Ok(new
            {
                message = $"User '{userName}' created. They sign in with \"Sign in with Microsoft\" using {email} (MFA); no password or invitation is needed.",
                labUserId = id,
                emailSent = (bool?)null
            });
        }

        var (sent, mailError) = await SendInviteAsync(manager, id.Value, userName, isResend: false, ct);
        return Ok(new
        {
            message = sent
                ? $"User '{userName}' created. An invitation with a one-time password was emailed to {email}."
                : $"User '{userName}' created, but the invitation email could not be sent ({mailError}). Use Resend invitation once mail is working.",
            labUserId = id,
            emailSent = sent
        });
    }

    // The shared LRN Metrics / AR Workbench invitation (Services/UserMail).
    private async Task<(bool Sent, string? Error)> SendInviteAsync(UserManager manager, int labUserId, string userName, bool isResend, CancellationToken ct)
    {
        try
        {
            return await _invitations.SendInvitationAsync(labUserId, UserMailApplications.ArWorkbench, manager.User.UserName, isResend, ct);
        }
        catch (SqlException ex)
        {
            _logger.LogError(ex, "AR Workbench invitation for {User} failed in SQL.", userName);
            return (false, "the invitation tables are missing - run Database/LRN.ReportsApi/UserMail_Setup.sql");
        }
    }

    // ---- Sent emails for the users this admin manages (most recent first) ------------------------

    [HttpGet("users/emails")]
    public async Task<ActionResult<UserEmailLogPage>> UserEmails([FromQuery] int labId, [FromQuery] UserEmailLogQuery query, CancellationToken ct)
    {
        var (manager, denied) = await ResolveUserManagerAsync(labId, ct);
        if (denied is not null) return denied;
        // A Super Admin sees every email; a lab-scoped admin only those of users in their labs.
        return Ok(await _userMail.GetEmailLogAsync(query, manager!.AllLabs ? null : manager.LabIds, ct));
    }

    [HttpGet("users/emails/{emailLogId:long}")]
    public async Task<ActionResult<UserEmailDetail>> UserEmail([FromRoute] long emailLogId, [FromQuery] int labId, CancellationToken ct)
    {
        var (manager, denied) = await ResolveUserManagerAsync(labId, ct);
        if (denied is not null) return denied;
        var email = await _userMail.GetEmailAsync(emailLogId, manager!.AllLabs ? null : manager.LabIds, ct);
        return email is null ? NotFound(new { message = "That email was not found." }) : Ok(email);
    }

    /// <summary>Loads a user the caller is about to act on and applies the same CanManage rule as Edit.</summary>
    private async Task<(ArWorkbenchManageTarget? Target, ActionResult? Denied)> ResolveManageTargetAsync(UserManager manager, int labUserId, CancellationToken ct)
    {
        var target = await _repository.GetManageTargetAsync(labUserId, ct);
        if (target is null || !target.RoleNames.Any(ArWorkbenchUserRules.IsWorkbenchRole))
            return (null, NotFound(new { message = "That AR Workbench user no longer exists." }));
        var (allowed, reason) = ArWorkbenchUserRules.CanManage(labUserId, target.RoleNames, target.LabIds, manager.User.LabUserId, manager.AllLabs, manager.LabIds);
        return allowed ? (target, null) : (null, Conflict(new { message = reason }));
    }

    /// <summary>Resend the first-login invitation: new link and one-time password; earlier ones stop working.</summary>
    [HttpPost("users/{labUserId:int}/invite")]
    public async Task<ActionResult> ResendInvite([FromRoute] int labUserId, [FromQuery] int labId, CancellationToken ct)
    {
        var (manager, denied) = await ResolveUserManagerAsync(labId, ct);
        if (denied is not null) return denied;
        var (target, refused) = await ResolveManageTargetAsync(manager!, labUserId, ct);
        if (refused is not null) return refused;
        if (target!.IsMicrosoftAccount) return Conflict(new { message = "This user signs in with Microsoft and needs no invitation or password link." });
        if (!target.IsActive) return Conflict(new { message = "Activate the user before sending an invitation." });
        var (email, emailError) = ArWorkbenchUserRules.ValidateEmail(target.Email);
        if (email is null) return BadRequest(new { message = $"This user has no valid email address ({emailError}). Edit the user first." });

        var (sent, mailError) = await SendInviteAsync(manager!, labUserId, target.UserName, isResend: true, ct);
        return sent
            ? Ok(new { message = $"Invitation resent to {email}. Any earlier link no longer works.", emailSent = true })
            // 409, not 5xx: the client replaces 5xx messages with a generic one, and the admin needs this reason.
            : Conflict(new { message = $"The invitation could not be sent: {mailError}", emailSent = false });
    }

    [HttpPost("users/{labUserId:int}/active")]
    public async Task<ActionResult> SetUserActive([FromRoute] int labUserId, [FromQuery] int labId, [FromBody] ArWorkbenchSetUserActiveRequest? request, CancellationToken ct)
    {
        var (manager, denied) = await ResolveUserManagerAsync(labId, ct);
        if (denied is not null) return denied;
        if (request is null) return BadRequest(new { message = "Send isActive." });
        var (target, refused) = await ResolveManageTargetAsync(manager!, labUserId, ct);
        if (refused is not null) return refused;

        var result = await _repository.SetWorkbenchUserActiveAsync(labUserId, request.IsActive, manager!.User.UserName, ct);
        _logger.LogInformation("AR Workbench user {User} (LabUserID {Id}) {State} by {Admin}", target!.UserName, labUserId, request.IsActive ? "activated" : "deactivated", manager.User.UserName);
        return ToResult(result);
    }

    [HttpDelete("users/{labUserId:int}")]
    public async Task<ActionResult> DeleteUser([FromRoute] int labUserId, [FromQuery] int labId, CancellationToken ct)
    {
        var (manager, denied) = await ResolveUserManagerAsync(labId, ct);
        if (denied is not null) return denied;
        var (target, refused) = await ResolveManageTargetAsync(manager!, labUserId, ct);
        if (refused is not null) return refused;

        var result = await _repository.DeleteWorkbenchUserAsync(labUserId, ct);
        if (result.Status == ArWorkbenchSaveStatus.Ok)
            _logger.LogWarning("AR Workbench user {User} (LabUserID {Id}) DELETED by {Admin}", target!.UserName, labUserId, manager!.User.UserName);
        return ToResult(result);
    }

    [HttpPut("users/{labUserId:int}")]
    public async Task<ActionResult> UpdateUser([FromRoute] int labUserId, [FromQuery] int labId, [FromBody] ArWorkbenchUpdateUserRequest? request, CancellationToken ct)
    {
        var (manager, denied) = await ResolveUserManagerAsync(labId, ct);
        if (denied is not null) return denied;
        if (request is null) return BadRequest(new { message = "Send the changes." });

        var (email, emailError) = ArWorkbenchUserRules.ValidateEmail(request.Email);
        if (email is null) return BadRequest(new { message = emailError });
        var roleError = await ValidateAssignableRoleAsync(request.RoleId, ct);
        if (roleError is not null) return BadRequest(new { message = roleError });
        var (labIds, labError) = ArWorkbenchUserRules.ValidateLabs(request.LabIds, manager!.LabIds);
        if (labIds is null) return BadRequest(new { message = labError });
        string? hash = null;
        if (!string.IsNullOrEmpty(request.Password))
        {
            if (!CanSetPasswords(manager))
                return Forbidden("Only a Super Admin or an AR Workbench System Administrator can set a user's password. Use Send password link instead.");
            if ((await _repository.GetManageTargetAsync(labUserId, ct))?.IsMicrosoftAccount == true)
                return BadRequest(new { message = "This user signs in with Microsoft; their password is managed in their Microsoft account, not here." });
            var passwordError = ArWorkbenchUserRules.ValidatePassword(request.Password);
            if (passwordError is not null) return BadRequest(new { message = passwordError });
            hash = ArWorkbenchUserRules.HashPassword(request.Password);
        }

        var (profile, profileError) = await ValidateUserProfileAsync(manager, request.RoleId!.Value, labIds, request.Scopes, request.ManagerUserId, request.TeamName, labUserId, ct);
        if (profile is null) return BadRequest(new { message = profileError });

        var result = await _repository.UpdateWorkbenchUserAsync(labUserId, email, request.RoleId!.Value, labIds, request.IsActive ?? true, hash, profile,
            manager.User.LabUserId, manager.AllLabs, manager.LabIds, manager.User.UserName, ct);
        if (result.Status == ArWorkbenchSaveStatus.Ok)
            _logger.LogInformation("AR Workbench user LabUserID {Id} updated by {Admin}{Reset}", labUserId, manager.User.UserName, hash is null ? "" : " (password reset)");
        return ToResult(result);
    }

    private const string MicrosoftPasswordMessage =
        "You sign in with your Microsoft account. Change your password in your Microsoft account (https://mysignins.microsoft.com/security-info), not here.";

    private sealed record UserManager(ArWorkbenchUserContext User, bool AllLabs, IReadOnlyList<ArWorkbenchLabOption> Labs, IReadOnlySet<int> LabIds);

    /// <summary>
    /// Setting another user's password (for a user who cannot get the email link, or cannot change
    /// their own) is for the top admins only: a Super Admin (Admin / LRN Admin - every lab), or a
    /// holder of the "AR Workbench - System Administrator" role. A Lab Admin manages users but does not.
    /// </summary>
    private static bool CanSetPasswords(UserManager manager) =>
        manager.AllLabs
        || manager.User.RoleNames.Any(r => string.Equals(r, "System Administrator", StringComparison.OrdinalIgnoreCase));

    private async Task<(UserManager? Manager, ActionResult? Denied)> ResolveUserManagerAsync(int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return (null, denied);
        if (!user!.Permissions.ManageUsers)
            return (null, Forbidden("Only a Super Admin or an AR Workbench System Administrator can manage users."));

        // Super Admin (Admin / LRN Admin): every lab. Everyone else: the labs in their own dbo.UserLabs.
        var site = SiteAdminRole();
        var allLabs = site is not null && AllLabAdminRoles.Contains(site.Replace(" ", string.Empty).ToUpperInvariant());
        var every = await _repository.GetAllLabsAsync(ct);
        IReadOnlyList<ArWorkbenchLabOption> labs = every;
        if (!allLabs)
        {
            var mine = user.LabUserId is int id ? await _repository.GetUserLabIdsAsync(id, ct) : new HashSet<int>();
            labs = every.Where(l => mine.Contains(l.LabId)).ToList();
        }
        return (new UserManager(user, allLabs, labs, labs.Select(l => l.LabId).ToHashSet()), null);
    }

    private async Task<string?> ValidateAssignableRoleAsync(int? roleId, CancellationToken ct)
    {
        if (roleId is not > 0) return "Choose a role.";
        var roles = await _repository.GetAssignableRolesAsync(ct);
        return roles.Any(r => r.RoleId == roleId) ? null : "Choose one of the AR Workbench roles.";
    }

    // Saved Views: every AR Workbench user keeps their own named filter sets per screen.

    [HttpGet("saved-views")]
    public async Task<ActionResult<IReadOnlyList<ArWorkbenchSavedView>>> SavedViews([FromQuery] int labId, [FromQuery] string? viewKey, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var key = ArWorkbenchSavedViewRules.NormalizeViewKey(viewKey);
        if (key is null) return BadRequest(new { message = "Unknown screen for a saved view." });
        return Ok(await _repository.GetSavedViewsAsync(labId, user!.UserName, key, ct));
    }

    [HttpPost("saved-views")]
    public async Task<ActionResult> SaveView([FromQuery] int labId, [FromBody] ArWorkbenchSavedViewRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var (view, error) = ArWorkbenchSavedViewRules.Validate(request);
        if (view is null) return BadRequest(new { message = error });
        var (result, id) = await _repository.SaveViewAsync(labId, user!.UserName, view, ct);
        return result.Status == ArWorkbenchSaveStatus.Ok ? Ok(new { message = result.Message, savedViewId = id }) : ToResult(result);
    }

    [HttpPut("saved-views/{savedViewId:int}")]
    public async Task<ActionResult> UpdateSavedView([FromRoute] int savedViewId, [FromQuery] int labId, [FromBody] ArWorkbenchSavedViewUpdate? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        string? name = null;
        if (request?.ViewName is not null)
        {
            name = ArWorkbenchSavedViewRules.NormalizeName(request.ViewName);
            if (name is null) return BadRequest(new { message = $"Give the view a name of 1 to {ArWorkbenchSavedViewRules.MaxNameLength} characters." });
        }
        if (name is null && request?.IsDefault is null) return BadRequest(new { message = "Nothing to change." });
        return ToResult(await _repository.UpdateSavedViewAsync(labId, user!.UserName, savedViewId, name, request!.IsDefault, ct));
    }

    [HttpDelete("saved-views/{savedViewId:int}")]
    public async Task<ActionResult> DeleteSavedView([FromRoute] int savedViewId, [FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        return ToResult(await _repository.DeleteSavedViewAsync(labId, user!.UserName, savedViewId, ct));
    }

    [HttpPost("claims/{claimKey:long}/follow-ups")]
    public async Task<ActionResult<ArWorkbenchFollowUpResult>> LogFollowUp([FromRoute] long claimKey, [FromQuery] int labId, [FromBody] ArWorkbenchFollowUpRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!user!.Permissions.EditClaim) return Forbidden("Your role cannot log follow-up notes.");

        var (status, message, result) = await _repository.LogFollowUpAsync(labId, claimKey, request ?? new(), user, ct);
        return status switch
        {
            ArWorkbenchSaveStatus.Ok => Ok(result),
            ArWorkbenchSaveStatus.NotFound => NotFound(new { message }),
            ArWorkbenchSaveStatus.Invalid => BadRequest(new { message }),
            _ => Conflict(new { message })
        };
    }

    /// <summary>
    /// Every claim matching the Work Queue filters (or every claim in the caller's scope when no
    /// filter is set), as Excel - not only the page on screen. Capped at ArWorkbenchClaimExcel.MaxRows.
    /// </summary>
    [HttpGet("claims/export")]
    public async Task<ActionResult> ExportClaims([FromQuery] ArWorkbenchClaimFilter filter, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });

        var output = await BuildClaimsExportAsync(_repository, filter, user!, await LabNameAsync(filter.LabId, ct), ct);
        _logger.LogInformation("AR Workbench claim export for lab {LabId} by {User}: {Rows} rows", filter.LabId, user!.UserName, output.RowCount);
        return File(output.Content, XlsxContentType, $"ARWorkbench_Claims_{DateTime.Now:yyyyMMdd_HHmm}.xlsx");
    }

    private async Task<string> LabNameAsync(int labId, CancellationToken ct) =>
        (await _workflowService.GetLabsForUserAsync(CurrentUserName(), ct)).FirstOrDefault(l => l.LabId == labId)?.LabName ?? $"Lab {labId}";

    private static async Task<ArWorkbenchExportOutput> BuildClaimsExportAsync(IArWorkbenchRepository repository, ArWorkbenchClaimFilter filter, ArWorkbenchUserContext user, string labName, CancellationToken ct,
        bool includeLines = false)
    {
        // One query for every row (up to MaxRows), not 500-row pages.
        var result = await repository.GetClaimsForExportAsync(filter, user, ArWorkbenchClaimExcel.MaxRows, ct);
        var rows = result.Items;
        var total = result.TotalCount;

        // Assignment, the latest follow-up note, its QA review and the status verification per claim.
        // A client user's file leaves all of that out (handoff §9.2, DEF-15) - the export is reachable
        // by calling the API directly even though no client screen offers it.
        var clientView = ArWorkbenchClientVisibility.IsClientUser(user);
        var details = await repository.GetClaimExportDetailsAsync(filter.LabId, rows.Select(r => r.ClaimKey).ToList(), ct);
        // FR-XL-03: a "Line Items" sheet with each claim's CPT lines (the client portal's export asks for it).
        var lines = includeLines ? await repository.GetClaimLinesForExportAsync(filter.LabId, rows.Select(r => r.ClaimKey).ToList(), ct) : null;
        var bytes = ArWorkbenchClaimExcel.Build(rows, details, $"AR Workbench claims — {labName} — {DateTime.Now:MM/dd/yyyy HH:mm}", total > rows.Count, clientView, lines);
        return new ArWorkbenchExportOutput(bytes, rows.Count);
    }

    // ---- Background exports (Denial Workflow Overall Download pattern) --------------------------
    // The Export buttons queue a job and return at once; the page polls the job, and the file is
    // downloaded when it is ready. The direct GET exports above stay for older clients.

    /// <param name="exportScope">The screen / button the export came from, e.g. "Work Queue - Filtered". Names the file.</param>
    /// <param name="includeLines">Add the "Line Items" sheet (one row per CPT line).</param>
    [HttpPost("exports/claims")]
    public async Task<ActionResult<ArWorkbenchExportJob>> StartClaimsExport([FromQuery] ArWorkbenchClaimFilter filter, [FromQuery] string? exportScope, [FromQuery] bool includeLines, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });

        var labName = await LabNameAsync(filter.LabId, ct);
        var scope = ExportScope(exportScope, "Claims");
        return StartExport("claims", scope, filter.LabId, user!, $"ARWorkbench_{FilePart(scope)}_{FilePart(labName)}_{DateTime.Now:yyyyMMdd_HHmm}.xlsx",
            (services, token) => BuildClaimsExportAsync(services.GetRequiredService<IArWorkbenchRepository>(), filter, user!, labName, token, includeLines));
    }

    [HttpPost("exports/audit")]
    public async Task<ActionResult<ArWorkbenchExportJob>> StartAuditExport([FromQuery] ArWorkbenchAuditFilter filter, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(filter.LabId, ct);
        if (denied is not null) return denied;
        if (!user!.Permissions.ViewAudit) return Forbidden("Only a System Administrator or RCM Manager can view the audit log.");
        if ((filter.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });

        return StartExport("audit", "Audit Log", filter.LabId, user, $"ARWorkbench_AuditLog_{DateTime.Now:yyyyMMdd_HHmm}.xlsx",
            (services, token) => BuildAuditExportAsync(services.GetRequiredService<IArWorkbenchRepository>(), filter, user, token));
    }

    [HttpPost("exports/reports/{reportId}")]
    public async Task<ActionResult<ArWorkbenchExportJob>> StartReportExport([FromRoute] string reportId, [FromQuery] int labId, [FromQuery] DateTime? from, [FromQuery] DateTime? to, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var info = ArWorkbenchReportRules.Catalog.FirstOrDefault(r => string.Equals(r.Id, reportId, StringComparison.OrdinalIgnoreCase));
        if (info is null) return NotFound(new { message = "Report not found." });
        if (!CanOpenReport(user!, info.Id)) return Forbidden("This report is only available to the AR team.");
        var (range, rangeError) = ArWorkbenchReportRules.ResolveRange(from, to, DateTime.UtcNow.Date);
        if (rangeError is not null) return BadRequest(new { message = rangeError });

        return StartExport("report", info.Title, labId, user!, $"ARWorkbench_{FilePart(info.Title)}_{DateTime.Now:yyyyMMdd_HHmm}.xlsx",
            async (services, token) =>
            {
                var report = await services.GetRequiredService<IArWorkbenchRepository>().GetReportAsync(labId, info.Id, range!, user!, token)
                    ?? throw new InvalidOperationException("Report not found.");
                return new ArWorkbenchExportOutput(ArWorkbenchReportExcel.Build(report), report.Rows.Count);
            });
    }

    /// <summary>The caller's export jobs (running and recent), newest first - the Downloads list.</summary>
    [HttpGet("exports")]
    public async Task<ActionResult<IReadOnlyList<ArWorkbenchExportJob>>> ListExports([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(_exports.List(user!.UserName));
    }

    [HttpGet("exports/{jobId}")]
    public async Task<ActionResult<ArWorkbenchExportJob>> ExportStatus([FromRoute] string jobId, [FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var job = _exports.Get(jobId, user!.UserName);
        return job is null ? NotFound(new { message = "Export job was not found. It may have expired - please start the export again." }) : Ok(job);
    }

    [HttpGet("exports/{jobId}/download")]
    public async Task<ActionResult> DownloadExport([FromRoute] string jobId, [FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var file = _exports.GetFile(jobId, user!.UserName);
        if (file is null) return NotFound(new { message = "The export file is not ready or is no longer available. Please start the export again." });
        return PhysicalFile(file.FilePath, file.ContentType, file.FileName);
    }

    /// <summary>Cancels a running export, or removes a finished one (and its file) from the list.</summary>
    [HttpDelete("exports/{jobId}")]
    public async Task<ActionResult<ArWorkbenchExportJob>> CancelExport([FromRoute] string jobId, [FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        var job = _exports.CancelOrRemove(jobId, user!.UserName);
        return job is null ? NotFound(new { message = "Export job was not found." }) : Ok(job);
    }

    private ActionResult<ArWorkbenchExportJob> StartExport(string kind, string scope, int labId, ArWorkbenchUserContext user, string fileName, ArWorkbenchExportBuilder build)
    {
        try
        {
            var job = _exports.Start(new ArWorkbenchExportRequest(kind, scope, labId, user.UserName, fileName), build);
            _logger.LogInformation("AR Workbench export {JobId} ({Scope}) queued for lab {LabId} by {User}", job.JobId, scope, labId, user.UserName);
            return Accepted(job);
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { message = ex.Message });
        }
    }

    private static string ExportScope(string? value, string fallback)
    {
        var text = new string((value ?? string.Empty).Where(ch => char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '&' or '/').ToArray()).Trim();
        return string.IsNullOrWhiteSpace(text) ? fallback : text[..Math.Min(text.Length, 60)];
    }

    private static string FilePart(string value)
    {
        var safe = new string((value ?? string.Empty).Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        while (safe.Contains("__")) safe = safe.Replace("__", "_");
        safe = safe.Trim('_');
        return string.IsNullOrWhiteSpace(safe) ? "Export" : safe[..Math.Min(safe.Length, 48)];
    }

    /// <summary>Denial Analysis Report on the Data Processing screen: current + previous sync week.</summary>
    [HttpGet("data-processing/insights")]
    public async Task<ActionResult<IReadOnlyList<ArWorkbenchInsightRow>>> Insights([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can view data processing.");
        var insights = await _repository.GetInsightsAsync(labId, ct);
        // System-generated rows carry no description when the claims had none (DEF-02): use the Denial Code Master's.
        var descriptions = await DenialDescriptionsAsync(insights.Where(i => string.IsNullOrWhiteSpace(i.DenialDescription)).Select(i => i.DenialCode), ct);
        foreach (var row in insights.Where(i => string.IsNullOrWhiteSpace(i.DenialDescription)))
            row.DenialDescription = descriptions.GetValueOrDefault(row.DenialCode);
        return Ok(insights);
    }

    /// <summary>Normalized code -> Denial Code Master description, for codes shown without one. Empty on any failure.</summary>
    private async Task<Dictionary<string, string>> DenialDescriptionsAsync(IEnumerable<string?> codes, CancellationToken ct)
    {
        var normalized = codes.Select(ArWorkbenchMasterRules.NormalizeDenialCode).Where(c => c is not null).Select(c => c!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (normalized.Count == 0) return result;
        try
        {
            foreach (var row in await _repository.GetCodeMasterInfoAsync(normalized, ct))
                if (!string.IsNullOrWhiteSpace(row.DenialDescription)) result[row.DenialCode] = row.DenialDescription!;
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "AR Workbench: Denial Code Master lookup failed; descriptions stay blank.");
        }
        return result;
    }

    /// <summary>
    /// DEF-01: the dashboard's "Latest Denial Analysis Report insights" shows the current week's
    /// uploaded Key Observations - the rows Data Processing > Current week shows - with the live
    /// unassigned remainder per code. A week with none uploaded keeps the system-generated top codes.
    /// Blank descriptions come from the Denial Code Master (DEF-02).
    /// </summary>
    private async Task ApplyCurrentWeekInsightsAsync(ArWorkbenchDashboard dashboard, int labId, ArWorkbenchUserContext user, CancellationToken ct)
    {
        try
        {
            var uploaded = await _repository.GetUploadedInsightsAsync(labId, user, ct);
            if (uploaded.Current.Count > 0)
            {
                dashboard.DenialHighlights = uploaded.Current.Select(i => new ArWorkbenchDenialHighlight
                {
                    Code = i.NormalizedCode ?? i.DenialCode,
                    Description = i.Description,
                    Count = i.OpenClaims,
                    Balance = i.OpenBalance,
                    TopPayer = i.PayerName,
                    TopPayerBalance = i.InsuranceBalance,
                    ImpactPct = i.TotalBalance > 0 ? i.InsuranceBalance / i.TotalBalance : 0,
                    Observation = i.Observation ?? string.Empty,
                    Category = i.ActionCategory ?? string.Empty,
                    Action = i.Action ?? string.Empty
                }).ToList();
                dashboard.InsightsSource = "Uploaded";
                dashboard.InsightsWeekStart = uploaded.Current[0].WeekStart;
            }
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "AR Workbench: uploaded Key Observations could not be read; the dashboard shows the system insights.");
        }

        var descriptions = await DenialDescriptionsAsync(dashboard.DenialHighlights.Where(h => string.IsNullOrWhiteSpace(h.Description)).Select(h => h.Code), ct);
        foreach (var h in dashboard.DenialHighlights.Where(h => string.IsNullOrWhiteSpace(h.Description)))
            h.Description = descriptions.GetValueOrDefault(ArWorkbenchMasterRules.NormalizeDenialCode(h.Code) ?? h.Code);
    }

    /// <summary>
    /// The team's uploaded Key Observations (LRN Metrics > Denial Claim Report) for the Denial Analysis
    /// Report; the page falls back to the system insights above for a week with none.
    /// </summary>
    [HttpGet("data-processing/uploaded-insights")]
    public async Task<ActionResult<ArWorkbenchUploadedInsights>> UploadedInsights([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (!IsAdminOrManager(user!)) return Forbidden("Only an Administrator or RCM Manager can view data processing.");
        var uploaded = await _repository.GetUploadedInsightsAsync(labId, user!, ct);
        var blank = uploaded.Current.Concat(uploaded.Previous).Where(i => string.IsNullOrWhiteSpace(i.Description)).ToList();
        var descriptions = await DenialDescriptionsAsync(blank.Select(i => i.NormalizedCode ?? i.DenialCode), ct);
        foreach (var row in blank)
            row.Description = descriptions.GetValueOrDefault(ArWorkbenchMasterRules.NormalizeDenialCode(row.NormalizedCode ?? row.DenialCode) ?? row.DenialCode);
        return Ok(uploaded);
    }

    // ---- Timely-filing limits (Master Values) - ARWorkbench.ManageSettings ----------------------

    [HttpGet("settings/tfl")]
    public async Task<ActionResult<ArWorkbenchTflSettings>> TflSettings([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetTflSettingsAsync(labId, ct));
    }

    [HttpPost("settings/tfl")]
    public Task<ActionResult> AddTflThreshold([FromQuery] int labId, [FromBody] ArWorkbenchTflThresholdRequest? request, CancellationToken ct)
        => SaveTflThreshold(labId, request, isAdd: true, ct);

    [HttpPut("settings/tfl")]
    public Task<ActionResult> UpdateTflThreshold([FromQuery] int labId, [FromBody] ArWorkbenchTflThresholdRequest? request, CancellationToken ct)
        => SaveTflThreshold(labId, request, isAdd: false, ct);

    private async Task<ActionResult> SaveTflThreshold(int labId, ArWorkbenchTflThresholdRequest? request, bool isAdd, CancellationToken ct)
    {
        var (user, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        var name = request?.FinancialClass?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > 200) return BadRequest(new { message = "Financial class is required (200 characters or fewer)." });
        if (request!.ThresholdDays is not (>= 1 and <= 3650)) return BadRequest(new { message = "Days must be a whole number from 1 to 3,650." });
        if (!isAdd && string.IsNullOrWhiteSpace(request.OriginalFinancialClass)) return BadRequest(new { message = "The financial class being edited was not supplied." });
        return ToResult(await _repository.SaveTflThresholdAsync(labId, isAdd ? null : request.OriginalFinancialClass, name, request.ThresholdDays!.Value, user!.UserName, ct));
    }

    [HttpDelete("settings/tfl")]
    public async Task<ActionResult> DeleteTflThreshold([FromQuery] int labId, [FromQuery] string? financialClass, CancellationToken ct)
    {
        var (_, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (string.IsNullOrWhiteSpace(financialClass)) return BadRequest(new { message = "No financial class was specified." });
        return ToResult(await _repository.DeleteTflThresholdAsync(labId, financialClass, ct));
    }

    [HttpPut("settings/tfl/defaults")]
    public async Task<ActionResult> SaveTflDefaults([FromQuery] int labId, [FromBody] ArWorkbenchTflDefaultsRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (request?.DefaultDays is not (>= 1 and <= 3650)) return BadRequest(new { message = "Default limit must be a whole number from 1 to 3,650 days." });
        if (request.RiskWindowDays is not (>= 0 and <= 365)) return BadRequest(new { message = "Risk window must be a whole number from 0 to 365 days." });
        return ToResult(await _repository.SaveTflDefaultsAsync(labId, request.DefaultDays.Value, request.RiskWindowDays.Value, user!.UserName, ct));
    }

    // ==========================================================================================
    // Assignment Management - ARWorkbench.Assign (System Administrator, RCM Manager, Team Lead).
    // The claim tables on the screen use GET claims (assignedOnly / minDaysUntouched filters).
    // ==========================================================================================

    [HttpGet("assignment")]
    public async Task<ActionResult<ArWorkbenchAssignmentOverview>> AssignmentOverview([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveAssignerAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetAssignmentOverviewAsync(labId, user!, ct));
    }

    /// <summary>The users claims can be assigned to: AR Agents and Team Leads with access to the lab.</summary>
    [HttpGet("assignment/agents")]
    public async Task<ActionResult<IReadOnlyList<ArWorkbenchAgent>>> AssignableAgents([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveAssignerAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetAgentsAsync(labId, ct));
    }

    [HttpPost("assignment/preview")]
    public async Task<ActionResult<ArWorkbenchBatchPreview>> PreviewBatch([FromQuery] int labId, [FromBody] ArWorkbenchBatchPreviewRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveAssignerAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.PreviewBatchAsync(labId, (request?.Criteria ?? new()).Clean(), user!, ct));
    }

    [HttpPost("assignment/batches")]
    public async Task<ActionResult<ArWorkbenchAssignResult>> CreateBatch([FromQuery] int labId, [FromBody] ArWorkbenchBatchCreateRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveAssignerAsync(labId, ct);
        if (denied is not null) return denied;
        if (request is null) return BadRequest(new { message = "The batch was not supplied." });

        request.Criteria = (request.Criteria ?? new()).Clean();
        // As the mockup: a batch is built from criteria, never from the whole pool by accident.
        if (request.Criteria.IsEmpty) return BadRequest(new { message = "Choose at least one criterion for the batch." });
        if ((request.BatchName?.Trim().Length ?? 0) > 200) return BadRequest(new { message = "Batch name must be 200 characters or fewer." });
        if (request.MaxClaims is < 1 or > SqlArWorkbenchRepository.MaxClaimsPerAssignment)
            return BadRequest(new { message = $"Claims per batch must be between 1 and {SqlArWorkbenchRepository.MaxClaimsPerAssignment:N0}." });
        var problem = ValidateAssignment(request.Note, request.DueDate);
        if (problem is not null) return BadRequest(new { message = problem });

        var (agent, agentDenied) = await ResolveAgentAsync(labId, request.AgentUser, ct);
        if (agentDenied is not null) return agentDenied;

        var result = await _repository.CreateBatchAsync(labId, request, agent!, user!, ct);
        if (result.AssignmentBatchId is null) return Conflict(new { message = result.Message });
        _logger.LogInformation("AR Workbench batch {Batch} for lab {LabId}: {Count} claims to {Agent} by {User}", result.BatchNumber, labId, result.AssignedCount, agent!.UserName, user!.UserName);
        return Ok(result);
    }

    [HttpGet("assignment/batches")]
    public async Task<ActionResult<IReadOnlyList<ArWorkbenchBatch>>> Batches([FromQuery] int labId, [FromQuery] string? status, [FromQuery] int top = 100, CancellationToken ct = default)
    {
        var (_, denied) = await ResolveAssignerAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetBatchesAsync(labId, status, top, ct));
    }

    [HttpGet("assignment/batches/{batchId:int}")]
    public async Task<ActionResult<ArWorkbenchBatchDetail>> BatchDetail([FromRoute] int batchId, [FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveAssignerAsync(labId, ct);
        if (denied is not null) return denied;
        var detail = await _repository.GetBatchDetailAsync(labId, batchId, user!, ct);
        return detail is null ? NotFound(new { message = "Batch not found." }) : Ok(detail);
    }

    [HttpPost("assignment/batches/{batchId:int}/cancel")]
    public async Task<ActionResult> CancelBatch([FromRoute] int batchId, [FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveAssignerAsync(labId, ct);
        if (denied is not null) return denied;
        return ToResult(await _repository.CancelBatchAsync(labId, batchId, user!.UserName, ct));
    }

    /// <summary>Assign or reassign selected claims (Unassigned Claims, Bulk Reassign and the Work Queue).</summary>
    [HttpPost("assignment/assign")]
    public async Task<ActionResult<ArWorkbenchAssignResult>> AssignClaims([FromQuery] int labId, [FromBody] ArWorkbenchAssignRequest? request, CancellationToken ct)
    {
        var (user, denied) = await ResolveAssignerAsync(labId, ct);
        if (denied is not null) return denied;
        var keys = request?.ClaimKeys?.Where(k => k > 0).Distinct().ToList() ?? [];
        if (keys.Count == 0) return BadRequest(new { message = "Select at least one claim." });
        if (keys.Count > SqlArWorkbenchRepository.MaxClaimsPerAssignment)
            return BadRequest(new { message = $"Assign at most {SqlArWorkbenchRepository.MaxClaimsPerAssignment:N0} claims at a time." });
        var problem = ValidateAssignment(request!.Note, request.DueDate);
        if (problem is not null) return BadRequest(new { message = problem });

        var (agent, agentDenied) = await ResolveAgentAsync(labId, request.AgentUser, ct);
        if (agentDenied is not null) return agentDenied;

        request.ClaimKeys = keys;
        var result = await _repository.AssignClaimsAsync(labId, request, agent!, user!, ct);
        _logger.LogInformation("AR Workbench assign for lab {LabId}: {Assigned} assigned, {Reassigned} reassigned to {Agent} by {User}",
            labId, result.AssignedCount, result.ReassignedCount, agent!.UserName, user!.UserName);
        return Ok(result);
    }

    private async Task<(ArWorkbenchUserContext? User, ActionResult? Denied)> ResolveAssignerAsync(int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return (null, denied);
        if (!user!.Permissions.Assign)
            return (null, Forbidden("Only a System Administrator, RCM Manager or Team Lead can assign claims."));
        return (user, null);
    }

    /// <summary>The target must be an AR Agent or Team Lead with access to this lab.</summary>
    private async Task<(ArWorkbenchAgent? Agent, ActionResult? Denied)> ResolveAgentAsync(int labId, string? agentUser, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(agentUser)) return (null, BadRequest(new { message = "Choose the agent to assign to." }));
        var agents = await _repository.GetAgentsAsync(labId, ct);
        var agent = agents.FirstOrDefault(a => string.Equals(a.UserName, agentUser.Trim(), StringComparison.OrdinalIgnoreCase));
        return agent is null
            ? (null, BadRequest(new { message = $"\"{agentUser}\" is not an AR Agent or Team Lead for this lab." }))
            : (agent, null);
    }

    private static string? ValidateAssignment(string? note, DateTime? dueDate)
    {
        if ((note?.Trim().Length ?? 0) > 1000) return "Note must be 1000 characters or fewer.";
        if (dueDate is { } d && d.Date < DateTime.UtcNow.Date.AddDays(-1)) return "Due date cannot be in the past.";
        return null;
    }

    // ==========================================================================================
    // Master File Maintenance - ARWorkbench.ManageSettings only, reads included (the read carries
    // usage counts and inactive values; everyone else gets the active lists from /master-data).
    // Rules mirror the Denial Workflow's Workflow Master Values and Denial Code Master screens.
    // ==========================================================================================

    [HttpGet("masters")]
    public async Task<ActionResult<ArWorkbenchMasterValuesResponse>> MasterValues([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveMasterListUserAsync(labId, null, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetMasterValuesAsync(labId, ct));
    }

    /// <summary>
    /// The master lists: an AR Workbench administrator for every list; an RCM Manager for the
    /// Non-Collectible and Auto-Adjust lists (handoff §10, DEF-08). <paramref name="type"/> null = the read.
    /// </summary>
    private async Task<(ArWorkbenchUserContext? User, ActionResult? Denied)> ResolveMasterListUserAsync(int labId, string? type, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return (null, denied);
        if (user!.Permissions.ManageSettings) return (user, null);
        var isManager = user.RoleCode == "manager";
        if (isManager && (type is null || ArWorkbenchMasterRules.ManagerMaintainedTypes.Contains(type)))
            return (user, null);
        return (null, Forbidden(isManager
            ? "An RCM Manager maintains the Non-Collectible and Auto-Adjust lists; the other lists are for an AR Workbench administrator."
            : "Only an AR Workbench administrator can maintain master values and denial codes."));
    }

    [HttpPost("masters/{type}")]
    public async Task<ActionResult> AddMasterValue([FromRoute] string type, [FromQuery] int labId, [FromBody] ArWorkbenchMasterValueSaveRequest request, CancellationToken ct)
    {
        var (user, denied) = await ResolveMasterListUserAsync(labId, type, ct);
        if (denied is not null) return denied;
        var master = ArWorkbenchMasterRules.Find(type);
        if (master is null) return UnknownList(type);

        var validation = ArWorkbenchMasterRules.Validate(master, request);
        if (validation.Error is not null) return BadRequest(new { message = validation.Error });
        return ToResult(await _repository.AddMasterValueAsync(labId, master, validation.Result!, user!.UserName, ct));
    }

    [HttpPut("masters/{type}")]
    public async Task<ActionResult> UpdateMasterValue([FromRoute] string type, [FromQuery] int labId, [FromBody] ArWorkbenchMasterValueSaveRequest request, CancellationToken ct)
    {
        var (user, denied) = await ResolveMasterListUserAsync(labId, type, ct);
        if (denied is not null) return denied;
        var master = ArWorkbenchMasterRules.Find(type);
        if (master is null) return UnknownList(type);
        // The original value travels in the body, not the route: values such as "Medical Records / Notes" contain slashes.
        if (string.IsNullOrWhiteSpace(request?.OriginalValue))
            return BadRequest(new { message = "The value being edited was not supplied. Reload the page and try again." });

        var validation = ArWorkbenchMasterRules.Validate(master, request);
        if (validation.Error is not null) return BadRequest(new { message = validation.Error });
        return ToResult(await _repository.UpdateMasterValueAsync(labId, master, request.OriginalValue, validation.Result!, user!.UserName, ct));
    }

    [HttpDelete("masters/{type}")]
    public async Task<ActionResult> DeleteMasterValue([FromRoute] string type, [FromQuery] int labId, [FromQuery] string? value, CancellationToken ct)
    {
        var (_, denied) = await ResolveMasterListUserAsync(labId, type, ct);
        if (denied is not null) return denied;
        var master = ArWorkbenchMasterRules.Find(type);
        if (master is null) return UnknownList(type);
        if (string.IsNullOrWhiteSpace(value)) return BadRequest(new { message = "No value was specified to delete." });
        return ToResult(await _repository.DeleteMasterValueAsync(labId, master, value, ct));
    }

    /// <summary>FR-SET-01 Download Template (CSV): the list as it stands - Value, Sort Order, Active.</summary>
    [HttpGet("masters/{type}/template")]
    public async Task<ActionResult> MasterListTemplate([FromRoute] string type, [FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveMasterListUserAsync(labId, type, ct);
        if (denied is not null) return denied;
        var master = ArWorkbenchMasterRules.Find(type);
        if (master is null) return UnknownList(type);
        var list = (await _repository.GetMasterValuesAsync(labId, ct)).Lists.First(l => string.Equals(l.Type, master.Key, StringComparison.OrdinalIgnoreCase));
        var csv = ArWorkbenchMasterListCsv.Template(list.Values);
        var name = new string(master.Label.Where(char.IsLetterOrDigit).ToArray());
        return File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv", $"ARWorkbench_{name}_{DateTime.Now:yyyyMMdd}.csv");
    }

    /// <summary>
    /// FR-SET-01 Upload Template (CSV): bulk replace. Every row is validated first - one bad row rejects
    /// the file with every problem listed; values left out of the file are deactivated, not deleted.
    /// </summary>
    [HttpPost("masters/{type}/template")]
    [RequestSizeLimit(2_000_000)]
    public async Task<ActionResult> MasterListUpload([FromRoute] string type, [FromQuery] int labId, [FromForm] DenialCodeMasterImportRequest request, CancellationToken ct)
    {
        var (user, denied) = await ResolveMasterListUserAsync(labId, type, ct);
        if (denied is not null) return denied;
        var master = ArWorkbenchMasterRules.Find(type);
        if (master is null) return UnknownList(type);
        if (!string.Equals(Path.GetExtension(request.File?.FileName), ".csv", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "Upload the list as a .csv file (Download Template gives the format)." });
        var uploadError = await FileUploadGuard.ValidateCsvOrExcelAsync(request.File, 1024 * 1024, ct);
        if (uploadError != null) return BadRequest(new { message = uploadError });

        string text;
        using (var reader = new StreamReader(request.File!.OpenReadStream(), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
            text = await reader.ReadToEndAsync(ct);
        var (rows, errors) = ArWorkbenchMasterListCsv.Parse(master, text);
        if (errors.Count > 0)
            return BadRequest(new { message = $"Nothing was changed - fix the file and upload it again. {string.Join(" ", errors.Take(20))}{(errors.Count > 20 ? $" (+{errors.Count - 20} more)" : "")}", errors });

        var result = await _repository.ReplaceMasterListAsync(labId, master, rows, user!.UserName, ct);
        _logger.LogInformation("AR Workbench master list {Type} replaced from CSV in lab {LabId} by {User}: {Message}", master.Key, labId, user.UserName, result.Message);
        return ToResult(result);
    }

    [HttpGet("denial-codes")]
    public async Task<ActionResult<ArWorkbenchPagedResult<ArWorkbenchDenialCodeRow>>> DenialCodes([FromQuery] ArWorkbenchDenialCodeQuery query, CancellationToken ct)
    {
        var (_, denied) = await ResolveSettingsUserAsync(query.LabId, ct);
        if (denied is not null) return denied;
        if ((query.Search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        return Ok(await _repository.GetDenialCodesAsync(query, ct));
    }

    /// <summary>Primary denial codes on synced claims with no active mapping (they fall into 'Other').</summary>
    [HttpGet("denial-codes/unmapped")]
    public async Task<ActionResult<IReadOnlyList<ArWorkbenchUnmappedDenialCode>>> UnmappedDenialCodes([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _repository.GetUnmappedDenialCodesAsync(labId, ct));
    }

    [HttpGet("denial-codes/impact")]
    public async Task<ActionResult<ArWorkbenchDenialCodeImpact>> DenialCodeImpact([FromQuery] int labId, [FromQuery] string? code, CancellationToken ct)
    {
        var (_, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (string.IsNullOrWhiteSpace(code) || code.Length > 200) return BadRequest(new { message = "Denial Code is required." });
        return Ok(await _repository.GetDenialCodeImpactAsync(labId, code, ct));
    }

    [HttpPost("denial-codes")]
    public async Task<ActionResult> AddDenialCode([FromQuery] int labId, [FromBody] ArWorkbenchDenialCodeSaveRequest request, CancellationToken ct)
    {
        var (user, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        var validation = ArWorkbenchMasterRules.ValidateDenialCode(request);
        if (validation.Error is not null) return BadRequest(new { message = validation.Error });
        return ToResult(await _repository.SaveDenialCodeAsync(labId, null, validation.Result!, user!.UserName, ct));
    }

    [HttpPut("denial-codes")]
    public async Task<ActionResult> UpdateDenialCode([FromQuery] int labId, [FromBody] ArWorkbenchDenialCodeSaveRequest request, CancellationToken ct)
    {
        var (user, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (string.IsNullOrWhiteSpace(request?.OriginalDenialCode))
            return BadRequest(new { message = "The denial code being edited was not supplied. Reload the page and try again." });
        var validation = ArWorkbenchMasterRules.ValidateDenialCode(request);
        if (validation.Error is not null) return BadRequest(new { message = validation.Error });
        return ToResult(await _repository.SaveDenialCodeAsync(labId, request.OriginalDenialCode, validation.Result!, user!.UserName, ct));
    }

    [HttpDelete("denial-codes")]
    public async Task<ActionResult> DeleteDenialCode([FromQuery] int labId, [FromQuery] string? code, CancellationToken ct)
    {
        var (_, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        if (string.IsNullOrWhiteSpace(code) || code.Length > 200) return BadRequest(new { message = "No denial code was specified to delete." });
        return ToResult(await _repository.DeleteDenialCodeAsync(labId, code, ct));
    }

    [HttpPost("denial-codes/import")]
    [RequestSizeLimit(30_000_000)]
    public async Task<ActionResult<ArWorkbenchDenialCodeImportResult>> ImportDenialCodes([FromQuery] int labId, [FromForm] DenialCodeMasterImportRequest request, CancellationToken ct)
    {
        var (user, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        var uploadError = await FileUploadGuard.ValidateExcelAsync(request.File, 25 * 1024 * 1024, ct);
        if (uploadError != null) return BadRequest(new { message = uploadError });

        await using var stream = request.File!.OpenReadStream();
        var (rows, skipped, fileError) = ArWorkbenchDenialCodeExcel.Parse(stream);
        if (fileError is not null) return BadRequest(new { message = fileError });

        _logger.LogInformation("AR Workbench denial code import for lab {LabId} by {User}: {Rows} rows from {File}", labId, user!.UserName, rows.Count, request.File.FileName);
        return Ok(await _repository.ImportDenialCodesAsync(labId, rows, skipped, user.UserName, ct));
    }

    [HttpGet("denial-codes/template")]
    public async Task<ActionResult> DenialCodeTemplate([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        var bytes = ArWorkbenchDenialCodeExcel.BuildTemplate(await ActiveDenialCategoriesAsync(labId, ct));
        return File(bytes, XlsxContentType, "ARWorkbench_DenialCodeMaster_Template.xlsx");
    }

    [HttpGet("denial-codes/export")]
    public async Task<ActionResult> ExportDenialCodes([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        var rows = await _repository.GetAllDenialCodesAsync(labId, ct);
        var bytes = ArWorkbenchDenialCodeExcel.BuildExport(rows, await ActiveDenialCategoriesAsync(labId, ct));
        return File(bytes, XlsxContentType, $"ARWorkbench_DenialCodeMaster_{DateTime.UtcNow:yyyyMMdd}.xlsx");
    }

    /// <summary>
    /// "Apply to claims": dbo.ARWB_usp_LoadClaimsFromSource with @ReprocessAll = 1, which re-derives
    /// every claim's denial category, workflow template and queue from the current master data. It is
    /// also a full data sync (the same run Data Processing starts), so it is logged in the run history.
    /// </summary>
    [HttpPost("denial-codes/apply")]
    public async Task<ActionResult<ArWorkbenchRefreshRun>> ApplyDenialCodes([FromQuery] int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return denied;
        _logger.LogInformation("AR Workbench master-data reprocess requested for lab {LabId} by {User}", labId, user!.UserName);
        return Ok(await _repository.RunRefreshAsync(labId, user.UserName, "Master data applied to claims (Denial Code Master)", ct, reprocessAll: true));
    }

    // ==========================================================================================
    // Denial Mapper Super Master and its dropdown lists - the Denial Workflow's own central data in
    // LRNMaster (dbo.DenialMapperSuperMaster, dbo.DenialMapperLookupMaster,
    // dbo.DenialMapperActionCategoryMaster). Every call goes through the Denial Workflow's
    // repositories, so validation, the soft delete, the import and dbo.DenialMapperAuditLog are
    // exactly the Denial Mapper's. Lab masters still change only through the Denial Mapper's
    // Push to Labs.
    //
    // These lists serve every lab, so on top of ARWorkbench.ManageSettings the caller needs the
    // Denial Mapper's own edit right: a role containing "Admin" (DenialMapperController.IsAdmin).
    // ==========================================================================================

    [HttpGet("super-master")]
    public async Task<ActionResult<PagedResult<DenialMapperRecord>>> SuperMaster([FromQuery] int labId, [FromQuery] string? search, [FromQuery] string? classification,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50, [FromQuery] string? sortBy = null, [FromQuery] bool sortDesc = false, CancellationToken ct = default)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        if ((search?.Length ?? 0) > 200) return BadRequest(new { message = "Search must be 200 characters or fewer." });
        // The Denial Mapper's search is a LIKE pattern; an empty search is "no filter".
        var pattern = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        return Ok(await _mapper.SuperMasterAsync(pattern, string.IsNullOrWhiteSpace(classification) ? null : classification, page, pageSize, ct, sortBy, sortDesc));
    }

    [HttpGet("super-master/options")]
    public async Task<ActionResult> SuperMasterOptions([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var masterData = await _mapper.MasterDataAsync(ct);
        var classifications = await _mapper.ClassificationsAsync(null, ct);
        return Ok(new { masterData, classifications });
    }

    [HttpPost("super-master")]
    public async Task<ActionResult> AddSuperMaster([FromQuery] int labId, [FromBody] DenialMapperSaveRequest request, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var error = ValidateSuperMaster(request);
        if (error is not null) return BadRequest(new { message = error });
        var id = await _mapper.SaveSuperMasterAsync(null, request, MapperUser(), MapperRole(), ct);
        return Ok(new { id, message = $"Denial code {request.DenialCode.Trim()} added to the Super Master. It reaches lab masters on the next Push to Labs." });
    }

    [HttpPut("super-master/{id:long}")]
    public async Task<ActionResult> UpdateSuperMaster([FromRoute] long id, [FromQuery] int labId, [FromBody] DenialMapperSaveRequest request, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var error = ValidateSuperMaster(request);
        if (error is not null) return BadRequest(new { message = error });
        try
        {
            await _mapper.SaveSuperMasterAsync(id, request, MapperUser(), MapperRole(), ct);
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { message = "This Super Master mapping no longer exists — someone may have deleted it. Reload the page." });
        }
        return Ok(new { message = $"Denial code {request.DenialCode.Trim()} updated in the Super Master. It reaches lab masters on the next Push to Labs." });
    }

    [HttpDelete("super-master/{id:long}")]
    public async Task<ActionResult> DeleteSuperMaster([FromRoute] long id, [FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        try
        {
            await _mapper.DeleteSuperMasterAsync(id, MapperUser(), MapperRole(), ct);
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { message = "This Super Master mapping no longer exists. Reload the page." });
        }
        return Ok(new { message = "Super Master mapping deleted. The deletion reaches lab masters on the next Push to Labs." });
    }

    [HttpPost("super-master/import")]
    [RequestSizeLimit(100_000_000)]
    public async Task<ActionResult<DenialCodeMasterImportResult>> ImportSuperMaster([FromQuery] int labId, [FromForm] DenialCodeMasterImportRequest request, CancellationToken ct)
    {
        var (user, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var uploadError = await FileUploadGuard.ValidateExcelAsync(request.File, 25 * 1024 * 1024, ct);
        if (uploadError != null) return BadRequest(new { message = uploadError });

        _logger.LogInformation("AR Workbench Super Master import by {User}: {File}", user!.UserName, request.File!.FileName);
        await using var stream = request.File.OpenReadStream();
        return Ok(await _mapper.ImportSuperMasterAsync(stream, request.File.FileName, MapperUser(), MapperRole(), ct));
    }

    [HttpGet("super-master/export")]
    public async Task<ActionResult> ExportSuperMaster([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        return File(await _mapperExcel.ExportAsync(ct), XlsxContentType, "DenialActionSuperMaster.xlsx");
    }

    [HttpGet("super-master/template")]
    public async Task<ActionResult> SuperMasterTemplate([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        return File(_mapperExcel.BuildImportTemplate(), XlsxContentType, "DenialActionSuperMaster_Template.xlsx");
    }

    /// <summary>The seven Denial Mapper dropdown lists, as the Denial Workflow's Workflow Master Values screen shows them.</summary>
    [HttpGet("mapper-masters")]
    public async Task<ActionResult<WorkflowMasterValuesResponse>> MapperMasters([FromQuery] int labId, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        return Ok(await _mapperMasters.GetAllAsync(ct));
    }

    [HttpPost("mapper-masters/{type}")]
    public async Task<ActionResult> AddMapperMaster([FromRoute] string type, [FromQuery] int labId, [FromBody] WorkflowMasterValueSaveRequest request, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var master = WorkflowMasterValueRules.Find(type);
        if (master is null) return UnknownList(type);
        var validation = WorkflowMasterValueRules.Validate(master, request);
        if (validation.Error is not null) return BadRequest(new { message = validation.Error });
        return ToResult(await _mapperMasters.AddAsync(master, validation.Result!, MapperUser(), MapperRole(), ct));
    }

    [HttpPut("mapper-masters/{type}")]
    public async Task<ActionResult> UpdateMapperMaster([FromRoute] string type, [FromQuery] int labId, [FromBody] WorkflowMasterValueSaveRequest request, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var master = WorkflowMasterValueRules.Find(type);
        if (master is null) return UnknownList(type);
        if (string.IsNullOrWhiteSpace(request?.OriginalValue))
            return BadRequest(new { message = "The value being edited was not supplied. Reload the page and try again." });
        var validation = WorkflowMasterValueRules.Validate(master, request);
        if (validation.Error is not null) return BadRequest(new { message = validation.Error });
        return ToResult(await _mapperMasters.UpdateAsync(master, request.OriginalValue, validation.Result!, MapperUser(), MapperRole(), ct));
    }

    [HttpDelete("mapper-masters/{type}")]
    public async Task<ActionResult> DeleteMapperMaster([FromRoute] string type, [FromQuery] int labId, [FromQuery] string? value, CancellationToken ct)
    {
        var (_, denied) = await ResolveMapperAdminAsync(labId, ct);
        if (denied is not null) return denied;
        var master = WorkflowMasterValueRules.Find(type);
        if (master is null) return UnknownList(type);
        if (string.IsNullOrWhiteSpace(value)) return BadRequest(new { message = "No value was specified to delete." });
        return ToResult(await _mapperMasters.DeleteAsync(master, value, MapperUser(), MapperRole(), ct));
    }

    private async Task<(ArWorkbenchUserContext? User, ActionResult? Denied)> ResolveMapperAdminAsync(int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveSettingsUserAsync(labId, ct);
        if (denied is not null) return (null, denied);
        var roles = PayerMasterRoles.RoleNames(User);
        if (!roles.Any(r => r.Replace(" ", string.Empty).Contains("ADMIN", StringComparison.OrdinalIgnoreCase)))
            return (null, Forbidden("The Denial Mapper Super Master and its lists serve every lab; only an administrator can maintain them."));
        return (user, null);
    }

    // Same required fields as DenialMapperController.Validate.
    private static string? ValidateSuperMaster(DenialMapperSaveRequest? q) =>
        q is null || new[] { q.DenialCode, q.ActionCode, q.ActionCategory, q.Task, q.RecommendedAction, q.SLA, q.Priority }.Any(string.IsNullOrWhiteSpace)
            ? "Complete all required fields: Denial Code, Action Category (and its Action Code), Task, Recommended Action, SLA and Priority."
            : null;

    private string MapperUser() => CurrentUserName() is { Length: > 0 } name ? name : "ARWorkbench";
    private string MapperRole() => string.Join(", ", PayerMasterRoles.RoleNames(User));

    private ActionResult ToResult(WorkflowMasterSaveResult result) => result.Status switch
    {
        WorkflowMasterSaveStatus.Ok => Ok(new { message = result.Message }),
        WorkflowMasterSaveStatus.NotFound => NotFound(new { message = result.Message }),
        _ => Conflict(new { message = result.Message })
    };

    private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private async Task<IReadOnlyList<string>> ActiveDenialCategoriesAsync(int labId, CancellationToken ct)
    {
        var data = await _repository.GetMasterDataAsync(labId, ct);
        return data.Lists.TryGetValue(ArWorkbenchMasterRules.DenialCategoryType, out var list) ? list : [];
    }

    private async Task<(ArWorkbenchUserContext? User, ActionResult? Denied)> ResolveSettingsUserAsync(int labId, CancellationToken ct)
    {
        var (user, denied) = await ResolveUserAsync(labId, ct);
        if (denied is not null) return (null, denied);
        if (!user!.Permissions.ManageSettings)
            return (null, Forbidden("Only an AR Workbench administrator can maintain master values and denial codes."));
        return (user, null);
    }

    private ActionResult ToResult(ArWorkbenchSaveResult result) => result.Status switch
    {
        ArWorkbenchSaveStatus.Ok => Ok(new { message = result.Message }),
        ArWorkbenchSaveStatus.NotFound => NotFound(new { message = result.Message }),
        ArWorkbenchSaveStatus.Invalid => BadRequest(new { message = result.Message }),
        _ => Conflict(new { message = result.Message })
    };

    private ActionResult UnknownList(string type) => NotFound(new { message = $"\"{type}\" is not an AR Workbench master list." });

    // ==========================================================================================
    // Identity, lab access, workbench role
    // ==========================================================================================

    private async Task<(ArWorkbenchUserContext? User, ActionResult? Denied)> ResolveUserAsync(int labId, CancellationToken ct)
    {
        if (labId <= 0) return (null, BadRequest(new { message = "LabId is required." }));
        if (!await CanAccessLabAsync(labId, ct))
            return (null, Forbidden("Access denied. You can open the AR Workbench only for your authorized labs."));

        // Switched off in LRN Metrics Admin > Manage Labs: closed to everyone, admins included,
        // until it is enabled there again.
        if ((await _repository.GetDisabledLabIdsAsync(ct)).Contains(labId))
            return (null, Forbidden("This lab is inactive. An administrator can enable it in LRN Metrics under Admin > Manage Labs."));

        var user = await _repository.GetUserContextAsync(labId, CurrentUserName(), SiteAdminRole(), ct);
        if (user is null)
            return (null, Forbidden("You do not have an AR Workbench role. Ask an administrator to give you one of the 'AR Workbench - ...' roles."));

        // T068: a deactivated client stays open only to the administrators who can reactivate it.
        if ((await _repository.GetInactiveClientLabIdsAsync(ct)).Contains(labId))
        {
            if (!user.SiteAdmin && !user.Permissions.ManageSettings)
                return (null, Forbidden("This client is deactivated in the AR Workbench. Contact your administrator."));
            user.ClientActive = false;
        }
        return (user, null);
    }

    private static bool IsAdminOrManager(ArWorkbenchUserContext user)
        => user.RoleCode is "admin" or "manager";

    private ObjectResult Forbidden(string message)
        => StatusCode(StatusCodes.Status403Forbidden, new { message });

    // Compared with case and spaces removed, as elsewhere: "Super Admin", "SuperAdmin", "superadmin".
    private static readonly string[] AllLabAdminRoles = ["SUPERADMIN", "ADMIN", "LRNADMIN"];
    private const string LabAdminRole = "LABADMIN";

    /// <summary>
    /// The caller's LRN Metrics admin role, or null. Super Admin (and the equivalent Admin / LRN
    /// Admin) and Lab Admin open every AR Workbench page. Which labs they can open is NOT decided
    /// here: that stays with <see cref="CanAccessLabAsync"/>, and the token lists every lab for a
    /// Super Admin but only the assigned labs for a Lab Admin.
    /// </summary>
    private string? SiteAdminRole()
    {
        var roles = User.Claims
            .Where(c => c.Type == ClaimTypes.Role || string.Equals(c.Type, "role", StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .ToList();
        static string Norm(string r) => r.Replace(" ", string.Empty).ToUpperInvariant();
        return roles.FirstOrDefault(r => AllLabAdminRoles.Contains(Norm(r)))
            ?? roles.FirstOrDefault(r => Norm(r) == LabAdminRole);
    }

    private async Task<bool> CanAccessLabAsync(int labId, CancellationToken ct)
    {
        // No lab bypass for admins: the token already lists every lab for a Super Admin and only
        // the assigned labs for a Lab Admin.
        var tokenLabs = LabsFromToken();
        if (tokenLabs.Count > 0) return tokenLabs.Any(l => l.LabId == labId);
        var labs = await _workflowService.GetLabsForUserAsync(CurrentUserName(), ct);
        return labs.Any(lab => lab.LabId == labId);
    }

    private List<DenialWorkflowLabOption> LabsFromToken()
    {
        var ids = User.Claims.Where(c => string.Equals(c.Type, "lab_id", StringComparison.OrdinalIgnoreCase)).Select(c => c.Value).ToList();
        var names = User.Claims.Where(c => string.Equals(c.Type, "lab_name", StringComparison.OrdinalIgnoreCase)).Select(c => c.Value).ToList();
        var labs = new List<DenialWorkflowLabOption>();
        for (var i = 0; i < ids.Count; i++)
        {
            if (!int.TryParse(ids[i], out var id) || id <= 0 || labs.Any(l => l.LabId == id)) continue;
            labs.Add(new DenialWorkflowLabOption { LabId = id, LabName = i < names.Count ? names[i] : $"Lab {id}" });
        }
        return labs;
    }

    private string CurrentUserName()
        => FirstClaim(ClaimTypes.Name, "name", "preferred_username", "unique_name", "upn") ?? FirstClaim(ClaimTypes.Email, "email") ?? string.Empty;

    private string? FirstClaim(params string[] names)
    {
        foreach (var name in names)
        {
            var value = User.Claims.FirstOrDefault(c => string.Equals(c.Type, name, StringComparison.OrdinalIgnoreCase))?.Value;
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }
}
