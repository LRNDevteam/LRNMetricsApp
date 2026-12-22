using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using LRN.Foundry.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>Which week the insights are for (for the run log and the stored manifest).</summary>
public sealed record RevenueInsightRunContext(long? SnapshotRunId, string LabName, string? RunId, string WeekFolder);

/// <summary>How one page (or the account summary) came out.</summary>
/// <param name="Status">ok, fallback or skipped.</param>
/// <param name="Checks">Failure kinds of the last failed try (no values), for the manifest and logs.</param>
public sealed record RevenueInsightPageOutcome(string PageId, string Status, int Attempts, FoundryUsage Usage, long DurationMs, string? Checks);

public sealed class RevenueInsightResult
{
    /// <summary>
    /// The document written into the page's <c>ai-insights-blob</c> (spec 4.6): schema_version, dashboard,
    /// filter_context, the pages that passed, account_summary, manifest { model, generated_utc, prompt_version,
    /// pages { page_id: ok | fallback | skipped }, account_summary }.
    /// </summary>
    public required string EmbedJson { get; init; }

    /// <summary>
    /// The stored REVENUEINSIGHTS.json: the same document with the manifest extended by deployment, lab, run id,
    /// week, usage and each page's attempts, tokens and check results (kinds only).
    /// </summary>
    public required string StoreJson { get; init; }

    public required IReadOnlyList<RevenueInsightPageOutcome> Pages { get; init; }

    public required RevenueInsightPageOutcome Summary { get; init; }

    public required string Model { get; init; }

    public required string PromptVersion { get; init; }

    public required DateTime GeneratedUtc { get; init; }

    public required FoundryUsage Usage { get; init; }

    public int OkPages => Pages.Count(p => p.Status == "ok");
}

/// <summary>
/// Spec 4.4 / 4.5: the weekly AI Key Insights of one Revenue Analysis page.
/// <list type="number">
/// <item>One call per page in the snapshot (up to <see cref="RevenueAnalysisAiOptions.MaxParallelCalls"/> at once):
/// system = the prompt, user = { dashboard, filter_context, pages: [that page] }, output held to the page schema.</item>
/// <item>Each answer is checked (<see cref="RevenueInsightValidator"/>). A failed answer is asked again once with the
/// problems listed; failing again, or a failed call, makes the page "fallback" (it shows its own insights).</item>
/// <item>One account summary call over the pages that passed (prompt Section 9), checked against them.</item>
/// </list>
/// Every call is logged to <see cref="IRevenueInsightRunLog"/> with its tokens. Nothing the model wrote is logged.
/// </summary>
public sealed class RevenueInsightGenerator
{
    public const string SummaryId = "account_summary";
    private const int MaxAttempts = 2;

    private readonly IFoundryChatClient _client;
    private readonly RevenueInsightPrompt _prompt;
    private readonly RevenueAnalysisAiOptions _options;
    private readonly IRevenueInsightRunLog? _log;
    private readonly ILogger _logger;

    public RevenueInsightGenerator(IFoundryChatClient client, RevenueInsightPrompt prompt, RevenueAnalysisAiOptions options,
        IRevenueInsightRunLog? log = null, ILogger? logger = null)
    {
        _client = client;
        _prompt = prompt;
        _options = options;
        _log = log;
        _logger = logger ?? NullLogger.Instance;
    }

    public async Task<RevenueInsightResult> GenerateAsync(RevenueAnalysisSnapshot snapshot, RevenueInsightRunContext context, CancellationToken ct)
    {
        var generatedUtc = DateTime.UtcNow;
        string dashboard;
        JsonObject filterIn;
        using (var doc = JsonDocument.Parse(snapshot.Json))
            dashboard = doc.RootElement.TryGetProperty("dashboard", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
        filterIn = JsonNode.Parse(snapshot.FilterContextJson) as JsonObject ?? new JsonObject();
        var filterOut = new JsonObject
        {
            ["date_filter"] = (string?)filterIn["date_filter"] ?? "",
            ["dimension_filters"] = (string?)filterIn["dimension_filters"] ?? "None",
        };

        var tag = $"{context.LabName} {context.WeekFolder}";
        var results = new Dictionary<string, (RevenueInsightPageOutcome Outcome, JsonObject? Page, string? Model)>(StringComparer.Ordinal);
        var lockObj = new object();

        var todo = RevenueAnalysisSnapshotExtractor.PageIds.Where(snapshot.PageJson.ContainsKey).ToList();
        await Parallel.ForEachAsync(todo,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, _options.MaxParallelCalls), CancellationToken = ct },
            async (pageId, token) =>
            {
                var user = new JsonObject
                {
                    ["dashboard"] = dashboard,
                    ["filter_context"] = filterIn.DeepClone(),
                    ["pages"] = new JsonArray { JsonNode.Parse(snapshot.PageJson[pageId]) },
                }.ToJsonString();

                var r = await RunAsync(pageId, user, RevenueInsightSchemas.Page,
                    answer => RevenueInsightValidator.ValidatePage(answer, pageId, snapshot.PageJson[pageId], snapshot.FilterContextJson),
                    context, $"{tag} {pageId}", token);
                lock (lockObj)
                    results[pageId] = r;
            });

        foreach (var missing in RevenueAnalysisSnapshotExtractor.PageIds.Where(p => !results.ContainsKey(p)))
            results[missing] = (new RevenueInsightPageOutcome(missing, "skipped", 0, FoundryUsage.None, 0, "not in snapshot"), null, null);

        // Pages in dashboard order; the summary sees only those that passed.
        var okPages = RevenueAnalysisSnapshotExtractor.PageIds
            .Select(p => results[p])
            .Where(r => r.Outcome.Status == "ok" && r.Page is not null)
            .Select(r => r.Page!)
            .ToList();

        (RevenueInsightPageOutcome Outcome, JsonObject? Page, string? Model) summary;
        if (okPages.Count == 0)
        {
            summary = (new RevenueInsightPageOutcome(SummaryId, "skipped", 0, FoundryUsage.None, 0, "no page passed"), null, null);
            await LogAsync(new RevenueInsightRunRow(context.SnapshotRunId, context.LabName, context.WeekFolder, SummaryId, 0, "skipped",
                _client.Deployment, _prompt.Version, FoundryUsage.None, 0, "no page passed"), ct);
        }
        else
        {
            var input = new JsonObject
            {
                ["mode"] = "account_summary",
                ["dashboard"] = dashboard,
                ["filter_context"] = filterOut.DeepClone(),
                ["page_results"] = new JsonArray(okPages.Select(p => (JsonNode)p.DeepClone()).ToArray()),
                ["pages_missing"] = new JsonArray(RevenueAnalysisSnapshotExtractor.PageIds
                    .Where(p => results[p].Outcome.Status != "ok").Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
            }.ToJsonString();
            summary = await RunAsync(SummaryId, input, RevenueInsightSchemas.Summary,
                answer => RevenueInsightValidator.ValidateSummary(answer, okPages), context, $"{tag} {SummaryId}", ct);
        }

        var outcomes = RevenueAnalysisSnapshotExtractor.PageIds.Select(p => results[p].Outcome).ToList();
        var usage = outcomes.Aggregate(summary.Outcome.Usage, (u, o) => u.Add(o.Usage));
        var model = results.Values.Select(r => r.Model).Concat(new[] { summary.Model }).FirstOrDefault(m => !string.IsNullOrEmpty(m))
                    ?? _client.Deployment;

        var embed = Document(dashboard, filterOut, okPages, summary.Outcome.Status == "ok" ? summary.Page : null,
            Manifest(model, generatedUtc, outcomes, summary.Outcome));

        var full = Manifest(model, generatedUtc, outcomes, summary.Outcome);
        full["deployment"] = _client.Deployment;
        full["lab"] = context.LabName;
        full["run_id"] = context.RunId;
        full["week"] = context.WeekFolder;
        full["snapshot_run_id"] = context.SnapshotRunId;
        full["usage"] = UsageNode(usage);
        full["calls"] = new JsonObject(outcomes.Append(summary.Outcome).Select(o => KeyValuePair.Create(o.PageId, (JsonNode?)new JsonObject
        {
            ["status"] = o.Status,
            ["attempts"] = o.Attempts,
            ["duration_ms"] = o.DurationMs,
            ["checks"] = o.Checks,
            ["usage"] = UsageNode(o.Usage),
        })));
        var store = Document(dashboard, filterOut, okPages, summary.Outcome.Status == "ok" ? summary.Page : null, full);

        _logger.LogInformation("[RevenueInsights] {Tag}: {Ok}/{Total} pages ok, summary {Summary}; {Usage}.",
            tag, okPages.Count, outcomes.Count, summary.Outcome.Status, usage);

        return new RevenueInsightResult
        {
            EmbedJson = embed.ToJsonString(),
            StoreJson = store.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
            Pages = outcomes,
            Summary = summary.Outcome,
            Model = model,
            PromptVersion = _prompt.Version,
            GeneratedUtc = generatedUtc,
            Usage = usage,
        };
    }

    /// <summary>One page (or the summary): up to two tries, each checked; logs every call.</summary>
    private async Task<(RevenueInsightPageOutcome Outcome, JsonObject? Page, string? Model)> RunAsync(
        string id, string userMessage, FoundryJsonSchema schema, Func<string, RevenueInsightCheck> validate,
        RevenueInsightRunContext context, string tag, CancellationToken ct)
    {
        var usage = FoundryUsage.None;
        var watch = Stopwatch.StartNew();
        string? model = null;
        string? lastChecks = null;
        var user = userMessage;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var callWatch = Stopwatch.StartNew();
            FoundryChatResult result;
            try
            {
                result = await _client.CompleteAsync(new FoundryChatRequest
                {
                    SystemPrompt = _prompt.Text,
                    UserPrompt = user,
                    Schema = schema,
                    Tag = tag + (attempt > 1 ? " retry" : ""),
                }, ct);
            }
            catch (FoundryException ex)
            {
                usage = usage.Add(ex.Usage);
                // Failure kind and status only: FoundryException messages carry no prompt or model text.
                var error = ex.StatusCode is { } sc ? $"{ex.Failure} {sc}" : ex.Failure.ToString();
                _logger.LogWarning("[RevenueInsights] {Tag}: call failed ({Error}); the page keeps its own insights. {Message}", tag, error, ex.Message);
                await LogAsync(new RevenueInsightRunRow(context.SnapshotRunId, context.LabName, context.WeekFolder, id, attempt, "error",
                    _client.Deployment, _prompt.Version, ex.Usage, callWatch.ElapsedMilliseconds, error), ct);
                return (new RevenueInsightPageOutcome(id, "fallback", attempt, usage, watch.ElapsedMilliseconds, error), null, model);
            }

            usage = usage.Add(result.Usage);
            model ??= result.Model;
            var check = validate(result.Content);
            if (check.Ok)
            {
                await LogAsync(new RevenueInsightRunRow(context.SnapshotRunId, context.LabName, context.WeekFolder, id, attempt, "ok",
                    result.Model, _prompt.Version, result.Usage, callWatch.ElapsedMilliseconds, null), ct);
                return (new RevenueInsightPageOutcome(id, "ok", attempt, usage, watch.ElapsedMilliseconds, null), check.Result, model);
            }

            lastChecks = check.CodeText;
            var last = attempt == MaxAttempts;
            _logger.LogWarning("[RevenueInsights] {Tag}: answer failed the checks ({Checks}){Next}.",
                tag, lastChecks, last ? "; the page keeps its own insights" : "; asking again");
            await LogAsync(new RevenueInsightRunRow(context.SnapshotRunId, context.LabName, context.WeekFolder, id, attempt,
                last ? "fallback" : "retry", result.Model, _prompt.Version, result.Usage, callWatch.ElapsedMilliseconds, lastChecks), ct);
            if (!last)
                user = userMessage + RevenueInsightValidator.RetryNote(check.Problems);
        }

        return (new RevenueInsightPageOutcome(id, "fallback", MaxAttempts, usage, watch.ElapsedMilliseconds, lastChecks), null, model);
    }

    private async Task LogAsync(RevenueInsightRunRow row, CancellationToken ct)
    {
        if (_log is null)
            return;
        try
        {
            await _log.WriteAsync(row, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The usage log must never cost the week its insights.
            _logger.LogWarning(ex, "[RevenueInsights] Could not write dbo.RevenueInsightRun for {Page} attempt {Attempt}.", row.PageId, row.Attempt);
        }
    }

    private JsonObject Manifest(string model, DateTime generatedUtc, IEnumerable<RevenueInsightPageOutcome> pages, RevenueInsightPageOutcome summary) => new()
    {
        ["model"] = model,
        ["generated_utc"] = generatedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        ["prompt_version"] = _prompt.Version,
        ["pages"] = new JsonObject(pages.Select(p => KeyValuePair.Create(p.PageId, (JsonNode?)JsonValue.Create(p.Status)))),
        ["account_summary"] = summary.Status,
    };

    private static JsonObject Document(string dashboard, JsonObject filter, IEnumerable<JsonObject> pages, JsonObject? summary, JsonObject manifest) => new()
    {
        ["schema_version"] = "1.0",
        ["dashboard"] = dashboard,
        ["filter_context"] = filter.DeepClone(),
        ["pages"] = new JsonArray(pages.Select(p => (JsonNode)p.DeepClone()).ToArray()),
        ["account_summary"] = summary?.DeepClone(),
        ["manifest"] = manifest,
    };

    private static JsonObject UsageNode(FoundryUsage u) => new()
    {
        ["prompt_tokens"] = u.PromptTokens,
        ["cached_prompt_tokens"] = u.CachedPromptTokens,
        ["completion_tokens"] = u.CompletionTokens,
        ["reasoning_tokens"] = u.ReasoningTokens,
        ["total_tokens"] = u.TotalTokens,
    };
}
