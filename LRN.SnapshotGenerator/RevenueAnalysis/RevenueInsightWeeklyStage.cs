using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using LRN.Foundry.Shared;
using Microsoft.Extensions.Options;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>What the AI stage gives the weekly build.</summary>
/// <param name="Status">
/// <c>ok</c> (every page and the account summary passed), <c>partial</c> (at least one page passed) or <c>none</c>
/// (nothing to embed: the page keeps its rule-based insights). Goes to RevenueAnalysisWeeklyInfo.AiInsights.
/// </param>
/// <param name="EmbedJson">The document to embed in the page; null when no page passed.</param>
/// <param name="StoreJson">REVENUEINSIGHTS.json; null when no call was made (stage off, page unreadable, failure).</param>
/// <param name="SnapshotGzip">The page figures the calls were given (REVENUESNAPSHOT.json.gz); null as StoreJson.</param>
/// <param name="Note">Why not ok, in kinds only (no figures or model text); null when ok.</param>
public sealed record RevenueInsightWeeklyOutput(
    string Status, string? EmbedJson, string? StoreJson, byte[]? SnapshotGzip, string? Note, RevenueInsightResult? Result)
{
    public static RevenueInsightWeeklyOutput None(string note) => new("none", null, null, null, note, null);
}

/// <summary>
/// Step 8 of the spec: the AI part of a lab's weekly Revenue Analysis build. Given the page built without AI insights,
/// it reads the nine pages' figures in the headless browser (<see cref="RevenueAnalysisSnapshotExtractor"/>), makes
/// the week's calls (<see cref="RevenueInsightGenerator"/>) and returns what to embed and store.
/// <para>
/// It never fails the week: a page it cannot read, a missing prompt or key, a timeout or any other error gives
/// <see cref="RevenueInsightWeeklyOutput.None"/>, and the page is stored with its own insights. Only the service
/// stopping cancels it.
/// </para>
/// </summary>
public sealed class RevenueInsightWeeklyStage
{
    private readonly RevenueAnalysisWeeklyOptions _options;
    private readonly Func<string, CancellationToken, Task<RevenueAnalysisSnapshot>> _extract;
    private readonly Lazy<RevenueInsightGenerator> _generator;
    private readonly Func<DateTime, CancellationToken, Task<long>>? _tokensSince;
    private readonly ILogger _logger;

    public RevenueInsightWeeklyStage(
        IConfiguration configuration,
        IOptions<RevenueAnalysisWeeklyOptions> options,
        IRevenueInsightRunLog runLog,
        ILoggerFactory loggers)
        : this(
            options.Value,
            (page, ct) => new RevenueAnalysisSnapshotExtractor(options.Value, loggers.CreateLogger<RevenueAnalysisSnapshotExtractor>()).ExtractAsync(page, null, ct),
            () =>
            {
                // Built on first use, so a service with the AI switched off never needs the prompt file or the key.
                var foundry = configuration.GetSection(FoundryClientOptions.Section).Get<FoundryClientOptions>() ?? new FoundryClientOptions();
                var client = new FoundryChatClient(foundry, FoundryChatClient.KeyFrom(k => configuration[k], foundry),
                    logger: loggers.CreateLogger<FoundryChatClient>());
                return new RevenueInsightGenerator(client, RevenueInsightPrompt.Load(), options.Value.AiInsights, runLog,
                    loggers.CreateLogger<RevenueInsightGenerator>());
            },
            loggers.CreateLogger<RevenueInsightWeeklyStage>(),
            runLog.TokensSinceAsync)
    {
    }

    internal RevenueInsightWeeklyStage(
        RevenueAnalysisWeeklyOptions options,
        Func<string, CancellationToken, Task<RevenueAnalysisSnapshot>> extract,
        Func<RevenueInsightGenerator> generator,
        ILogger logger,
        Func<DateTime, CancellationToken, Task<long>>? tokensSince = null)
    {
        _options = options;
        _extract = extract;
        _generator = new Lazy<RevenueInsightGenerator>(generator, LazyThreadSafetyMode.ExecutionAndPublication);
        _tokensSince = tokensSince;
        _logger = logger;
    }

    /// <summary>How every budget note starts (the service sends the budget alert once per budget week).</summary>
    public const string BudgetNotePrefix = "the weekly token budget";

    /// <summary>Start of the token budget week that holds <paramref name="utcNow"/>: Monday 00:00 UTC.</summary>
    internal static DateTime BudgetWeekStart(DateTime utcNow)
    {
        var day = utcNow.Date;
        var sinceMonday = ((int)day.DayOfWeek + 6) % 7;
        return DateTime.SpecifyKind(day.AddDays(-sinceMonday), DateTimeKind.Utc);
    }

    /// <summary>Why no new calls may be made under the weekly token budget, or null when they may.</summary>
    internal async Task<string?> BudgetNoteAsync(DateTime utcNow, CancellationToken ct)
    {
        var budget = _options.AiInsights.WeeklyTokenBudget;
        if (budget <= 0 || _tokensSince is null) return null;
        var since = BudgetWeekStart(utcNow);
        try
        {
            var used = await _tokensSince(since, ct);
            if (used < budget) return null;
            _logger.LogWarning("Revenue Analysis AI insights: the weekly token budget is used up ({Used:N0} of {Budget:N0} tokens since {Since:yyyy-MM-dd} UTC).",
                used, budget, since);
            return $"the weekly token budget is used up ({used:N0} of {budget:N0} tokens since {since:yyyy-MM-dd})";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A budget that cannot be read is not spent blindly.
            _logger.LogError(ex, "Revenue Analysis AI insights: the weekly token budget could not be checked in dbo.RevenueInsightRun; no AI calls.");
            return "the weekly token budget could not be checked (dbo.RevenueInsightRun)";
        }
    }

    /// <summary>The service-wide switch (RevenueAnalysisWeekly:AiInsights:Enabled) and the lab's own.</summary>
    public bool WantedFor(LabSnapshotConfig lab) => _options.AiInsights.Enabled && lab.RevenueAnalysis?.AiInsights == true;

    /// <summary>Why a lab's week gets no AI call, for the index (null when it does).</summary>
    public string? OffReason(LabSnapshotConfig lab) =>
        !_options.AiInsights.Enabled ? "AI insights are switched off (RevenueAnalysisWeekly:AiInsights:Enabled)"
        : lab.RevenueAnalysis?.AiInsights != true ? "AI insights are not switched on for this lab"
        : null;

    /// <summary>Extra minutes the build may take for this lab, when its insights are generated.</summary>
    public int ExtraMinutesFor(LabSnapshotConfig lab) => WantedFor(lab) ? Math.Max(1, _options.AiInsights.TimeoutMinutes) : 0;

    /// <summary>
    /// Reads <paramref name="pagePath"/> (the week's page built without AI insights, .html or .html.gz) and generates
    /// its insights. <paramref name="ct"/> is the service's token: only that cancels; its own timeout gives None.
    /// </summary>
    public async Task<RevenueInsightWeeklyOutput> RunAsync(string pagePath, RevenueInsightRunContext context, CancellationToken ct)
    {
        var tag = $"{context.LabName} {context.RunId} ({context.WeekFolder})";
        if (await BudgetNoteAsync(DateTime.UtcNow, ct) is { } over)
            return RevenueInsightWeeklyOutput.None(over);

        var minutes = Math.Max(1, _options.AiInsights.TimeoutMinutes);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(minutes));

        var (snapshot, unreadable) = await ReadPageAsync(pagePath, tag, minutes, timeout.Token, ct);
        if (unreadable is not null) return unreadable;

        RevenueInsightResult result;
        try
        {
            result = await _generator.Value.GenerateAsync(snapshot!, context, timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Generator messages carry no prompt or model text; a missing prompt file or schema lands here too.
            var why = ex is OperationCanceledException ? $"the AI calls took longer than {minutes} minutes" : $"the insights could not be generated ({ex.GetType().Name})";
            _logger.LogError(ex, "Revenue Analysis {Tag}: no AI insights - {Why}. The page keeps its own insights.", tag, why);
            return RevenueInsightWeeklyOutput.None(why);
        }

        var status = StatusOf(result);
        return new RevenueInsightWeeklyOutput(
            status,
            result.OkPages > 0 ? result.EmbedJson : null,
            result.StoreJson,
            Gzip(snapshot!.Json),
            NoteOf(result),
            result);
    }

    /// <summary>
    /// An admin rebuild that keeps the week's insights: no AI call. <paramref name="storedJson"/> is the week's
    /// REVENUEINSIGHTS.json; each of its pages (and its account summary) is checked again against the page just built,
    /// so a page whose figures changed since (a fix in the dashboard's logic) shows its own insights rather than
    /// figures it no longer has. Returns nothing to store: the stored files stay the record of the calls.
    /// </summary>
    public async Task<RevenueInsightWeeklyOutput> ReuseAsync(string pagePath, string? storedJson, RevenueInsightRunContext context, CancellationToken ct)
    {
        var tag = $"{context.LabName} {context.RunId} ({context.WeekFolder})";
        JsonObject? stored = null;
        try { stored = string.IsNullOrWhiteSpace(storedJson) ? null : JsonNode.Parse(storedJson) as JsonObject; }
        catch (System.Text.Json.JsonException) { }
        if (stored?["pages"] is not JsonArray storedPages || stored["manifest"] is not JsonObject storedManifest)
            return RevenueInsightWeeklyOutput.None("no stored AI insights to keep for this week; rebuild with new AI insights to generate them");

        var minutes = Math.Max(1, _options.AiInsights.TimeoutMinutes);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(minutes));
        var (snapshot, unreadable) = await ReadPageAsync(pagePath, tag, minutes, timeout.Token, ct);
        if (unreadable is not null) return unreadable;

        var dashboard = (string?)stored["dashboard"] ?? "";
        var filter = stored["filter_context"] as JsonObject ?? new JsonObject { ["date_filter"] = "", ["dimension_filters"] = "None" };
        var byId = storedPages.OfType<JsonObject>()
            .Where(p => p["page_id"] is JsonValue)
            .GroupBy(p => (string)p["page_id"]!)
            .ToDictionary(g => g.Key, g => g.First());
        var statusIn = storedManifest["pages"] as JsonObject;

        var statuses = new JsonObject();
        var kept = new List<JsonObject>();
        var notes = new List<string>();
        foreach (var id in RevenueAnalysisSnapshotExtractor.PageIds)
        {
            var before = (string?)statusIn?[id] ?? "skipped";
            if (!byId.TryGetValue(id, out var page))
            {
                statuses[id] = before;
                if (before != "ok") notes.Add($"{id}: {before}");
                continue;
            }
            if (!snapshot!.PageJson.TryGetValue(id, out var pageSnapshot))
            {
                statuses[id] = "skipped";
                notes.Add($"{id}: not on the rebuilt page");
                continue;
            }
            var answer = new JsonObject
            {
                ["schema_version"] = "1.0",
                ["dashboard"] = dashboard,
                ["filter_context"] = filter.DeepClone(),
                ["pages"] = new JsonArray(page.DeepClone()),
                ["account_summary"] = null,
            }.ToJsonString();
            var check = RevenueInsightValidator.ValidatePage(answer, id, pageSnapshot, snapshot.FilterContextJson);
            if (check.Ok)
            {
                kept.Add(check.Result!);
                statuses[id] = "ok";
            }
            else
            {
                statuses[id] = "fallback";
                notes.Add($"{id}: no longer matches the rebuilt page ({check.CodeText})");
            }
        }

        JsonObject? summary = null;
        var summaryStatus = "skipped";
        if (stored["account_summary"] is JsonObject storedSummary && kept.Count > 0)
        {
            var check = RevenueInsightValidator.ValidateSummary(new JsonObject { ["account_summary"] = storedSummary.DeepClone() }.ToJsonString(), kept);
            summaryStatus = check.Ok ? "ok" : "fallback";
            if (check.Ok) summary = check.Result?["account_summary"] as JsonObject ?? storedSummary;
        }
        if (summaryStatus != "ok") notes.Add($"{RevenueInsightGenerator.SummaryId}: {summaryStatus}");

        var generated = (string?)storedManifest["generated_utc"] ?? "";
        var embed = new JsonObject
        {
            ["schema_version"] = (string?)stored["schema_version"] ?? "1.0",
            ["dashboard"] = dashboard,
            ["filter_context"] = filter.DeepClone(),
            ["pages"] = new JsonArray(kept.Select(p => (JsonNode)p.DeepClone()).ToArray()),
            ["account_summary"] = summary?.DeepClone(),
            ["manifest"] = new JsonObject
            {
                ["model"] = (string?)storedManifest["model"] ?? "",
                ["generated_utc"] = generated,
                ["prompt_version"] = (string?)storedManifest["prompt_version"] ?? "",
                ["pages"] = statuses,
                ["account_summary"] = summaryStatus,
            },
        };

        var status = kept.Count == 0 ? "none"
            : kept.Count == RevenueAnalysisSnapshotExtractor.PageIds.Count && summaryStatus == "ok" ? "ok"
            : "partial";
        var note = $"kept the AI insights generated {generated}" + (notes.Count == 0 ? "" : "; " + string.Join("; ", notes));
        _logger.LogInformation("Revenue Analysis {Tag}: kept the stored AI insights - {Kept} page(s) still match, summary {Summary}.",
            tag, kept.Count, summaryStatus);
        return new RevenueInsightWeeklyOutput(status, kept.Count > 0 ? embed.ToJsonString() : null, null, null, note, null);
    }

    /// <summary>Reads the page's figures; on failure, the None output to return instead (only the service stopping throws).</summary>
    private async Task<(RevenueAnalysisSnapshot? Snapshot, RevenueInsightWeeklyOutput? None)> ReadPageAsync(
        string pagePath, string tag, int minutes, CancellationToken token, CancellationToken ct)
    {
        RevenueAnalysisSnapshot snapshot;
        try
        {
            snapshot = await _extract(pagePath, token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var why = ex is OperationCanceledException ? $"reading the page took longer than {minutes} minutes" : "the page could not be read in the headless browser";
            _logger.LogError(ex, "Revenue Analysis {Tag}: no AI insights - {Why}. The page keeps its own insights.", tag, why);
            return (null, RevenueInsightWeeklyOutput.None(why));
        }

        // A script error while the page rendered may leave figures missing: do not ask the model about such a page.
        if (snapshot.PageErrors.Count > 0)
        {
            _logger.LogError("Revenue Analysis {Tag}: no AI insights - the page reported {Count} script error(s) while it was read: {Errors}",
                tag, snapshot.PageErrors.Count, string.Join(" | ", snapshot.PageErrors.Take(5)));
            return (null, RevenueInsightWeeklyOutput.None($"the page reported {snapshot.PageErrors.Count} script error(s) while it was read"));
        }
        if (snapshot.PageJson.Count == 0)
            return (null, RevenueInsightWeeklyOutput.None("no analysis page could be read"));
        foreach (var p in snapshot.Pages.Where(p => p.Warning is not null))
            _logger.LogInformation("Revenue Analysis {Tag}: {Page} snapshot: {Warning}", tag, p.PageId, p.Warning);
        return (snapshot, null);
    }

    /// <summary>ok: every page and the summary passed; partial: some page did; none: no page did.</summary>
    internal static string StatusOf(RevenueInsightResult result) =>
        result.OkPages == 0 ? "none"
        : result.OkPages == result.Pages.Count && result.Summary.Status == "ok" ? "ok"
        : "partial";

    /// <summary>The pages that did not pass, with their check kinds ("trends: fallback (figures)"); null when all did.</summary>
    internal static string? NoteOf(RevenueInsightResult result)
    {
        var notes = result.Pages.Append(result.Summary)
            .Where(p => p.Status != "ok")
            .Select(p => $"{p.PageId}: {p.Status}{(p.Checks is null ? "" : $" ({p.Checks})")}")
            .ToList();
        return notes.Count == 0 ? null : string.Join("; ", notes);
    }

    private static byte[] Gzip(string json)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(Encoding.UTF8.GetBytes(json));
        return ms.ToArray();
    }
}
