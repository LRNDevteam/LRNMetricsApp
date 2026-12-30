using LRN.CashForecast;
using Xunit;

namespace LRN.CashForecast.Tests;

/// <summary>Part 2: standardise and standardise_lines.</summary>
[Collection("golden")]
public class StandardiserTests(GoldenFixture g)
{
    [Fact]
    public void Golden_standardise_issues_match()
    {
        var expected = g.Expected.GetProperty("standardise_issues").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());
        Assert.Equal(expected, g.Std.Issues.ToDictionary(k => k.Key, k => k.Value));
        Assert.Equal(13_838, g.Std.Claims.Count);
    }

    [Fact]
    public void Golden_line_issues_match()
    {
        var expected = g.Expected.GetProperty("line_issues").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());
        Assert.Equal(expected, g.Lines.Issues.ToDictionary(k => k.Key, k => k.Value));
        Assert.Equal(25_606, g.Lines.Lines.Values.Sum(l => l.Count));
    }

    [Fact]
    public void Client_words_are_mapped()
    {
        var c = g.Std.Claims.First(x => x.Id == "SL-000002");
        Assert.Equal("OPEN", c.Status);            // "No Response"
        Assert.Equal("PATIENT_RESP", c.WorkStatus); // "Deductible"
        Assert.Equal("insurance", c.Type);
    }

    private static Dictionary<string, string?> Row(string id, string payer, string status = "open", string? extra = null)
    {
        var r = new Dictionary<string, string?>
        {
            ["claim_id"] = id, ["payer"] = payer, ["dos"] = "2026-01-05", ["submitted"] = "Y", ["status"] = status,
            ["expected_amount"] = "$1,200.50", ["ins_paid"] = "0", ["payment_date"] = "", ["work_status"] = extra,
        };
        return r;
    }

    [Fact]
    public void Fallbacks_are_counted_and_rows_never_fail()
    {
        var cfg = new LabForecastConfig();
        var rows = new List<Dictionary<string, string?>>
        {
            Row("A1", "Aetna"),
            Row("A1", "Aetna"),                                   // duplicate
            Row("", "Aetna"),                                     // missing id
            Row("A2", "  "),                                      // missing payer
            Row("A3", "aetna", "Weird status", "Odd queue"),      // unmapped status + work status
            new() { ["claim_id"] = "A4", ["payer"] = "AETNA", ["dos"] = "bad" },
            new() { ["claim_id"] = "A5", ["payer"] = "Aetna", ["dos"] = "2026-01-05", ["expected_amount"] = "abc",
                    ["ins_paid"] = "10", ["payment_date"] = "", ["status"] = "PAID" },
        };
        var r = Standardiser.Standardise(rows, cfg);

        Assert.Equal(["A1", "A3", "A5"], r.Claims.Select(c => c.Id));
        Assert.Equal(1, r.Issues[Standardiser.IssueDuplicate]);
        Assert.Equal(1, r.Issues[Standardiser.IssueMissingClaimId]);
        Assert.Equal(1, r.Issues[Standardiser.IssueMissingPayer]);
        Assert.Equal(1, r.Issues[Standardiser.IssueBadDos]);
        Assert.Equal(1, r.Issues[Standardiser.IssueUnmappedStatus]);
        Assert.Equal(1, r.Issues[Standardiser.IssueUnmappedWorkStatus]);
        Assert.Equal(1, r.Issues[Standardiser.IssueBadExpected]);
        Assert.Equal(1, r.Issues[Standardiser.IssuePaidNoDate]);
        Assert.Equal(1200.50, r.Claims[0].ExpectedAmount);
        Assert.All(r.Claims, c => Assert.Equal("Aetna", c.Payer));   // "aetna" merged into the more common spelling
        Assert.False(r.Claims[2].Submitted);                           // no submitted flag, no submitted_date
    }
}
