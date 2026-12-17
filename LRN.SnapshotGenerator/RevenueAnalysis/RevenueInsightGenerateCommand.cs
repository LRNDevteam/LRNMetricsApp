using System.Text.Json;
using System.Text.RegularExpressions;
using LRN.Foundry.Shared;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>
/// --generate &lt;page.html[.gz] | page.snapshot.json&gt; [out.json]: the week's AI Key Insights for one built page, for
/// review before a lab is switched on. Reads the page (or a snapshot written by --extract), makes the 9 page calls
/// and the account summary call with the checks and retry of the weekly run, and writes the stored document
/// (REVENUEINSIGHTS.json shape) to out.json (default: &lt;page&gt;.insights.json beside it). No database: the calls
/// are printed instead of logged to dbo.RevenueInsightRun.
/// <para>This sends the page's aggregates (no claim rows) to the Foundry deployment, as the weekly run will.</para>
/// </summary>
public static class RevenueInsightGenerateCommand
{
    public static async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        var at = Array.FindIndex(args, a => a.Equals("--generate", StringComparison.OrdinalIgnoreCase));
        if (at + 1 >= args.Length)
        {
            Console.Error.WriteLine("Usage: LRN.SnapshotGenerator --generate <page.html|page.html.gz|page.snapshot.json> [out.json]");
            return 2;
        }
        var input = Path.GetFullPath(args[at + 1]);
        if (!File.Exists(input))
        {
            Console.Error.WriteLine($"Not found: {input}");
            return 2;
        }
        var stem = Regex.Replace(input, @"(\.snapshot)?\.(html(\.gz)?|json)$", "", RegexOptions.IgnoreCase);
        var outPath = at + 2 < args.Length && !args[at + 2].StartsWith("--", StringComparison.Ordinal)
            ? Path.GetFullPath(args[at + 2])
            : stem + ".insights.json";

        if (RevenueInsightAiCheck.OfflineConfiguration() is not { } config)
            return 1;
        var weekly = config.GetSection(RevenueAnalysisWeeklyOptions.SectionName).Get<RevenueAnalysisWeeklyOptions>() ?? new RevenueAnalysisWeeklyOptions();
        var foundry = config.GetSection(FoundryClientOptions.Section).Get<FoundryClientOptions>() ?? new FoundryClientOptions();

        try
        {
            RevenueAnalysisSnapshot snapshot;
            if (input.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var json = await File.ReadAllTextAsync(input, ct);
                List<string> ids;
                using (var doc = JsonDocument.Parse(json))
                    ids = doc.RootElement.GetProperty("pages").EnumerateArray().Select(p => p.GetProperty("page_id").GetString() ?? "").ToList();
                snapshot = RevenueAnalysisSnapshotExtractor.Read(json, ids, []);
            }
            else
            {
                Console.WriteLine("Reading the page in the headless browser ...");
                snapshot = await new RevenueAnalysisSnapshotExtractor(weekly).ExtractAsync(input, null, ct);
                foreach (var e in snapshot.PageErrors)
                    Console.WriteLine("Page script error: " + e);
            }

            var prompt = RevenueInsightPrompt.Load();
            Console.WriteLine($"Deployment {foundry.DeploymentName}, prompt {prompt.Version}, {snapshot.Pages.Count} page(s), {Math.Max(1, weekly.AiInsights.MaxParallelCalls)} at a time.");
            var client = new FoundryChatClient(foundry, FoundryChatClient.KeyFrom(k => config[k], foundry));
            var generator = new RevenueInsightGenerator(client, prompt, weekly.AiInsights, new ConsoleRunLog());
            var week = Path.GetFileName(stem);
            var result = await generator.GenerateAsync(snapshot, new RevenueInsightRunContext(null, "(review)", null, week), ct);

            await File.WriteAllTextAsync(outPath, result.StoreJson, ct);
            Console.WriteLine();
            foreach (var p in result.Pages.Append(result.Summary))
                Console.WriteLine($"{p.PageId,-20} {p.Status,-9} {p.Attempts} call(s) {p.DurationMs / 1000.0,6:N1} s  {p.Usage.TotalTokens,8:N0} tokens{(p.Checks is null ? "" : "  checks: " + p.Checks)}");
            Console.WriteLine($"{result.OkPages}/{result.Pages.Count} pages ok; model {result.Model}; {result.Usage}, {result.Usage.TotalTokens:N0} in all.");
            Console.WriteLine($"Insights written to {outPath}");
            Console.WriteLine("The file holds the page's figures and names: keep it on the server or in the team's secure share.");
            return result.OkPages > 0 ? 0 : 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine("Generation failed: " + ex.Message);
            return 1;
        }
    }

    /// <summary>Prints each call (status, tokens, check kinds) instead of writing dbo.RevenueInsightRun.</summary>
    private sealed class ConsoleRunLog : IRevenueInsightRunLog
    {
        private readonly object _lock = new();

        public Task WriteAsync(RevenueInsightRunRow row, CancellationToken ct)
        {
            lock (_lock)
                Console.WriteLine($"  {row.PageId,-20} try {row.Attempt}: {row.Status,-8} {row.DurationMs / 1000.0,6:N1} s  {row.Usage}{(row.ErrorText is null ? "" : "  [" + row.ErrorText + "]")}");
            return Task.CompletedTask;
        }

        public Task<long> TokensSinceAsync(DateTime sinceUtc, CancellationToken ct) => Task.FromResult(0L);
    }
}
