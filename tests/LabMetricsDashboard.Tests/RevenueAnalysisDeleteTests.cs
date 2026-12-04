using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using LabMetricsDashboard.Controllers;
using LabMetricsDashboard.Services.RevenueAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LabMetricsDashboard.Tests;

public sealed class RevenueAnalysisDeleteTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ra-delete-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static ClaimsPrincipal User(string name, params string[] roles) => new(new ClaimsIdentity(
        roles.Select(r => new Claim(ClaimTypes.Role, r)).Append(new Claim(ClaimTypes.Name, name)), "test"));

    private static RevenueAnalysisMeta Meta(string token) =>
        new() { Token = token, LabKey = "Cove", GeneratedBy = "builder", GeneratedOnUtc = DateTime.UtcNow };

    [Fact]
    public void Delete_removes_only_the_chosen_dashboard()
    {
        var service = new RevenueAnalysisService(null!, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["RevenueAnalysis:OutputFolder"] = _folder })
            .Build(), NullLogger<RevenueAnalysisService>.Instance);
        string a = new('a', 32), b = new('b', 32);
        foreach (var token in new[] { a, b })
        {
            File.WriteAllText(Path.Combine(_folder, token + ".json"), JsonSerializer.Serialize(Meta(token)));
            File.WriteAllText(Path.Combine(_folder, token + ".html.gz"), "x");
        }

        Assert.True(service.Delete(a));
        Assert.False(service.Delete("..\\" + b));   // not a token

        Assert.Null(service.GetMeta(a));
        Assert.Null(service.GetFilePath(a));
        Assert.Equal(b, Assert.Single(service.ListForLab("Cove")).Token);
    }

    [Theory]
    [InlineData("Builder", "Lab User", true)]     // their own
    [InlineData("other", "Lab User", false)]
    [InlineData("other", "Lab Admin", true)]
    [InlineData("other", "Super Admin", true)]
    public void The_builder_and_admins_may_delete(string name, string role, bool expected)
    {
        Directory.CreateDirectory(_folder);
        Assert.Equal(expected, RevenueAnalysisController.CanDelete(User(name, role), Meta(new string('a', 32))));
    }
}
