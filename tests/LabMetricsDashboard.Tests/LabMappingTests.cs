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
        var controller = new LabMappingController(new OneVersionPerLab(), Access(), new LabMappingTargetResolver(),
            NullLogger<LabMappingController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = User("Lab Admin") } }
        };

        IActionResult[] refused =
        [
            await controller.Mapping(2, Claim, default),
            await controller.VersionJson(2, default),
            await controller.Diff(4, 2, default),
            await controller.Audit(2, null, null, null, null),
            await controller.ExportAudit(2, null, null, null, null, null, default)
        ];
        Assert.All(refused, r => Assert.Equal(403, Assert.IsType<ObjectResult>(r).StatusCode));

        Assert.IsType<JsonResult>(await controller.Mapping(4, Claim, default));
        Assert.IsType<JsonResult>(await controller.VersionJson(4, default));
        Assert.IsType<JsonResult>(await controller.Audit(null, null, null, null, null)); // the stub checks the scope

        var page = Assert.IsType<LabMappingPageViewModel>(Assert.IsType<ViewResult>(await controller.Index(default)).Model);
        Assert.Equal([4], page.Labs.Select(l => l.LabId));
    }

    /// <summary>Labs 2 and 4, each with one version whose id is the lab's id.</summary>
    private sealed class OneVersionPerLab : ILabMappingRepository
    {
        private static LabMappingVersionInfo Info(int id) => new(id, id, Claim, 1, "Active", "r", "u", default, null, null, null);

        public Task<IReadOnlyList<LabMappingLab>> GetLabsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LabMappingLab>>([new(2, "Two", true), new(4, "Four", true)]);

        public Task<IReadOnlyList<LabMappingVersionInfo>> GetVersionsAsync(int labId, string schemaType, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<LabMappingVersionInfo>>([Info(labId)]);

        public Task<LabMappingVersion?> GetVersionAsync(int versionId, CancellationToken ct) =>
            Task.FromResult<LabMappingVersion?>(new LabMappingVersion(Info(versionId), """{"Columns":[]}"""));

        public Task<(IReadOnlyList<LabMappingAuditRow> Rows, int Total)> GetAuditAsync(LabMappingAuditFilter filter, int skip, int take, CancellationToken ct)
        {
            Assert.Equal([4], filter.AllowedLabIds!);
            return Task.FromResult<(IReadOnlyList<LabMappingAuditRow>, int)>(([], 0));
        }
    }
}
