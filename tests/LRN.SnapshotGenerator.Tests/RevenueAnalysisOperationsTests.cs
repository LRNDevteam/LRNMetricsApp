using System.Text.Json.Nodes;
using LRN.Foundry.Shared;
using LRN.MasterFileProcessorWorker.Notifications;
using LRN.SnapshotGenerator.RevenueAnalysis;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static LRN.SnapshotGenerator.Tests.RevenueInsightFixtures;

namespace LRN.SnapshotGenerator.Tests;

/// <summary>Step 9: weekly token budget and Teams alerts.</summary>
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

    // ---- Teams alerts

    [Fact]
    public async Task Partial_or_missing_insights_are_posted_without_figures()
    {
        var teams = new FakeTeams();
        var alerts = new RevenueAnalysisAlerts(teams, enabled: true, NullLogger.Instance);

        await alerts.InsightsAsync("Cove", "12.04.2026 - 12.10.2026", "RUN-7", "ok", null, CancellationToken.None);
        await alerts.InsightsAsync("Cove", "12.04.2026 - 12.10.2026", "RUN-7", "partial", "trends: fallback (figures)", CancellationToken.None);
        await alerts.InsightsAsync("Cove", "12.04.2026 - 12.10.2026", "RUN-7", "none", "the AI calls failed", CancellationToken.None);

        Assert.Equal(2, teams.Sent.Count);   // ok is not posted
        Assert.Equal("Revenue Analysis Cove: AI Key Insights partial for week 12.04.2026 - 12.10.2026", teams.Sent[0].Title);
        Assert.Contains("trends: fallback (figures)", teams.Sent[0].Message);
        Assert.Contains("every page shows the standard insights", teams.Sent[1].Message);
        // Nothing points at a rebuild in LRN Metrics: a week is only built when its master data is loaded.
        Assert.All(teams.Sent, m => Assert.Contains("re-run the week's master file load", m.Message));
        Assert.All(teams.Sent, m => Assert.DoesNotContain("Rebuild", m.Message));
    }

    [Fact]
    public async Task Alerts_off_or_a_broken_webhook_never_stop_the_build()
    {
        var off = new FakeTeams();
        await new RevenueAnalysisAlerts(off, enabled: false, NullLogger.Instance)
            .InsightsAsync("Cove", "w", "r", "none", "x", CancellationToken.None);
        Assert.Empty(off.Sent);

        var broken = new FakeTeams { Throw = true };
        await new RevenueAnalysisAlerts(broken, enabled: true, NullLogger.Instance)
            .InsightsAsync("Cove", "w", "r", "none", "x", CancellationToken.None);
        await new RevenueAnalysisAlerts(null, enabled: true, NullLogger.Instance)
            .InsightsAsync("Cove", "w", "r", "none", "x", CancellationToken.None);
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
