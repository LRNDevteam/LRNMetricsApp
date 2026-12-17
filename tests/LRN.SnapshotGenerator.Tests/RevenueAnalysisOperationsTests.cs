using System.Text.Json.Nodes;
using LRN.Foundry.Shared;
using LRN.MasterFileProcessorWorker.Notifications;
using LRN.SnapshotGenerator.RevenueAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static LRN.SnapshotGenerator.Tests.RevenueInsightFixtures;

namespace LRN.SnapshotGenerator.Tests;

/// <summary>Step 9: weekly token budget, a rebuild that keeps the stored insights, Teams alerts.</summary>
public class RevenueAnalysisOperationsTests
{
    private static readonly RevenueInsightPrompt Prompt = new("SYSTEM PROMPT", "sha256:0123456789abcdef", "test");
    private static readonly RevenueInsightRunContext Context = new(42, "Cove", "RUN-7", "12.04.2026 - 12.10.2026");

    private static RevenueAnalysisWeeklyOptions Options(long budget = 0) =>
        new() { AiInsights = new RevenueAnalysisAiOptions { Enabled = true, TimeoutMinutes = 5, WeeklyTokenBudget = budget } };

    private sealed class Counters { public int Extracts, Requests; public DateTime? AskedSince; }

    private static (RevenueInsightWeeklyStage Stage, Counters Calls) Stage(
        RevenueAnalysisWeeklyOptions options, Func<RevenueAnalysisSnapshot>? snapshot = null,
        Func<DateTime, Task<long>>? tokensSince = null)
    {
        var calls = new Counters();
        var stage = new RevenueInsightWeeklyStage(options,
            (_, _) => { calls.Extracts++; return Task.FromResult((snapshot ?? (() => Snapshot()))()); },
            () => new RevenueInsightGenerator(new Client(r => { Interlocked.Increment(ref calls.Requests); return Good(r); }), Prompt, options.AiInsights),
            NullLogger.Instance,
            tokensSince is null ? null : (since, _) => { calls.AskedSince = since; return tokensSince(since); });
        return (stage, calls);
    }

    private static string Good(FoundryChatRequest r)
    {
        var input = JsonNode.Parse(r.UserPrompt)!;
        if (r.Schema?.Name == "revenue_insights_summary")
            return SummaryAnswer(input["page_results"]!.AsArray().Select(p => (string)p!["page_id"]!).Take(2).ToArray());
        return PageAnswer(PageEntry((string)input["pages"]![0]!["page_id"]!));
    }

    /// <summary>The fixture snapshot with one page's figures changed (as after a fix in the dashboard's logic).</summary>
    private static RevenueAnalysisSnapshot Changed(string pageId)
    {
        var ids = RevenueAnalysisSnapshotExtractor.PageIds;
        var root = new JsonObject
        {
            ["dashboard"] = "Cove Revenue Analysis · LRN",
            ["filter_context"] = JsonNode.Parse(FilterContext),
            ["pages"] = new JsonArray(ids.Select(id => JsonNode.Parse(id == pageId ? PageSnapshot(id).Replace("$7,799,208", "$6,100,000") : PageSnapshot(id))).ToArray()),
        };
        return RevenueAnalysisSnapshotExtractor.Read(root.ToJsonString(), ids, []);
    }

    // ---- weekly token budget

    [Theory]
    [InlineData("2026-12-16T15:30:00Z", "2026-12-14")]   // Wednesday -> Monday
    [InlineData("2026-12-14T00:00:00Z", "2026-12-14")]   // Monday itself
    [InlineData("2026-12-20T23:59:00Z", "2026-12-14")]   // Sunday -> the Monday before
    public void The_budget_week_starts_on_Monday_UTC(string now, string monday) =>
        Assert.Equal(DateTime.Parse(monday), RevenueInsightWeeklyStage.BudgetWeekStart(DateTime.Parse(now).ToUniversalTime()));

    [Fact]
    public async Task A_used_up_budget_makes_no_call_and_reads_no_page()
    {
        var (stage, calls) = Stage(Options(budget: 100_000), tokensSince: _ => Task.FromResult(100_000L));

        var output = await stage.RunAsync("page.html.gz", Context, CancellationToken.None);

        Assert.Equal("none", output.Status);
        Assert.StartsWith(RevenueInsightWeeklyStage.BudgetNotePrefix + " is used up (100,000 of 100,000", output.Note);
        Assert.Equal(0, calls.Extracts);
        Assert.Equal(0, calls.Requests);
        Assert.Equal(DayOfWeek.Monday, calls.AskedSince!.Value.DayOfWeek);
    }

    [Fact]
    public async Task Under_budget_the_week_goes_ahead()
    {
        var (stage, calls) = Stage(Options(budget: 100_000), tokensSince: _ => Task.FromResult(99_999L));

        var output = await stage.RunAsync("page.html.gz", Context, CancellationToken.None);

        Assert.Equal("ok", output.Status);
        Assert.Equal(10, calls.Requests);
    }

    [Fact]
    public async Task A_budget_that_cannot_be_read_is_not_spent()
    {
        var (stage, calls) = Stage(Options(budget: 100_000), tokensSince: _ => throw new InvalidOperationException("Invalid object name 'dbo.RevenueInsightRun'"));

        var output = await stage.RunAsync("page.html.gz", Context, CancellationToken.None);

        Assert.Equal("none", output.Status);
        Assert.Contains("could not be checked", output.Note);
        Assert.Equal(0, calls.Requests);
    }

    [Fact]
    public async Task No_budget_means_the_log_is_not_read()
    {
        var (stage, calls) = Stage(Options(budget: 0), tokensSince: _ => throw new InvalidOperationException("not expected"));

        var output = await stage.RunAsync("page.html.gz", Context, CancellationToken.None);

        Assert.Equal("ok", output.Status);
        Assert.Null(calls.AskedSince);
    }

    // ---- rebuild keeping the stored insights

    private static async Task<string> StoredInsights()
    {
        var (stage, _) = Stage(Options());
        return (await stage.RunAsync("page.html.gz", Context, CancellationToken.None)).StoreJson!;
    }

    [Fact]
    public async Task Keeping_the_stored_insights_makes_no_call_and_keeps_every_page_that_still_matches()
    {
        var stored = await StoredInsights();
        var (stage, calls) = Stage(Options());

        var output = await stage.ReuseAsync("page.html.gz", stored, Context, CancellationToken.None);

        Assert.Equal("ok", output.Status);
        Assert.Equal(0, calls.Requests);
        Assert.Null(output.StoreJson);       // the stored files stay the record of the calls
        Assert.Null(output.SnapshotGzip);
        var embed = JsonNode.Parse(output.EmbedJson!)!;
        Assert.Equal(9, embed["pages"]!.AsArray().Count);
        Assert.NotNull(embed["account_summary"]);
        var manifest = embed["manifest"]!;
        Assert.Equal((string?)JsonNode.Parse(stored)!["manifest"]!["generated_utc"], (string?)manifest["generated_utc"]);
        Assert.Null(manifest["run_id"]);     // the page carries no run details
        Assert.StartsWith("kept the AI insights generated ", output.Note);
    }

    [Fact]
    public async Task A_page_whose_figures_changed_shows_its_own_insights_after_the_rebuild()
    {
        var stored = await StoredInsights();
        var (stage, _) = Stage(Options(), snapshot: () => Changed("payer"));

        var output = await stage.ReuseAsync("page.html.gz", stored, Context, CancellationToken.None);

        Assert.Equal("partial", output.Status);
        var embed = JsonNode.Parse(output.EmbedJson!)!;
        Assert.DoesNotContain(embed["pages"]!.AsArray(), p => (string?)p!["page_id"] == "payer");
        Assert.Equal("fallback", (string?)embed["manifest"]!["pages"]!["payer"]);
        Assert.Contains("payer: no longer matches the rebuilt page (figures", output.Note);
        // The summary names only overview and trends, whose figures still match: it stays.
        Assert.Equal("ok", (string?)embed["manifest"]!["account_summary"]);
    }

    [Fact]
    public async Task A_summary_naming_a_page_that_no_longer_matches_goes_too()
    {
        var stored = JsonNode.Parse(await StoredInsights())!.AsObject();
        stored["account_summary"]!["top_blockers"]![0]!["pages"] = new JsonArray("payer");
        var (stage, _) = Stage(Options(), snapshot: () => Changed("payer"));

        var output = await stage.ReuseAsync("page.html.gz", stored.ToJsonString(), Context, CancellationToken.None);

        var embed = JsonNode.Parse(output.EmbedJson!)!;
        Assert.Equal("fallback", (string?)embed["manifest"]!["account_summary"]);
        Assert.Null(embed["account_summary"]);
        Assert.Contains("account_summary: fallback", output.Note);
    }

    [Fact]
    public async Task Pages_that_had_no_AI_insights_stay_without()
    {
        var stored = JsonNode.Parse(await StoredInsights())!.AsObject();
        stored["pages"] = new JsonArray(stored["pages"]!.AsArray().Where(p => (string?)p!["page_id"] != "trends").Select(p => p!.DeepClone()).ToArray());
        stored["manifest"]!["pages"]!["trends"] = "fallback";
        var (stage, _) = Stage(Options());

        var output = await stage.ReuseAsync("page.html.gz", stored.ToJsonString(), Context, CancellationToken.None);

        Assert.Equal("partial", output.Status);
        Assert.Equal("fallback", (string?)JsonNode.Parse(output.EmbedJson!)!["manifest"]!["pages"]!["trends"]);
        Assert.Contains("trends: fallback", output.Note);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{not json")]
    [InlineData("{\"pages\":[]}")]
    public async Task No_stored_insights_gives_none_without_reading_the_page(string? stored)
    {
        var (stage, calls) = Stage(Options());

        var output = await stage.ReuseAsync("page.html.gz", stored, Context, CancellationToken.None);

        Assert.Equal("none", output.Status);
        Assert.Contains("rebuild with new AI insights", output.Note);
        Assert.Equal(0, calls.Extracts);
    }

    // ---- Teams alerts

    [Fact]
    public async Task Partial_or_missing_insights_and_failed_rebuilds_are_posted_without_figures()
    {
        var teams = new FakeTeams();
        var alerts = new RevenueAnalysisAlerts(teams, enabled: true, NullLogger.Instance);

        await alerts.InsightsAsync("Cove", "12.04.2026 - 12.10.2026", "RUN-7", "ok", null, rebuild: false, CancellationToken.None);
        await alerts.InsightsAsync("Cove", "12.04.2026 - 12.10.2026", "RUN-7", "partial", "trends: fallback (figures)", rebuild: false, CancellationToken.None);
        await alerts.RebuildAsync("Cove", "12.04.2026 - 12.10.2026", 42, "Failed", "failed 3 time(s): storage unavailable", CancellationToken.None);

        Assert.Equal(2, teams.Sent.Count);   // ok is not posted
        Assert.Equal("Revenue Analysis Cove: AI Key Insights partial for week 12.04.2026 - 12.10.2026", teams.Sent[0].Title);
        Assert.Contains("trends: fallback (figures)", teams.Sent[0].Message);
        Assert.Contains("rebuild failed", teams.Sent[1].Title);
        Assert.Contains("previous dashboard is still in place", teams.Sent[1].Message);
    }

    [Fact]
    public async Task Alerts_off_or_a_broken_webhook_never_stop_the_build()
    {
        var off = new FakeTeams();
        await new RevenueAnalysisAlerts(off, enabled: false, NullLogger.Instance)
            .InsightsAsync("Cove", "w", "r", "none", "x", rebuild: false, CancellationToken.None);
        Assert.Empty(off.Sent);

        var broken = new FakeTeams { Throw = true };
        await new RevenueAnalysisAlerts(broken, enabled: true, NullLogger.Instance)
            .InsightsAsync("Cove", "w", "r", "none", "x", rebuild: false, CancellationToken.None);
        await new RevenueAnalysisAlerts(null, enabled: true, NullLogger.Instance)
            .RebuildAsync("Cove", null, 1, "Skipped", "x", CancellationToken.None);
    }

    private sealed class FakeTeams : ITeamsNotifier
    {
        public List<TeamsNotification> Sent { get; } = [];
        public bool Throw { get; init; }

        public Task SendAsync(TeamsNotification msg, CancellationToken ct = default)
        {
            if (Throw) throw new HttpRequestException("Teams webhook call failed. Status=400");
            Sent.Add(msg);
            return Task.CompletedTask;
        }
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
