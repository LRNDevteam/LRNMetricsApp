using ClosedXML.Excel;
using LabMetricsDashboard.Filters;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Services.LabMapping;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace LabMetricsDashboard.Controllers;

/// <summary>
/// Admin > Lab Mapping Manager: the Excel headers each lab's Claim Level, Line Level and LIS files are
/// read with, and their history. Full admins see every lab; a Lab Admin sees only their own, checked on
/// every action by <see cref="LabMappingAccessService"/>.
/// </summary>
[Authorize(Policy = MenuAccessFilter.UserAdminPolicy)]
public sealed class LabMappingController : Controller
{
    private const int MaxExportRows = 100_000;
    private const string SetupMissing = "The Lab Mapping tables are not installed. Run the scripts in Database/LabMetricsDashboard/LabMappingManager on LRNMaster.";

    private readonly ILabMappingRepository _repo;
    private readonly LabMappingAccessService _access;
    private readonly LabMappingTargetResolver _targets;
    private readonly ILogger<LabMappingController> _logger;

    public LabMappingController(ILabMappingRepository repo, LabMappingAccessService access, LabMappingTargetResolver targets,
        ILogger<LabMappingController> logger)
    {
        _repo = repo;
        _access = access;
        _targets = targets;
        _logger = logger;
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        try
        {
            var allowed = await _access.AllowedLabIdsAsync(User);
            var labs = (await _repo.GetLabsAsync(ct)).Where(l => allowed is null || allowed.Contains(l.LabId)).ToList();
            return View(new LabMappingPageViewModel { Labs = labs });
        }
        catch (SqlException ex) when (ex.Number == 208) // Invalid object name: tables not installed
        {
            _logger.LogWarning(ex, "The Lab Mapping tables are missing.");
            return View(new LabMappingPageViewModel { SetupError = SetupMissing });
        }
    }

    /// <summary>The Active mapping and the version list of one lab + schema type.</summary>
    [HttpGet]
    public async Task<IActionResult> Mapping(int labId, string schemaType, CancellationToken ct)
    {
        if (!LabMappingSchemaTypes.IsValid(schemaType)) return BadRequest(new { message = "Unknown schema type." });
        if (!await _access.CanAccessAsync(User, labId)) return Refused();

        var versions = await _repo.GetVersionsAsync(labId, schemaType, ct);
        var active = versions.FirstOrDefault(v => v.Status == "Active");
        var mapping = active is null ? null : await _repo.GetVersionAsync(active.VersionId, ct);

        return Json(new
        {
            active,
            versions,
            fields = mapping is null
                ? []
                : LabMappingDocument.Parse(schemaType, mapping.MappingJson).Fields.Select(f => new
                {
                    f.Key,
                    f.SourceHeader,
                    f.Aliases,
                    f.DataType,
                    f.Required,
                    SqlColumns = _targets.Resolve(labId, schemaType, f)
                }).ToArray()
        });
    }

    [HttpGet]
    public async Task<IActionResult> VersionJson(int id, CancellationToken ct)
    {
        var version = await _repo.GetVersionAsync(id, ct);
        if (version is null) return NotFound(new { message = "That version does not exist." });
        if (!await _access.CanAccessAsync(User, version.Info.LabId)) return Refused();

        return Json(new { version.Info.VersionNo, version.MappingJson });
    }

    [HttpGet]
    public async Task<IActionResult> Diff(int fromId, int toId, CancellationToken ct)
    {
        var from = await _repo.GetVersionAsync(fromId, ct);
        var to = await _repo.GetVersionAsync(toId, ct);
        if (from is null || to is null) return NotFound(new { message = "That version does not exist." });
        if (!await _access.CanAccessAsync(User, from.Info.LabId) || !await _access.CanAccessAsync(User, to.Info.LabId)) return Refused();
        if (from.Info.LabId != to.Info.LabId || from.Info.SchemaType != to.Info.SchemaType)
            return BadRequest(new { message = "Only versions of the same mapping can be compared." });

        return Json(LabMappingDiff.Compare(
            LabMappingDocument.Parse(from.Info.SchemaType, from.MappingJson),
            LabMappingDocument.Parse(to.Info.SchemaType, to.MappingJson)));
    }

    [HttpGet]
    public async Task<IActionResult> Audit(int? labId, string? schemaType, string? changedBy, DateTime? fromUtc, DateTime? toUtc,
        int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        if (labId is int id && !await _access.CanAccessAsync(User, id)) return Refused();

        page = Math.Clamp(page, 1, 1_000_000);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var filter = await AuditFilterAsync(labId, schemaType, changedBy, fromUtc, toUtc);
        var (rows, total) = await _repo.GetAuditAsync(filter, (page - 1) * pageSize, pageSize, ct);
        return Json(new { rows, total, page, pageSize });
    }

    /// <param name="timeZone">The browser's time zone (IANA name), so the file shows the same times as the page.</param>
    [HttpGet]
    public async Task<IActionResult> ExportAudit(int? labId, string? schemaType, string? changedBy, DateTime? fromUtc, DateTime? toUtc,
        string? timeZone, CancellationToken ct)
    {
        if (labId is int id && !await _access.CanAccessAsync(User, id)) return Refused();

        var filter = await AuditFilterAsync(labId, schemaType, changedBy, fromUtc, toUtc);
        var (rows, _) = await _repo.GetAuditAsync(filter, 0, MaxExportRows, ct);
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone ?? "", out var zone)) zone = TimeZoneInfo.Utc;

        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Lab Mapping Audit");
        string[] headers = [$"Changed On ({zone.Id})", "Lab", "Schema", "Version", "Action", "Field", "Property", "Old Value", "New Value", "Changed By", "Client IP"];
        for (var i = 0; i < headers.Length; i++)
        {
            var cell = ws.Cell(1, i + 1);
            cell.Value = headers[i];
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1B3A4B");
        }

        var r = 2;
        foreach (var row in rows)
        {
            ws.Cell(r, 1).SetValue(TimeZoneInfo.ConvertTimeFromUtc(row.ChangedOn, zone));
            ws.Cell(r, 2).SetValue(row.LabName);
            ws.Cell(r, 3).SetValue(row.SchemaType);
            ws.Cell(r, 4).SetValue(row.VersionNo);
            ws.Cell(r, 5).SetValue(row.Action);
            ws.Cell(r, 6).SetValue(row.FieldKey ?? "");
            ws.Cell(r, 7).SetValue(row.PropertyName ?? "");
            ws.Cell(r, 8).SetValue(CellText(row.OldValue));
            ws.Cell(r, 9).SetValue(CellText(row.NewValue));
            ws.Cell(r, 10).SetValue(row.ChangedBy);
            ws.Cell(r, 11).SetValue(row.ClientIp ?? "");
            r++;
        }

        ws.Column(1).Style.DateFormat.Format = "mm/dd/yyyy hh:mm:ss AM/PM";
        ws.SheetView.FreezeRows(1);
        ws.Range(1, 1, 1, headers.Length).SetAutoFilter();
        ws.Columns().AdjustToContents(1, Math.Min(r, 200), 8, 60);

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return File(ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"Lab_Mapping_Audit_{DateTime.Now:yyyyMMdd}.xlsx");
    }

    private async Task<LabMappingAuditFilter> AuditFilterAsync(int? labId, string? schemaType, string? changedBy, DateTime? fromUtc, DateTime? toUtc) =>
        new(await _access.AllowedLabIdsAsync(User), labId, schemaType, changedBy?.Trim(), fromUtc, toUtc);

    // Excel's limit for one cell.
    private static string CellText(string? value) => value is { Length: > 32767 } ? value[..32767] : value ?? "";

    private ObjectResult Refused() =>
        StatusCode(StatusCodes.Status403Forbidden, new { message = "That lab is not assigned to you." });
}
