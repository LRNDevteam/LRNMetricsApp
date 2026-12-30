using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using LabMetricsDashboard.Controllers;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Services;
using LabMetricsDashboard.Services.LabMapping;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LabMetricsDashboard.Tests;

/// <summary>Admin > Lab Mapping Manager: differences between versions, lab scope, and the SQL column shown.</summary>
public sealed class LabMappingTests
{
    private const string Claim = LabMappingSchemaTypes.ClaimLevel;

    // ── Differences ───────────────────────────────────────────────────────────

    private static IReadOnlyList<LabMappingChange> Compare(string from, string to, string type = Claim) =>
        LabMappingDiff.Compare(LabMappingDocument.Parse(type, from), LabMappingDocument.Parse(type, to));

    [Fact]
    public void An_added_alias_is_one_update()
    {
        var change = Assert.Single(Compare(
            """{"Columns":[{"Name":"VisitNum","Required":true}]}""",
            """{"Columns":[{"Name":"VisitNum","Required":true,"Aliases":["Visit, No","Enc"]}]}"""));

        Assert.Equal(new LabMappingChange("Updated", "VisitNum", "Aliases", null, "Visit, No | Enc"), change);
    }

    [Fact]
    public void Added_and_removed_columns_list_their_properties()
    {
        var changes = Compare("""{"Columns":[{"Name":"Old"}]}""", """{"Columns":[{"Name":"New"}]}""");

        Assert.Equal(
            [new LabMappingChange("Added", "New", "Name", null, "New"), new LabMappingChange("Removed", "Old", "Name", "Old", null)],
            changes);
    }

    [Fact]
    public void Order_and_defaults_are_not_changes()
    {
        Assert.Empty(Compare(
            """{"Columns":[{"Name":"A"},{"Name":"B","Required":false}]}""",
            """{"Columns":[{"Name":"B"},{"Name":"A","Aliases":[],"KeepRaw":false}]}"""));
    }

    [Fact]
    public void Lis_columns_are_matched_by_their_sql_column()
    {
        var change = Assert.Single(Compare(
            """{"Columns":[{"ExcelColName":"Req #","SQLColName":"Accession"}]}""",
            """{"Columns":[{"ExcelColName":"Req No","SQLColName":"Accession"}]}""", LabMappingSchemaTypes.Lis));

        Assert.Equal(new LabMappingChange("Updated", "Accession", "ExcelColName", "Req #", "Req No"), change);
    }

    [Fact]
    public void Settings_and_repeated_columns_are_compared()
    {
        var changes = Compare(
            """{"HeaderRow":1,"Columns":[{"Name":"Deposit Date"},{"Name":"Deposit Date","DataType":"string"}]}""",
            """{"HeaderRow":2,"Columns":[{"Name":"Deposit Date"},{"Name":"Deposit Date","DataType":"date"}]}""");

        Assert.Equal(
            [
                new LabMappingChange("Updated", LabMappingDiff.SettingsKey, "HeaderRow", "1", "2"),
                new LabMappingChange("Updated", "Deposit Date (2)", "DataType", "string", "date")
            ],
            changes);
    }

    // ── SQL column shown ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("VisitNum", "ClaimID")]
    [InlineData("Carrier", "PayerName_Raw")]
    public void Cove_claim_headers_resolve_to_their_sql_column(string header, string sqlColumn)
    {
        var field = LabMappingDocument.Parse(Claim, $$"""{"Columns":[{"Name":"{{header}}"}]}""").Fields[0];
        Assert.Equal([sqlColumn], new LabMappingTargetResolver().Resolve(4, Claim, field));
    }

    // ── Lab scope ─────────────────────────────────────────────────────────────

    private static ClaimsPrincipal User(string role) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "7"), new Claim(ClaimTypes.Role, role)], "test"));

    private static LabMappingAccessService Access()
    {
        var users = DispatchProxy.Create<IUserManagementRepository, UserLabsStub>();
        return new LabMappingAccessService(users);
    }

    /// <summary>User 7 is assigned lab 4 only. Any other repository call fails the test.</summary>
    public class UserLabsStub : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Assert.Equal(nameof(IUserManagementRepository.GetUserLabsAsync), method!.Name);
            Assert.Equal(7, args![0]);
            return Task.FromResult<IEnumerable<UserLab>>([new UserLab { LabId = 4, LabUserID = 7 }]);
        }
    }

    [Theory]
    [InlineData("Super Admin", true, true)]
    [InlineData("LRN Admin", true, true)]
    [InlineData("Lab Admin", true, false)]
    [InlineData("Lab User", false, false)]
    [InlineData("AR Manager", false, false)]
    public async Task Labs_follow_the_role(string role, bool ownLab, bool otherLab)
    {
        Assert.Equal(ownLab, await Access().CanAccessAsync(User(role), 4));
        Assert.Equal(otherLab, await Access().CanAccessAsync(User(role), 2));
    }

    [Fact]
    public async Task A_lab_admin_cannot_reach_another_labs_data_through_any_action()
    {
        var controller = Controller("Lab Admin", new OneVersionPerLab());

        IActionResult[] refused =
        [
            await controller.Mapping(2, Claim, default),
            await controller.VersionJson(2, default),
            await controller.Diff(4, 2, default),
            await controller.Audit(2, null, null, null, null),
            await controller.ExportAudit(2, null, null, null, null, null, default),
            await controller.Preview(SaveDto(2), default),
            await controller.Save(SaveDto(2), default)
        ];
        Assert.All(refused, r => Assert.Equal(403, Assert.IsType<ObjectResult>(r).StatusCode));

        Assert.IsType<JsonResult>(await controller.Mapping(4, Claim, default));
        Assert.IsType<JsonResult>(await controller.VersionJson(4, default));
        Assert.IsType<JsonResult>(await controller.Audit(null, null, null, null, null)); // the stub checks the scope

        var page = Assert.IsType<LabMappingPageViewModel>(Assert.IsType<ViewResult>(await controller.Index(default)).Model);
        Assert.Equal([4], page.Labs.Select(l => l.LabId));
    }

    private static LabMappingController Controller(string role, ILabMappingRepository repo, bool requireApproval = true) =>
        new(repo, Access(), new LabMappingTargetResolver(), NullLogger<LabMappingController>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MappingManager:RequireApproval"] = requireApproval ? "true" : "false"
            }).Build())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = User(role) } }
        };

    /// <summary>Renames VisitNum's Excel header in lab <paramref name="labId"/>'s one version.</summary>
    private static LabMappingSaveDto SaveDto(int labId, string reason = "Lab renamed the column") => new()
    {
        LabId = labId,
        SchemaType = Claim,
        BaseVersionId = labId,
        RowVersion = Convert.ToBase64String(OneVersionPerLab.RowVersion),
        ChangeReason = reason,
        Fields = [new LabMappingFieldEdit("VisitNum", "Visit Number", [], "string", true)]
    };

    /// <summary>Labs 2 and 4, each with one Active version whose id is the lab's id.</summary>
    private sealed class OneVersionPerLab : ILabMappingRepository
    {
        public static readonly byte[] RowVersion = [0, 0, 0, 0, 0, 0, 0, 9];
        private const string Json = """{"Columns":[{"Name":"VisitNum","Required":true,"DataType":"string"},{"Name":"Carrier"}]}""";

        public LabMappingSaveRequest? Saved { get; private set; }
        public LabMappingSaveOutcome Outcome { get; init; } = LabMappingSaveOutcome.Saved;

        private static LabMappingVersionInfo Info(int id) => new(id, id, Claim, 1, "Active", "r", "u", default, null, null, null);

        public Task<IReadOnlyList<LabMappingLab>> GetLabsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LabMappingLab>>([new(2, "Two", true), new(4, "Four", true)]);

        public Task<IReadOnlyList<LabMappingVersionInfo>> GetVersionsAsync(int labId, string schemaType, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LabMappingVersionInfo>>([Info(labId)]);

        public Task<LabMappingVersion?> GetVersionAsync(int versionId, CancellationToken ct) =>
            Task.FromResult<LabMappingVersion?>(new LabMappingVersion(Info(versionId), Json));

        public Task<(IReadOnlyList<LabMappingAuditRow> Rows, int Total)> GetAuditAsync(LabMappingAuditFilter filter, int skip, int take, CancellationToken ct)
        {
            Assert.Equal([4], filter.AllowedLabIds!);
            return Task.FromResult<(IReadOnlyList<LabMappingAuditRow>, int)>(([], 0));
        }

        public Task<LabMappingSchemaState?> GetSchemaStateAsync(int labId, string schemaType, CancellationToken ct) =>
            Task.FromResult<LabMappingSchemaState?>(new LabMappingSchemaState(labId, RowVersion, "u", default));

        public Task<LabMappingSaveResult> SaveVersionAsync(LabMappingSaveRequest request, CancellationToken ct)
        {
            Saved = request;
            return Task.FromResult(Outcome == LabMappingSaveOutcome.Saved
                ? new LabMappingSaveResult(Outcome, 10, 2)
                : new LabMappingSaveResult(Outcome, ModifiedBy: "someone.else", ModifiedOn: new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc)));
        }
    }

    // ── Editing ───────────────────────────────────────────────────────────────

    [Fact]
    public void A_renamed_claim_header_is_added_as_an_alias_and_the_name_is_kept()
    {
        var json = LabMappingEditor.Apply(Claim, """{"Columns":[{"Name":"VisitNum","Required":true,"Aliases":["Enc"]}]}""",
            [new LabMappingFieldEdit("VisitNum", "Visit Number", ["Enc"], "string", true)]);

        var field = LabMappingDocument.Parse(Claim, json).Fields.Single();
        Assert.Equal("VisitNum", field.SourceHeader);
        Assert.Equal(["Visit Number", "Enc"], field.Aliases);
        Assert.Equal("string", field.DataType);
    }

    [Fact]
    public void A_renamed_lis_header_replaces_the_excel_column_and_other_properties_are_kept()
    {
        var json = LabMappingEditor.Apply(LabMappingSchemaTypes.Lis,
            """{"SheetName":"Masterfile","Columns":[{"ExcelColName":"Req #","SQLColName":"Accession","Required":true,"Note":"x"}]}""",
            [new LabMappingFieldEdit("Accession", " Req No ", [], "string", true)]);

        var document = LabMappingDocument.Parse(LabMappingSchemaTypes.Lis, json);
        var field = document.Fields.Single();
        Assert.Equal("Req No", field.SourceHeader);
        Assert.Equal("x", LabMappingDocument.Display(field.Properties["Note"]));
        Assert.Equal("Masterfile", LabMappingDocument.Display(document.Settings["SheetName"]));
    }

    [Fact]
    public void An_unknown_column_is_refused()
    {
        Assert.Throws<ArgumentException>(() => LabMappingEditor.Apply(Claim, """{"Columns":[{"Name":"A"}]}""",
            [new LabMappingFieldEdit("B", "X", [], "string", false)]));
    }

    [Fact]
    public void A_new_duplicate_header_is_an_error_but_an_old_one_is_only_a_warning()
    {
        const string old = """{"Columns":[{"Name":"Dob"},{"Name":"DOB "},{"Name":"Payer"}]}""";

        var unchanged = LabMappingEditor.Validate(Claim, old, old);
        Assert.True(unchanged.IsValid);
        Assert.Single(unchanged.Warnings);

        var added = LabMappingEditor.Validate(Claim, """{"Columns":[{"Name":"Dob"},{"Name":"DOB "},{"Name":"Payer","Aliases":["Pay-er Name","payer name"]},{"Name":"Payer Name"}]}""", old);
        Assert.Contains(added.Errors, e => e.Contains("Payer Name") || e.Contains("Pay-er Name"));
    }

    [Fact]
    public void Blank_headers_unknown_types_and_unmapped_required_columns_are_errors()
    {
        const string old = """{"Columns":[{"ExcelColName":"Req","SQLColName":"Accession","Required":true}]}""";
        var result = LabMappingEditor.Validate(LabMappingSchemaTypes.Lis,
            """{"Columns":[{"ExcelColName":" ","SQLColName":"Accession","Required":true,"DataType":"money"}]}""", old);

        Assert.Equal(3, result.Errors.Count);
    }

    [Fact]
    public void A_mapping_the_worker_cannot_read_is_an_error()
    {
        Assert.False(LabMappingEditor.Validate(Claim, """{"Columns":[{"Name":"A","Required":"maybe"}]}""", null).IsValid);
    }

    [Fact]
    public void A_formula_cannot_be_required()
    {
        var result = LabMappingEditor.Validate(Claim,
            """{"Columns":[{"Name":"[Claim ICD List] {ICDCode}","Required":true},{"Name":"Claim ICD List"}]}""", null);

        Assert.Contains("formula", Assert.Single(result.Errors));
    }

    // ── Saving ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Lab Admin", true, "PendingApproval")]
    [InlineData("Lab Admin", false, "Active")]
    [InlineData("Super Admin", true, "Active")]
    public async Task A_save_is_active_or_waits_for_approval_by_role(string role, bool requireApproval, string status)
    {
        var repo = new OneVersionPerLab();

        Assert.IsType<JsonResult>(await Controller(role, repo, requireApproval).Save(SaveDto(4), default));

        Assert.Equal(status, repo.Saved!.Status);
        Assert.Equal("Lab renamed the column", repo.Saved.ChangeReason);
        Assert.Equal(OneVersionPerLab.RowVersion, repo.Saved.ExpectedRowVersion);
        Assert.Equal(new LabMappingChange("Updated", "VisitNum", "Aliases", null, "Visit Number"), Assert.Single(repo.Saved.Changes));
    }

    [Fact]
    public async Task A_save_needs_a_reason_and_a_change()
    {
        var repo = new OneVersionPerLab();
        var controller = Controller("Super Admin", repo);

        Assert.IsType<BadRequestObjectResult>(await controller.Save(SaveDto(4, "  "), default));

        var unchanged = SaveDto(4);
        unchanged.Fields = [new LabMappingFieldEdit("VisitNum", "VisitNum", [], "string", true)];
        Assert.IsType<BadRequestObjectResult>(await controller.Save(unchanged, default));
        Assert.Null(repo.Saved);
    }

    [Fact]
    public async Task A_save_from_an_out_of_date_page_names_who_changed_it()
    {
        var result = await Controller("Super Admin", new OneVersionPerLab { Outcome = LabMappingSaveOutcome.Conflict }).Save(SaveDto(4), default);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Contains("someone.else", System.Text.Json.JsonSerializer.Serialize(conflict.Value));
    }
}
