using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Services.Security;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LabMetricsDashboard.Tests;

/// <summary>
/// The Denial Dashboard snapshot scheduler calls LRN.ReportsApi with a background service token.
/// The API's lab check (RequireLabAccessFilter) admits it only for labs the token carries, so a
/// call for a lab needs that lab in the token - and only that lab, never every lab.
/// </summary>
public sealed class WorkflowJwtIssuerBackgroundTokenTests
{
    private static WorkflowJwtIssuer CreateIssuer()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DenialWorkflowAuth:JwtSigningKey"] = new string('k', 40)
            })
            .Build();
        var labs = new LabConfigOptions
        {
            LabsID = [new LabIdInfo { Id = 19, Name = "Lab Nineteen" }, new LabIdInfo { Id = 20, Name = "Lab Twenty" }]
        };
        return new WorkflowJwtIssuer(config, null!, labs);
    }

    private static JsonElement Payload(string token)
    {
        var part = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
        part = part.PadRight(part.Length + (4 - part.Length % 4) % 4, '=');
        return JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(part))).RootElement;
    }

    [Fact]
    public void Token_for_a_lab_carries_that_lab_only()
    {
        var payload = Payload(CreateIssuer().CreateBackgroundServiceToken("lrn-denial-dashboard-scheduler", 19));

        var labs = payload.GetProperty("labs").EnumerateArray().ToList();
        Assert.Single(labs);
        Assert.Equal(19, labs[0].GetProperty("labId").GetInt32());
        Assert.Equal("Lab Nineteen", labs[0].GetProperty("labName").GetString());
        Assert.Equal([WorkflowJwtIssuer.BackgroundServiceRole], payload.GetProperty("roles").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact]
    public void Token_without_a_lab_carries_no_labs()
    {
        var payload = Payload(CreateIssuer().CreateBackgroundServiceToken("lrn-denial-dashboard-scheduler"));

        Assert.Empty(payload.GetProperty("labs").EnumerateArray());
    }
}
