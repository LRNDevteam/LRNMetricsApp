using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using LabMetricsDashboard.Controllers;
using LabMetricsDashboard.Models.Menu;
using LabMetricsDashboard.Services;
using LabMetricsDashboard.Services.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Xunit;

namespace LabMetricsDashboard.Tests;

/// <summary>Admin > Access Control: each tab saves on its own, or all together.</summary>
public sealed class AccessControlTests
{
    /// <summary>Records the calls made; the one named <see cref="FailOn"/> is refused by the API.</summary>
    public class Recorder : DispatchProxy
    {
        public List<string> Calls { get; } = [];
        public string? FailOn { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls.Add(method!.Name);
            if (method.Name == FailOn) return Task.FromException(new InvalidOperationException("""{"message":"Unknown feature 'X'."}"""));
            return method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        }
    }

    private static (AdminController Controller, Recorder Api, Recorder Menu) Create(string? failOn = null)
    {
        var api = DispatchProxy.Create<IMenuApiClient, Recorder>();
        var menu = DispatchProxy.Create<IMenuService, Recorder>();
        ((Recorder)(object)api).FailOn = failOn;
        return (new AdminController(null!, null!, api, menu, null!, Options.Create(new HybridAuthOptions())), (Recorder)(object)api, (Recorder)(object)menu);
    }

    private static string Body(object? value) => JsonSerializer.Serialize(value);

    [Fact]
    public async Task One_tab_is_saved_without_touching_the_others()
    {
        var (controller, api, menu) = Create();

        var result = await controller.SaveAccessControl(new RoleAccessSaveDto { RoleId = 3, Reports = [] }, default);

        Assert.Equal("""{"saved":["reports"]}""", Body(Assert.IsType<JsonResult>(result).Value));
        Assert.Equal([nameof(IMenuApiClient.SaveRoleReportVisibilityAsync)], api.Calls);
        Assert.Equal([nameof(IMenuService.InvalidateCache)], menu.Calls);
    }

    [Fact]
    public async Task All_tabs_can_be_saved_together()
    {
        var (controller, _, _) = Create();

        var result = await controller.SaveAccessControl(new RoleAccessSaveDto { RoleId = 3, MenuIds = [1], Features = [], Reports = [] }, default);

        Assert.Equal("""{"saved":["menus","features","reports"]}""", Body(Assert.IsType<JsonResult>(result).Value));
    }

    [Fact]
    public async Task A_failure_says_which_tabs_were_already_saved()
    {
        var (controller, api, menu) = Create(nameof(IMenuApiClient.SaveRoleFeaturesAsync));

        var result = await controller.SaveAccessControl(new RoleAccessSaveDto { RoleId = 3, MenuIds = [1], Features = [], Reports = [] }, default);

        using var body = JsonDocument.Parse(Body(Assert.IsType<BadRequestObjectResult>(result).Value));
        Assert.Equal("Unknown feature 'X'.", body.RootElement.GetProperty("message").GetString());
        Assert.Equal("""["menus"]""", body.RootElement.GetProperty("saved").GetRawText());
        Assert.DoesNotContain(nameof(IMenuApiClient.SaveRoleReportVisibilityAsync), api.Calls);
        Assert.Equal([nameof(IMenuService.InvalidateCache)], menu.Calls);
    }

    [Fact]
    public async Task A_role_is_required()
    {
        var (controller, api, _) = Create();

        Assert.IsType<BadRequestObjectResult>(await controller.SaveAccessControl(new RoleAccessSaveDto { MenuIds = [1] }, default));
        Assert.Empty(api.Calls);
    }
}
