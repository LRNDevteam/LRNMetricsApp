using System.IO.Compression;
using System.Text.Json.Nodes;
using LRN.Foundry.Shared;
using LRN.SnapshotGenerator.RevenueAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static LRN.SnapshotGenerator.Tests.RevenueInsightFixtures;

namespace LRN.SnapshotGenerator.Tests;

/// <summary>Step 8: the AI part of the weekly build never fails the week and says why it gave nothing.</summary>
public class RevenueInsightWeeklyStageTests
{
    private static readonly RevenueInsightPrompt Prompt = new("SYSTEM PROMPT", "sha256:0123456789abcdef", "test");
    private static readonly RevenueInsightRunContext Context = new(42, "Cove", "RUN-7", "12.04.2026 - 12.10.2026");

    private static RevenueAnalysisWeeklyOptions Options(bool enabled = true) =>
        new() { AiInsights = new RevenueAnalysisAiOptions { Enabled = enabled, TimeoutMinutes = 5 } };

    private static LabSnapshotConfig Lab(bool? ai) => new()
    {
        LabKey = "Cove",
        RevenueAnalysis = ai is null ? null : new LabRevenueAnalysisConfig { Enabled = true, AiInsights = ai.Value },
    };

    private sealed class Calls { public int Extracts, Generators, Requests; }

    private static (RevenueInsightWeeklyStage Stage, Calls Calls) Make(
        Func<FoundryChatRequest, string> answer,
        Func<RevenueAnalysisSnapshot>? snapshot = null,
        RevenueAnalysisWeeklyOptions? options = null,
        Func<RevenueInsightGenerator>? generator = null)
    {
        var calls = new Calls();
        var o = options ?? Options();
        var stage = new RevenueInsightWeeklyStage(o,
            (_, _) => { calls.Extracts++; return Task.FromResult((snapshot ?? (() => Snapshot()))()); },
            () =>
            {
                calls.Generators++;
                return generator?.Invoke() ?? new RevenueInsightGenerator(new Client(r => { Interlocked.Increment(ref calls.Requests); return answer(r); }), Prompt, o.AiInsights);
            },
            NullLogger.Instance);
        return (stage, calls);
    }

    private static string Good(FoundryChatRequest r)
    {
        var input = JsonNode.Parse(Strip(r.UserPrompt))!;
        if (r.Schema?.Name == "revenue_insights_summary")
            return SummaryAnswer(input["page_results"]!.AsArray().Select(p => (string)p!["page_id"]!).Take(2).ToArray());
        return PageAnswer(PageEntry((string)input["pages"]![0]!["page_id"]!));
    }

    private static string Strip(string user)
    {
        var at = user.IndexOf("\n\nYour previous answer", StringComparison.Ordinal);
        return at < 0 ? user : user[..at];
    }

    private static string PageOf(FoundryChatRequest r) =>
        r.Schema?.Name == "revenue_insights_summary" ? "account_summary" : (string)JsonNode.Parse(Strip(r.UserPrompt))!["pages"]![0]!["page_id"]!;

    [Fact]
    public void Both_switches_are_needed()
    {
        var (on, _) = Make(Good);
        var (off, _) = Make(Good, options: Options(enabled: false));

        Assert.True(on.WantedFor(Lab(true)));
        Assert.Null(on.OffReason(Lab(true)));
        Assert.False(on.WantedFor(Lab(false)));
        Assert.False(on.WantedFor(Lab(null)));
        Assert.Contains("not switched on for this lab", on.OffReason(Lab(false)));
        Assert.False(off.WantedFor(Lab(true)));
        Assert.Contains("AiInsights:Enabled", off.OffReason(Lab(true)));
        Assert.Equal(5, on.ExtraMinutesFor(Lab(true)));
        Assert.Equal(0, on.ExtraMinutesFor(Lab(false)));
    }

    [Fact]
    public async Task All_pages_pass_gives_ok_with_everything_to_store()
    {
        var (stage, calls) = Make(Good);

        var output = await stage.RunAsync("page.html.gz", Context, CancellationToken.None);

        Assert.Equal("ok", output.Status);
        Assert.Null(output.Note);
        Assert.Equal(10, calls.Requests);
        Assert.NotNull(output.EmbedJson);
        Assert.Equal(9, JsonNode.Parse(output.EmbedJson!)!["pages"]!.AsArray().Count);
        Assert.Equal("RUN-7", (string?)JsonNode.Parse(output.StoreJson!)!["manifest"]!["run_id"]);
        Assert.Null(JsonNode.Parse(output.EmbedJson!)!["manifest"]!["run_id"]);

        // REVENUESNAPSHOT.json.gz is the snapshot the calls were given.
        using var gz = new GZipStream(new MemoryStream(output.SnapshotGzip!), CompressionMode.Decompress);
        using var reader = new StreamReader(gz);
        Assert.Equal(Snapshot().Json, reader.ReadToEnd());
    }

    [Fact]
    public async Task Some_pages_falling_back_gives_partial_with_the_kinds()
    {
        var (stage, _) = Make(r =>
        {
            if (PageOf(r) != "trends") return Good(r);
            var e = PageEntry("trends");
            e["headline"] = "Payments reached $9,999,999.";
            return PageAnswer(e);
        });

        var output = await stage.RunAsync("page.html.gz", Context, CancellationToken.None);

        Assert.Equal("partial", output.Status);
        Assert.Equal("trends: fallback (figures)", output.Note);
        Assert.DoesNotContain("9,999,999", output.Note);
        Assert.NotNull(output.EmbedJson);
    }

    [Fact]
    public async Task A_failed_summary_alone_gives_partial()
    {
        var (stage, _) = Make(r => PageOf(r) == "account_summary" ? "not json" : Good(r));

        var output = await stage.RunAsync("page.html.gz", Context, CancellationToken.None);

        Assert.Equal("partial", output.Status);
        Assert.StartsWith("account_summary: fallback", output.Note);
    }

    [Fact]
    public async Task No_page_passing_embeds_nothing_but_keeps_the_record()
    {
        var (stage, _) = Make(_ => "{}");

        var output = await stage.RunAsync("page.html.gz", Context, CancellationToken.None);

        Assert.Equal("none", output.Status);
        Assert.Null(output.EmbedJson);
        Assert.NotNull(output.StoreJson);
        Assert.NotNull(output.SnapshotGzip);
        Assert.Contains("overview: fallback", output.Note);
    }

    [Fact]
    public async Task A_page_that_cannot_be_read_gives_none_and_no_call()
    {
        var calls = new Calls();
        var stage = new RevenueInsightWeeklyStage(Options(),
            (_, _) => throw new InvalidOperationException("browser missing"),
            () => { calls.Generators++; throw new InvalidOperationException("not expected"); },
            NullLogger.Instance);

        var output = await stage.RunAsync("page.html.gz", Context, CancellationToken.None);

        Assert.Equal("none", output.Status);
        Assert.Contains("could not be read", output.Note);
        Assert.Null(output.StoreJson);
        Assert.Equal(0, calls.Generators);
    }

    [Fact]
    public async Task Script_errors_on_the_page_give_none_and_no_call()
    {
        var s = Snapshot();
        var (stage, calls) = Make(Good, snapshot: () => new RevenueAnalysisSnapshot
        {
            Json = s.Json, Pages = s.Pages, PageJson = s.PageJson, FilterContextJson = s.FilterContextJson,
            PageErrors = ["TypeError: x is undefined"],
        });

        var output = await stage.RunAsync("page.html.gz", Context, CancellationToken.None);

        Assert.Equal("none", output.Status);
        Assert.Contains("1 script error", output.Note);
        Assert.Equal(0, calls.Requests);
    }

    [Fact]
    public async Task A_missing_prompt_or_setting_gives_none()
    {
        var (stage, _) = Make(Good, generator: () => throw new FileNotFoundException("Prompts\\revenue-analysis-insights.md"));

        var output = await stage.RunAsync("page.html.gz", Context, CancellationToken.None);

        Assert.Equal("none", output.Status);
        Assert.Contains("FileNotFoundException", output.Note);
    }

    [Fact]
    public async Task Stopping_the_service_cancels_instead_of_storing_none()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var stopping = new RevenueInsightWeeklyStage(Options(),
            (_, ct) => Task.FromCanceled<RevenueAnalysisSnapshot>(ct),
            () => throw new InvalidOperationException("not expected"),
            NullLogger.Instance);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping.RunAsync("page.html.gz", Context, cts.Token));
    }

    [Fact]
    public void The_index_row_of_the_insights_files_holds_no_figures()
    {
        var output = new RevenueInsightWeeklyOutput("partial", "{}", "{}", [1], "trends: fallback (figures)", null);

        var json = JsonNode.Parse(RevenueAnalysisWeeklyService.InsightsFileInfo(output))!;

        Assert.Equal("partial", (string?)json["AiInsights"]);
        Assert.Equal("trends: fallback (figures)", (string?)json["AiInsightsNote"]);
        Assert.Equal(0, (int)json["OkPages"]!);
    }

    private sealed class Client : IFoundryChatClient
    {
        private readonly Func<FoundryChatRequest, string> _answer;

        public Client(Func<FoundryChatRequest, string> answer) => _answer = answer;

        public string Deployment => "gpt-5-mini-labmetrics";

        public Task<FoundryChatResult> CompleteAsync(FoundryChatRequest request, CancellationToken ct) =>
            Task.FromResult(new FoundryChatResult
            {
                Content = _answer(request), FinishReason = "stop", Model = "gpt-5-mini-2025-08-07",
                Usage = new FoundryUsage(1000, 500, 300, 200), Calls = 1, Duration = TimeSpan.FromMilliseconds(5),
            });
    }
}
