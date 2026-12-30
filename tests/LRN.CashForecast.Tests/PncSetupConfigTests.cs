using LRN.CashForecast;
using Xunit;

namespace LRN.CashForecast.Tests;

/// <summary>The PNC initial config in Database/CashForecast/PNC is one the dashboard will accept.</summary>
public class PncSetupConfigTests
{
    private static string RepoFile(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine([dir.FullName, .. parts]);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    private static string SeedJson()
    {
        var sql = File.ReadAllText(RepoFile("Database", "CashForecast", "PNC", "01_LRNMaster_PNC_CashForecastConfig.sql"));
        const string start = "DECLARE @json NVARCHAR(MAX) = N'";
        int a = sql.IndexOf(start, StringComparison.Ordinal) + start.Length;
        int b = sql.IndexOf("}';", a, StringComparison.Ordinal) + 1;
        Assert.True(a > start.Length && b > a, "config literal not found");
        var json = sql[a..b];
        Assert.DoesNotContain("'", json);   // a quote would end the SQL literal early
        return json;
    }

    [Fact]
    public void Pnc_config_parses_and_validates()
    {
        var cfg = LabForecastConfig.Parse(SeedJson());
        Assert.Empty(cfg.Validate());
        Assert.Equal("PNC", cfg.Client);
        // The reporting team's method (PNC_Forecasting, 12/17 and 12/23/2026).
        Assert.Equal(LabForecastConfig.ExpectedGroupPanelMode, cfg.ExpectedAmountMethodOrDefault);
        Assert.Equal(9, cfg.LookbackMonthsOrDefault);
        Assert.Equal(ForecastParams.GroupCountHistory, cfg.ResolveParams().GroupCount);
        Assert.True(cfg.WriteOffByReason);
        Assert.True(cfg.TestCategoryFromPanel);
        Assert.Equal(["Carelon Behavioral Health"], cfg.NotCredentialedPayers);
        Assert.Equal(10, cfg.StatusMap.Count);
        Assert.Empty(cfg.WorkStatusMap);   // work status from the billing Status column, not the AR Workbench
        Assert.Equal(8, cfg.WorkStatusRules!.Count);
        Assert.Equal("ON_HOLD", cfg.WorkStatusRules[0].WorkStatus);   // "Paid (Hold)" / "Denied (Hold)" are on hold first
    }

    [Theory]
    [InlineData("Accepted", "No Response", "NONE")]
    [InlineData("Accepted (Medical Records Sent)", "No Response", "NONE")]
    [InlineData("Paid (Hold)", "Fully Paid", "ON_HOLD")]
    [InlineData("Denied (Hold)", "Fully Denied", "ON_HOLD")]
    [InlineData("Paid", "No Response", "PAID_NOT_POSTED")]
    [InlineData("Paid (Draft)", "No Response", "PAID_NOT_POSTED")]
    [InlineData("Denied (Missing Info)", "Fully Denied", "DENIAL_WORKING")]
    [InlineData("Accepted", "Partially Denied", "DENIAL_WORKING")]
    [InlineData("Rejected", "No Response", "DENIAL_WORKING")]
    [InlineData("Draft", "Unbilled", "DENIAL_WORKING")]
    [InlineData("Accepted (Missing Info)", "No Response", "DENIAL_WORKING")]
    public void Pnc_work_status_rules_follow_the_reporting_teams_order(string status, string claimStatus, string expected)
    {
        var rules = LabForecastConfig.Parse(SeedJson()).WorkStatusRules!;
        Assert.Equal(expected, rules.FirstOrDefault(r => r.IsMatch(status, claimStatus))?.WorkStatus ?? "NONE");
    }
}
