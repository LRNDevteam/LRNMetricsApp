using System;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using LabMetricsDashboard.Services.RevenueAnalysis;
using Xunit;

namespace LabMetricsDashboard.Tests;

/// <summary>
/// Revenue Analysis builder: the one build path shared by the admin's on-demand build and the weekly
/// build. The weekly build relies on it being deterministic (same rows + same as-of date = same page),
/// so a rebuilt week shows the same figures its AI insights were written from.
/// </summary>
public sealed class RevenueAnalysisBuilderTests
{
    private static readonly string[] ClaimColumns =
        ["ClaimID", "DateofService", "PayerName", "ClaimStatus", "DenialCode", "ChargeAmount", "InsurancePayment",
         "TotalAdjustments", "InsuranceBalance", "PatientBalance"];

    private static readonly string[] LineColumns =
        ["ClaimID", "DateofService", "CPTCode", "Units", "ChargeAmount", "InsurancePayment", "TotalAdjustments", "InsuranceBalance"];

    private static RevenueAnalysisBuildInput Input(RevenueAnalysisMasters? masters = null, DateOnly? from = null, DateOnly? to = null) => new()
    {
        LabDisplayName = "Cove",
        SourceLabel = "Weekly snapshot — week 12.04.2026-12.10.2026",
        SourceShort = "Snapshot 12/11/2026",
        AsOf = new DateTime(2026, 12, 11),
        DosFrom = from,
        DosTo = to,
        MaxClaims = 1000,
        Masters = masters ?? new RevenueAnalysisMasters(),
    };

    private static Task Fill(RevenueAnalysisDataset data, Action<string> report, CancellationToken ct)
    {
        data.BeginClaims(ClaimColumns);
        data.AddClaim(["C1", "2025-03-10", "Aetna", "Fully Paid", "", "300", "250", "50", "0", "0"]);
        data.AddClaim(["C2", "2026-11-20", "Cigna", "Fully Denied", "CO-16", "400", "0", "0", "400", "0"]);
        data.AddClaim(["C1", "2025-03-10", "Aetna", "Fully Paid", "", "300", "250", "50", "0", "0"]);   // duplicate
        data.BeginLines(LineColumns);
        data.AddLine(["C1", "2025-03-10", "80305", "1", "300", "250", "50", "0"]);
        data.AddLine(["C2", "2026-11-20", "87798", "1", "400", "0", "0", "400"]);
        data.AddLine(["ZZ", "2026-11-20", "87798", "1", "10", "0", "0", "10"]);                         // no such claim
        return Task.CompletedTask;
    }

    private static async Task<(RevenueAnalysisBuildResult Result, byte[] Html)> BuildAsync(RevenueAnalysisBuildInput input)
    {
        using var gz = new MemoryStream();
        var result = await RevenueAnalysisBuilder.BuildAsync(input, Fill, gz, null, CancellationToken.None);
        gz.Position = 0;
        using var html = new MemoryStream();
        await using (var unzip = new GZipStream(gz, CompressionMode.Decompress)) await unzip.CopyToAsync(html);
        return (result, html.ToArray());
    }

    [Fact]
    public async Task Same_rows_and_as_of_date_give_the_same_page()
    {
        var (_, first) = await BuildAsync(Input());
        var (_, second) = await BuildAsync(Input());
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task No_dos_window_keeps_every_claim_and_reports_the_range_present()
    {
        var (r, html) = await BuildAsync(Input());
        Assert.Equal(2, r.Claims);
        Assert.Equal(2, r.Lines);
        Assert.Equal(1, r.DuplicateClaimsSkipped);
        Assert.Equal(1, r.UnmatchedLinesSkipped);
        Assert.Equal(new DateOnly(2025, 3, 10), r.DataDosMin);
        Assert.Equal(new DateOnly(2026, 11, 20), r.DataDosMax);
        Assert.Equal(html.LongLength, r.UncompressedBytes);
        Assert.Contains(r.Warnings, w => w.Contains("duplicate ClaimID", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dos_window_still_applies_to_the_admin_build()
    {
        var (r, _) = await BuildAsync(Input(from: new DateOnly(2026, 1, 1)));
        Assert.Equal(1, r.Claims);
        Assert.Equal(new DateOnly(2026, 11, 20), r.DataDosMin);
    }

    [Fact]
    public async Task Master_warnings_reach_the_result()
    {
        var masters = new RevenueAnalysisMasters();
        masters.Warnings.Add("The Fee Schedule could not be read - CPT codes show without descriptions.");
        var (r, _) = await BuildAsync(Input(masters));
        Assert.Contains(masters.Warnings[0], r.Warnings);
    }

    [Fact]
    public async Task An_empty_source_fails_with_a_clear_message()
    {
        using var gz = new MemoryStream();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RevenueAnalysisBuilder.BuildAsync(
            Input(), (data, _, _) => { data.BeginClaims(ClaimColumns); return Task.CompletedTask; }, gz, null, CancellationToken.None));
        Assert.Contains("No claims", ex.Message, StringComparison.Ordinal);
    }

    private static string AiBlob(byte[] html)
    {
        var page = System.Text.Encoding.UTF8.GetString(html);
        const string open = "<script id=\"ai-insights-blob\" type=\"application/json\">";
        int start = page.IndexOf(open, StringComparison.Ordinal);
        Assert.True(start >= 0, "The page has no AI insights slot.");
        start += open.Length;
        int end = page.IndexOf("</script>", start, StringComparison.Ordinal);
        return page[start..end];
    }

    [Fact]
    public async Task Without_ai_insights_the_slot_is_empty_and_the_page_keeps_its_own()
    {
        var (_, html) = await BuildAsync(Input());
        var page = System.Text.Encoding.UTF8.GetString(html);
        Assert.Equal("", AiBlob(html));
        Assert.DoesNotContain("__LRN_", page, StringComparison.Ordinal);
        Assert.Contains("function renderInsights(", page, StringComparison.Ordinal);
        Assert.Contains("window.__raReady = true", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ai_insights_are_embedded_and_cannot_close_the_script_block()
    {
        const string json = """{"schema_version":"1","pages":[{"page_id":"overview","headline":"</script><img src=x onerror=alert(1)> & __LRN_DATA_BLOB__"}]}""";
        var (_, html) = await BuildAsync(Input() with { AiInsightsJson = json });
        var blob = AiBlob(html);

        Assert.DoesNotContain("<", blob, StringComparison.Ordinal);
        using var doc = System.Text.Json.JsonDocument.Parse(blob);
        Assert.Equal("</script><img src=x onerror=alert(1)> & __LRN_DATA_BLOB__",
            doc.RootElement.GetProperty("pages")[0].GetProperty("headline").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void Unusable_ai_insights_give_an_empty_slot(string? json) =>
        Assert.Equal("", RevenueAnalysisHtmlWriter.ScriptSafeJson(json));

    [Theory]
    [InlineData("Cove", "cove")]
    [InlineData("PCR Dx  AL", "pcr_dx_al")]
    [InlineData("!!!", "lab")]
    public void File_tag_is_safe(string name, string expected) =>
        Assert.Equal(expected, RevenueAnalysisBuilder.FileTag(name));
}
