using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LRN.Foundry.Shared;
using LRN.SnapshotGenerator.RevenueAnalysis;
using Xunit;
using static LRN.SnapshotGenerator.Tests.RevenueInsightFixtures;

namespace LRN.SnapshotGenerator.Tests;

public class RevenueInsightGeneratorTests
{
    private static readonly RevenueInsightPrompt Prompt = new("SYSTEM PROMPT", "sha256:0123456789abcdef", "test");
    private static readonly RevenueInsightRunContext Context = new(42, "Cove", "RUN-7", "12.04.2026 - 12.10.2026");

    private static (RevenueInsightGenerator Generator, FakeClient Client, FakeLog Log) Make(Func<FoundryChatRequest, int, string> answer, int parallel = 3)
    {
        var client = new FakeClient(answer);
        var log = new FakeLog();
        return (new RevenueInsightGenerator(client, Prompt, new RevenueAnalysisAiOptions { MaxParallelCalls = parallel }, log), client, log);
    }

    /// <summary>The input JSON of a call (a retry has the problem list after it).</summary>
    private static JsonNode Input(FoundryChatRequest r)
    {
        var at = r.UserPrompt.IndexOf("\n\nYour previous answer", StringComparison.Ordinal);
        return JsonNode.Parse(at < 0 ? r.UserPrompt : r.UserPrompt[..at])!;
    }

    private static string PageIdOf(FoundryChatRequest r) => (string)Input(r)["pages"]![0]!["page_id"]!;

    private static bool IsSummary(FoundryChatRequest r) => r.Schema?.Name == "revenue_insights_summary";

    /// <summary>Valid page answers; a summary naming the pages it was given.</summary>
    private static string Good(FoundryChatRequest r, int call)
    {
        if (!IsSummary(r))
            return PageAnswer(PageEntry(PageIdOf(r)));
        var given = Input(r)["page_results"]!.AsArray().Select(p => (string)p!["page_id"]!).ToArray();
        return SummaryAnswer(given.Take(2).ToArray());
    }

    [Fact]
    public async Task All_pages_and_the_summary_pass()
    {
        var (generator, client, log) = Make(Good);

        var result = await generator.GenerateAsync(Snapshot(), Context, CancellationToken.None);

        Assert.Equal(9, result.OkPages);
        Assert.Equal("ok", result.Summary.Status);
        Assert.Equal(10, client.Requests.Count);
        Assert.All(client.Requests, r => Assert.Equal("SYSTEM PROMPT", r.SystemPrompt));
        Assert.Equal(9, client.Requests.Count(r => r.Schema?.Name == "revenue_insights_page"));

        // Page calls carry one page with the filter context; the summary gets the page results, not the snapshot.
        var payerCall = client.Requests.Single(r => !IsSummary(r) && PageIdOf(r) == "payer");
        var user = JsonNode.Parse(payerCall.UserPrompt)!;
        Assert.Equal("Cove Revenue Analysis · LRN", (string?)user["dashboard"]);
        Assert.Equal("DOS: Jan 2025 – Nov 2026", (string?)user["filter_context"]!["date_filter"]);
        Assert.Single(user["pages"]!.AsArray());
        var summaryCall = JsonNode.Parse(client.Requests.Single(IsSummary).UserPrompt)!;
        Assert.Equal("account_summary", (string?)summaryCall["mode"]);
        Assert.Equal(9, summaryCall["page_results"]!.AsArray().Count);
        Assert.Empty(summaryCall["pages_missing"]!.AsArray());
        Assert.DoesNotContain("blocks", summaryCall.ToJsonString());

        // The embedded document: what the template reads.
        var embed = JsonNode.Parse(result.EmbedJson)!;
        Assert.Equal("1.0", (string?)embed["schema_version"]);
        Assert.Equal(RevenueAnalysisSnapshotExtractor.PageIds, embed["pages"]!.AsArray().Select(p => (string)p!["page_id"]!));
        Assert.NotNull(embed["account_summary"]!["top_blockers"]);
        Assert.Equal(new JsonObject { ["date_filter"] = "DOS: Jan 2025 – Nov 2026", ["dimension_filters"] = "None" }.ToJsonString(), embed["filter_context"]!.ToJsonString());
        var manifest = embed["manifest"]!;
        Assert.Equal("gpt-5-mini-2025-08-07", (string?)manifest["model"]);
        Assert.Equal("sha256:0123456789abcdef", (string?)manifest["prompt_version"]);
        Assert.All(RevenueAnalysisSnapshotExtractor.PageIds, p => Assert.Equal("ok", (string?)manifest["pages"]![p]));
        Assert.True(DateTime.TryParse((string?)manifest["generated_utc"], out _));
        Assert.Null(manifest["usage"]);   // the page users download carries no run details

        // The stored document adds the run and the tokens.
        var stored = JsonNode.Parse(result.StoreJson)!["manifest"]!;
        Assert.Equal("Cove", (string?)stored["lab"]);
        Assert.Equal("RUN-7", (string?)stored["run_id"]);
        Assert.Equal(42, (long)stored["snapshot_run_id"]!);
        Assert.Equal("gpt-5-mini-labmetrics", (string?)stored["deployment"]);
        Assert.Equal(10 * 1500, (int)stored["usage"]!["total_tokens"]!);
        Assert.Equal(1, (int)stored["calls"]!["payer"]!["attempts"]!);

        Assert.Equal(10 * 1500, result.Usage.TotalTokens);
        Assert.Equal(10, log.Rows.Count);
        Assert.All(log.Rows, r => Assert.Equal("ok", r.Status));
        Assert.All(log.Rows, r => Assert.Equal(42, r.SnapshotRunId));
        Assert.Contains(log.Rows, r => r.PageId == "account_summary");
    }

    [Fact]
    public async Task A_failed_answer_is_asked_again_with_the_problems_and_then_passes()
    {
        var (generator, client, log) = Make((r, _) =>
        {
            if (IsSummary(r) || PageIdOf(r) != "cpt") return Good(r, 0);
            var e = PageEntry("cpt");
            if (!r.UserPrompt.Contains("failed these checks"))
                e["headline"] = "CPT payments doubled to $5,000.";
            return PageAnswer(e);
        });

        var result = await generator.GenerateAsync(Snapshot(), Context, CancellationToken.None);

        Assert.Equal(9, result.OkPages);
        var cpt = result.Pages.Single(p => p.PageId == "cpt");
        Assert.Equal(2, cpt.Attempts);
        Assert.Equal(3000, cpt.Usage.TotalTokens);
        var retry = client.Requests.Last(r => !IsSummary(r) && PageIdOf(r) == "cpt");
        Assert.Contains("\"$5,000\"", retry.UserPrompt);
        Assert.Contains("doubled", retry.UserPrompt);
        Assert.Equal(new[] { "retry", "ok" }, log.Rows.Where(r => r.PageId == "cpt").OrderBy(r => r.Attempt).Select(r => r.Status));
        var retryRow = log.Rows.Single(r => r.PageId == "cpt" && r.Attempt == 1);
        Assert.Equal("figures, wording", retryRow.ErrorText);   // kinds only, no figures
    }

    [Fact]
    public async Task Failing_twice_falls_back_and_the_page_is_left_out()
    {
        var (generator, _, log) = Make((r, _) =>
        {
            if (IsSummary(r) || PageIdOf(r) != "trends") return Good(r, 0);
            var e = PageEntry("trends");
            e["headline"] = "Payments reached $9,999,999.";
            return PageAnswer(e);
        });

        var result = await generator.GenerateAsync(Snapshot(), Context, CancellationToken.None);

        Assert.Equal(8, result.OkPages);
        var trends = result.Pages.Single(p => p.PageId == "trends");
        Assert.Equal("fallback", trends.Status);
        Assert.Equal("figures", trends.Checks);
        var embed = JsonNode.Parse(result.EmbedJson)!;
        Assert.DoesNotContain(embed["pages"]!.AsArray(), p => (string?)p!["page_id"] == "trends");
        Assert.Equal("fallback", (string?)embed["manifest"]!["pages"]!["trends"]);
        Assert.DoesNotContain("9,999,999", result.EmbedJson);
        Assert.DoesNotContain("9,999,999", result.StoreJson);
        Assert.Equal(new[] { "retry", "fallback" }, log.Rows.Where(r => r.PageId == "trends").OrderBy(r => r.Attempt).Select(r => r.Status));
    }

    [Fact]
    public async Task The_summary_hears_which_pages_are_missing()
    {
        var (generator, client, _) = Make((r, _) =>
            !IsSummary(r) && PageIdOf(r) == "denial" ? "not json" : Good(r, 0));

        await generator.GenerateAsync(Snapshot(), Context, CancellationToken.None);

        var summary = JsonNode.Parse(client.Requests.Single(IsSummary).UserPrompt)!;
        Assert.Equal(new[] { "denial" }, summary["pages_missing"]!.AsArray().Select(p => (string)p!));
        Assert.Equal(8, summary["page_results"]!.AsArray().Count);
    }

    [Fact]
    public async Task A_failed_call_falls_back_without_a_retry()
    {
        var (generator, client, log) = Make((r, _) =>
        {
            if (!IsSummary(r) && PageIdOf(r) == "service")
                throw new FoundryException(FoundryFailure.Http, "Foundry HTTP 429: rate limit", 429, new FoundryUsage(0, 0, 0, 0));
            return Good(r, 0);
        });

        var result = await generator.GenerateAsync(Snapshot(), Context, CancellationToken.None);

        Assert.Equal("fallback", result.Pages.Single(p => p.PageId == "service").Status);
        Assert.Single(client.Requests, r => !IsSummary(r) && PageIdOf(r) == "service");
        var row = Assert.Single(log.Rows, r => r.PageId == "service");
        Assert.Equal("error", row.Status);
        Assert.Equal("Http 429", row.ErrorText);
    }

    [Fact]
    public async Task No_summary_call_when_no_page_passes()
    {
        var (generator, client, log) = Make((r, _) => "{}");

        var result = await generator.GenerateAsync(Snapshot(), Context, CancellationToken.None);

        Assert.Equal(0, result.OkPages);
        Assert.Equal("skipped", result.Summary.Status);
        Assert.DoesNotContain(client.Requests, IsSummary);
        Assert.Equal(18, client.Requests.Count);   // 9 pages x 2 tries
        Assert.Contains(log.Rows, r => r.PageId == "account_summary" && r.Status == "skipped");
        var embed = JsonNode.Parse(result.EmbedJson)!;
        Assert.Empty(embed["pages"]!.AsArray());
        Assert.Null(embed["account_summary"]);
    }

    [Fact]
    public async Task A_failed_summary_leaves_the_pages_published()
    {
        var (generator, _, _) = Make((r, _) => IsSummary(r) ? SummaryAnswer("payer").Replace("$7,799,208", "$1,111,111") : Good(r, 0));

        var result = await generator.GenerateAsync(Snapshot(), Context, CancellationToken.None);

        Assert.Equal(9, result.OkPages);
        Assert.Equal("fallback", result.Summary.Status);
        var embed = JsonNode.Parse(result.EmbedJson)!;
        Assert.Null(embed["account_summary"]);
        Assert.Equal("fallback", (string?)embed["manifest"]!["account_summary"]);
    }

    [Fact]
    public async Task Pages_missing_from_the_snapshot_are_skipped()
    {
        var (generator, client, _) = Make(Good);

        var result = await generator.GenerateAsync(Snapshot(["overview", "payer"]), Context, CancellationToken.None);

        Assert.Equal(3, client.Requests.Count);
        Assert.Equal("skipped", result.Pages.Single(p => p.PageId == "cpt").Status);
        Assert.Equal("skipped", (string?)JsonNode.Parse(result.EmbedJson)!["manifest"]!["pages"]!["cpt"]);
    }

    [Fact]
    public async Task Page_calls_run_at_most_MaxParallelCalls_at_once()
    {
        var (generator, client, _) = Make(Good, parallel: 2);
        client.Delay = TimeSpan.FromMilliseconds(30);

        await generator.GenerateAsync(Snapshot(), Context, CancellationToken.None);

        Assert.Equal(2, client.MaxInFlight);
    }

    [Fact]
    public async Task A_broken_usage_log_does_not_stop_the_week()
    {
        var client = new FakeClient(Good);
        var generator = new RevenueInsightGenerator(client, Prompt, new RevenueAnalysisAiOptions(), new ThrowingLog());

        var result = await generator.GenerateAsync(Snapshot(), Context, CancellationToken.None);

        Assert.Equal(9, result.OkPages);
    }

    private sealed class FakeClient : IFoundryChatClient
    {
        private readonly Func<FoundryChatRequest, int, string> _answer;
        private int _calls, _inFlight, _maxInFlight;

        public FakeClient(Func<FoundryChatRequest, int, string> answer) => _answer = answer;

        public ConcurrentQueue<FoundryChatRequest> Queue { get; } = new();

        public List<FoundryChatRequest> Requests => Queue.ToList();

        public TimeSpan Delay { get; set; }

        public int MaxInFlight => _maxInFlight;

        public string Deployment => "gpt-5-mini-labmetrics";

        public async Task<FoundryChatResult> CompleteAsync(FoundryChatRequest request, CancellationToken ct)
        {
            Queue.Enqueue(request);
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while ((seen = _maxInFlight) < now && Interlocked.CompareExchange(ref _maxInFlight, now, seen) != seen) { }
            try
            {
                if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
                var content = _answer(request, Interlocked.Increment(ref _calls));
                return new FoundryChatResult
                {
                    Content = content, FinishReason = "stop", Model = "gpt-5-mini-2025-08-07",
                    Usage = new FoundryUsage(1000, 500, 300, 200), Calls = 1, Duration = TimeSpan.FromMilliseconds(5),
                };
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    private sealed class FakeLog : IRevenueInsightRunLog
    {
        private readonly ConcurrentQueue<RevenueInsightRunRow> _rows = new();

        public List<RevenueInsightRunRow> Rows => _rows.ToList();

        public Task WriteAsync(RevenueInsightRunRow row, CancellationToken ct) { _rows.Enqueue(row); return Task.CompletedTask; }

        public Task<long> TokensSinceAsync(DateTime sinceUtc, CancellationToken ct) => Task.FromResult(0L);
    }

    private sealed class ThrowingLog : IRevenueInsightRunLog
    {
        public Task WriteAsync(RevenueInsightRunRow row, CancellationToken ct) => throw new InvalidOperationException("database down");

        public Task<long> TokensSinceAsync(DateTime sinceUtc, CancellationToken ct) => Task.FromResult(0L);
    }
}
