using System.Diagnostics;
using System.Security.Cryptography;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Services;
using LabMetricsDashboard.Services.ReportSnapshots;
using LabMetricsDashboard.Services.RevenueAnalysis;
using LRN.MasterFileProcessorWorker.Snapshots;
using Microsoft.Extensions.Options;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

public enum RevenueAnalysisWeeklyOutcome { Built, AlreadyBuilt, GaveUp, Failed }


/// <summary>
/// Builds each enabled lab's Revenue Analysis page once per week, from that week's master data snapshot
/// (the CLAIMLEVEL and LINELEVEL Parquet files step 88 of the master file processor writes), and stores it
/// in the same run: <c>&lt;Lab&gt;/&lt;RunId&gt;_&lt;Week&gt;_REVENUEANALYSIS.html.gz</c>, indexed in
/// dbo.ReportSnapshotFile (<see cref="RevenueAnalysisWeeklyInfo"/>).
/// <para>
/// The week's snapshot is the page's window: every claim in it, no date-of-service filter, with the
/// snapshot date as the page's "today", so building the same week again gives the same figures. This is the only
/// place a page (and its AI Key Insights) is made: users open the stored page, and nobody builds or rebuilds one
/// from LRN Metrics. To build a week again, re-run its master file load.
/// </para>
/// <para>
/// Retention needs nothing extra: the page sits under the run's prefix, so it goes with the run, and a
/// re-run of the week is a new run that is built again.
/// </para>
/// </summary>
public sealed class RevenueAnalysisWeeklyService
{
    private readonly RevenueAnalysisWeeklyIndex _index;
    private readonly ReportSnapshotRepository _repository;
    private readonly SnapshotStoreFactory _storeFactory;
    private readonly IReportSnapshotFileStore _reader;
    private readonly IDenialCategoryMasterRepository _denials;
    private readonly IFeeScheduleRepository _fees;
    private readonly LabConfigOptions _labConfig;
    private readonly MasterDataSnapshotOptions _storage;
    private readonly ReportSnapshotOptions _snapshotOptions;
    private readonly RevenueAnalysisWeeklyOptions _options;
    private readonly RevenueInsightWeeklyStage _ai;

    private readonly RevenueAnalysisAlerts _alerts;
    private readonly ILogger<RevenueAnalysisWeeklyService> _logger;

    // Failed tries per snapshot run, so a week that cannot be built is not rebuilt every poll forever.
    private readonly Dictionary<long, int> _failures = new();

    public RevenueAnalysisWeeklyService(
        RevenueAnalysisWeeklyIndex index,
        ReportSnapshotRepository repository,
        SnapshotStoreFactory storeFactory,
        IReportSnapshotFileStore reader,
        IDenialCategoryMasterRepository denials,
        IFeeScheduleRepository fees,
        LabConfigOptions labConfig,
        IOptions<MasterDataSnapshotOptions> storage,
        IOptions<ReportSnapshotOptions> snapshotOptions,
        IOptions<RevenueAnalysisWeeklyOptions> options,
        RevenueInsightWeeklyStage ai,

        RevenueAnalysisAlerts alerts,
        ILogger<RevenueAnalysisWeeklyService> logger)
    {

        _alerts = alerts;
        _index = index;
        _repository = repository;
        _storeFactory = storeFactory;
        _reader = reader;
        _denials = denials;
        _fees = fees;
        _labConfig = labConfig;
        _storage = storage.Value;
        _snapshotOptions = snapshotOptions.Value;
        _options = options.Value;
        _ai = ai;
        _logger = logger;
    }

    public bool Enabled => _options.Enabled;

    private string LabsFolder =>
        Path.IsPathRooted(_snapshotOptions.LabsFolder) ? _snapshotOptions.LabsFolder : Path.Combine(AppContext.BaseDirectory, _snapshotOptions.LabsFolder);

    /// <summary>
    /// One poll: builds every enabled lab's weeks that have no page yet. A failed week never stops the others.
    /// <paramref name="ignoreMasterSwitch"/> (--revenue-once) runs it with RevenueAnalysisWeekly:Enabled off; the
    /// labs' own switches still apply.
    /// </summary>
    public async Task PollAsync(CancellationToken ct, bool ignoreMasterSwitch = false)
    {
        if (!_options.Enabled && !ignoreMasterSwitch)
        {
            _logger.LogInformation("Revenue Analysis weekly build is disabled (RevenueAnalysisWeekly:Enabled = false).");
            return;
        }

        var (labs, errors) = LabSnapshotConfig.LoadAll(LabsFolder);
        foreach (var error in errors)
            _logger.LogWarning("Revenue Analysis lab config: {Error}", error);

        // The masters are the same for every lab: read once per poll, and only when something is built.
        RevenueAnalysisMasters? masters = null;
        async Task<RevenueAnalysisMasters> Masters() => masters ??= await RevenueAnalysisMasters.LoadAsync(_denials, _fees, _logger, ct);


        var enabled = labs.Where(l => l.RevenueAnalysis?.Enabled == true).ToDictionary(l => l.LabId);
        if (enabled.Count == 0)
        {
            _logger.LogInformation("Revenue Analysis weekly build: no lab has RevenueAnalysis.Enabled in {Folder}.", LabsFolder);
            return;
        }

        var weeks = await _index.GetWeeksAsync(enabled.Keys.ToList(), _options.LookbackDays, ct);
        var due = weeks.Where(w => w.PageBuiltOnUtc is null).ToList();
        _logger.LogInformation("Revenue Analysis weekly build: {Labs} lab(s) enabled ({LabKeys}), {Weeks} week(s) with master data in the last {Days} day(s), {Due} to build.",
            enabled.Count, string.Join(", ", enabled.Values.Select(l => $"{l.LabKey}#{l.LabId}")), weeks.Count, _options.LookbackDays, due.Count);
        if (due.Count == 0) return;

        var outcomes = new List<string>();
        foreach (var week in due)
        {
            var outcome = await BuildWeekAsync(enabled[week.LabId], week, await Masters(), ct);
            outcomes.Add($"{enabled[week.LabId].LabKey} {week.RunId}: {outcome}");
        }
        _logger.LogInformation("Revenue Analysis weekly build done - {Outcomes}.", string.Join("; ", outcomes));
    }

    /// <summary>
    /// --revenue-regenerate (operations, on the server; never from LRN Metrics): builds the current week of every lab
    /// with AI insights on again, with new AI calls, when that week's page is already built but its insights are not
    /// <c>ok</c> (for example the headless browser was missing when it was built). Weeks that are <c>ok</c> are left
    /// alone, so running it twice costs nothing extra. The page and its insights files replace the week's earlier ones.
    /// </summary>
    public async Task<IReadOnlyList<string>> RegenerateCurrentWeeksAsync(CancellationToken ct)
    {
        var (labs, errors) = LabSnapshotConfig.LoadAll(LabsFolder);
        foreach (var error in errors)
            _logger.LogWarning("Revenue Analysis lab config: {Error}", error);

        var wanted = labs.Where(l => l.RevenueAnalysis?.Enabled == true && _ai.WantedFor(l)).ToDictionary(l => l.LabId);
        if (wanted.Count == 0)
            return ["No lab has Revenue Analysis with AI insights switched on (or RevenueAnalysisWeekly:AiInsights:Enabled is false)."];

        var weeks = await _index.GetWeeksAsync(wanted.Keys.ToList(), _options.LookbackDays, ct);
        var current = weeks.GroupBy(w => w.LabId).Select(g => g.OrderByDescending(w => w.SnapshotDate).First()).ToList();

        RevenueAnalysisMasters? masters = null;
        var results = new List<string>();
        foreach (var week in current.OrderBy(w => wanted[w.LabId].LabKey, StringComparer.OrdinalIgnoreCase))
        {
            var lab = wanted[week.LabId];
            var name = $"{lab.LabKey} {week.WeekFolder} (run {week.RunId})";
            if (week.PageAiInsights == "ok")
            {
                results.Add($"{name}: already has AI insights - skipped");
                continue;
            }
            masters ??= await RevenueAnalysisMasters.LoadAsync(_denials, _fees, _logger, ct);
            _failures.Remove(week.SnapshotRunId);
            var outcome = await BuildWeekAsync(lab, week, masters, ct);
            results.Add($"{name}: {outcome}");
        }
        foreach (var lab in wanted.Values.Where(l => current.All(w => w.LabId != l.LabId)).OrderBy(l => l.LabKey))
            results.Add($"{lab.LabKey}: no master data snapshot in the last {_options.LookbackDays} days - nothing to build");
        return results;
    }

    private async Task<RevenueAnalysisWeeklyOutcome> BuildWeekAsync(
        LabSnapshotConfig lab, RevenueAnalysisWeek week, RevenueAnalysisMasters masters, CancellationToken ct)
    {
        var tag = $"{lab.LabKey} {week.RunId} ({week.WeekFolder})";
        var tries = _failures.GetValueOrDefault(week.SnapshotRunId);
        if (tries >= Math.Max(1, _options.MaxAttempts))
            return RevenueAnalysisWeeklyOutcome.GaveUp;

        // The AI stage has its own time limit (and stores the page without insights when it runs out); the build's
        // limit is extended by it, so a slow week of AI calls never costs the week its page.
        var minutes = Math.Max(1, _options.BuildTimeoutMinutes) + _ai.ExtraMinutesFor(lab);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(minutes));
        try
        {
            var info = await BuildAndStoreAsync(lab, week, masters, timeout.Token);
            _failures.Remove(week.SnapshotRunId);
            _logger.LogInformation("Revenue Analysis {Tag}: built - {Claims:N0} claims, {Lines:N0} lines, {Mb:N1} MB, {Seconds}s, AI insights {Ai}{AiNote}.{Warnings}",
                tag, info.Claims, info.Lines, info.UncompressedBytes / 1048576.0, info.Seconds, info.AiInsights,
                info.AiInsightsNote is null ? "" : $" ({info.AiInsightsNote})",
                info.Warnings.Count > 0 ? " Warnings: " + string.Join(" | ", info.Warnings) : "");
            if (_ai.WantedFor(lab))
                await AlertInsightsAsync(lab, week, info, ct);
            return RevenueAnalysisWeeklyOutcome.Built;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var why = ex is OperationCanceledException ? $"the build took longer than {minutes} minutes" : ex.Message;
            _failures[week.SnapshotRunId] = ++tries;
            if (tries >= Math.Max(1, _options.MaxAttempts))
                _logger.LogError(ex, "Revenue Analysis {Tag} failed ({Why}); try {Try} of {Max}, so it is not tried again until the service restarts.",
                    tag, why, tries, _options.MaxAttempts);
            else
                _logger.LogError(ex, "Revenue Analysis {Tag} failed ({Why}); try {Try} of {Max}, retried on the next poll.",
                    tag, why, tries, _options.MaxAttempts);
            return RevenueAnalysisWeeklyOutcome.Failed;
        }
    }

    // The budget message goes out once per budget week, not once per lab.
    private DateTime? _budgetAlerted;

    private Task AlertInsightsAsync(LabSnapshotConfig lab, RevenueAnalysisWeek week, RevenueAnalysisWeeklyInfo info, CancellationToken ct)
    {
        if (info.AiInsightsNote?.StartsWith(RevenueInsightWeeklyStage.BudgetNotePrefix, StringComparison.Ordinal) == true)
        {
            var budgetWeek = RevenueInsightWeeklyStage.BudgetWeekStart(DateTime.UtcNow);
            if (_budgetAlerted == budgetWeek) return Task.CompletedTask;
            _budgetAlerted = budgetWeek;
        }
        return _alerts.InsightsAsync(lab.LabKey, week.WeekFolder, week.RunId, info.AiInsights, info.AiInsightsNote, ct);
    }

    /// <summary>
    /// Downloads the week's two files and builds the page. When the lab has AI insights: reads that page's figures,
    /// generates the insights and builds the page again with them embedded (the build is deterministic, so only
    /// the insights differ), and stores REVENUEINSIGHTS.json and REVENUESNAPSHOT.json.gz in the run. The page is
    /// uploaded and indexed last: its index row is what marks the week built. Throws on failure (the AI stage
    /// itself never does; it leaves the page with its own insights).
    /// </summary>
    private async Task<RevenueAnalysisWeeklyInfo> BuildAndStoreAsync(
        LabSnapshotConfig lab, RevenueAnalysisWeek week, RevenueAnalysisMasters masters, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(week.BlobPrefix))
            throw new InvalidOperationException("The snapshot run has no BlobPrefix, so the page has nowhere to go.");

        var snapshotDate = DateOnly.FromDateTime(week.SnapshotDate);
        var input = new RevenueAnalysisBuildInput
        {
            LabDisplayName = _labConfig.DisplayNameFor(lab.LabKey),
            SourceLabel = RevenueAnalysisWeeklyInfo.SourceLabel(week.WeekFolder, snapshotDate),
            SourceShort = RevenueAnalysisWeeklyInfo.SourceShort(snapshotDate),
            AsOf = week.SnapshotDate.Date,
            DosFrom = null,          // the week's snapshot is the window: every claim in it
            DosTo = null,
            MaxClaims = _options.MaxClaims,
            Masters = masters,
        };

        var work = string.IsNullOrWhiteSpace(_storage.WorkFolder)
            ? Path.Combine(Path.GetTempPath(), "LRN-RevenueAnalysis")
            : Path.Combine(_storage.WorkFolder, "RevenueAnalysis");
        Directory.CreateDirectory(work);
        var id = Guid.NewGuid().ToString("N");
        var local = Path.Combine(work, $"{id}.html.gz");
        var temps = new List<string> { local };
        try
        {
            var claims = await _reader.ReadAsync(week.ClaimPath, ct);
            var lines = await _reader.ReadAsync(week.LinePath, ct);
            var built = await BuildToFileAsync(input, claims, lines, local, ct);

            // AI Key Insights (spec steps 4-9), generated from the figures of the page just built.
            var context = new RevenueInsightRunContext(week.SnapshotRunId, lab.LabKey, week.RunId, week.WeekFolder);
            var ai = _ai.OffReason(lab) is { } off
                ? RevenueInsightWeeklyOutput.None(off)
                : await _ai.RunAsync(local, context, ct);

            if (ai.EmbedJson is not null)
            {
                var withAi = Path.Combine(work, $"{id}.ai.html.gz");
                temps.Add(withAi);
                var rebuilt = await BuildToFileAsync(input with { AiInsightsJson = ai.EmbedJson }, claims, lines, withAi, ct);
                if (rebuilt.Claims != built.Claims || rebuilt.Lines != built.Lines)
                    throw new InvalidOperationException($"The page built again with its AI insights has different counts ({rebuilt.Claims:N0} / {rebuilt.Lines:N0} claims / lines, was {built.Claims:N0} / {built.Lines:N0}).");
                local = withAi;
                built = rebuilt;
            }
            claims = lines = [];   // the week's rows are not needed past here

            // The insights files go first: the page's index row, written last, is what marks the week built,
            // so a failure in between builds the week again on the next poll.
            if (ai.StoreJson is not null && ai.SnapshotGzip is not null)
            {
                var insightsFile = Path.Combine(work, $"{id}.insights.json");
                var snapshotFile = Path.Combine(work, $"{id}.snapshot.json.gz");
                temps.Add(insightsFile);
                temps.Add(snapshotFile);
                await File.WriteAllTextAsync(insightsFile, ai.StoreJson, new System.Text.UTF8Encoding(false), ct);
                await File.WriteAllBytesAsync(snapshotFile, ai.SnapshotGzip, ct);

                var filesInfo = InsightsFileInfo(ai);
                var pagesRead = ai.Result?.Pages.Count(p => p.Status != "skipped") ?? 0;
                await UploadAndIndexAsync(week, insightsFile, RevenueAnalysisWeeklyInfo.InsightsFileSuffix, SnapshotContentTypes.Json,
                    RevenueAnalysisWeeklyInfo.InsightsReportCode, RevenueAnalysisWeeklyInfo.InsightsResultSet, ai.Result?.OkPages ?? 0, filesInfo, ct);
                await UploadAndIndexAsync(week, snapshotFile, RevenueAnalysisWeeklyInfo.SnapshotFileSuffix, SnapshotContentTypes.GzipJson,
                    RevenueAnalysisWeeklyInfo.InsightsReportCode, RevenueAnalysisWeeklyInfo.SnapshotResultSet, pagesRead, filesInfo, ct);
            }

            string sha;
            await using (var fs = File.OpenRead(local))
                sha = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
            var size = new FileInfo(local).Length;

            var info = new RevenueAnalysisWeeklyInfo
            {
                LabKey = lab.LabKey,
                LabDisplayName = input.LabDisplayName,
                RunId = week.RunId,
                WeekFolder = week.WeekFolder,
                SnapshotDate = snapshotDate,
                Claims = built.Claims,
                Lines = built.Lines,
                DuplicateClaimsSkipped = built.DuplicateClaimsSkipped,
                UnmatchedLinesSkipped = built.UnmatchedLinesSkipped,
                DataDosMin = built.DataDosMin,
                DataDosMax = built.DataDosMax,
                UncompressedBytes = built.UncompressedBytes,
                Warnings = built.Warnings,
                BuiltOnUtc = DateTime.UtcNow,
                Seconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
                AppVersion = RevenueAnalysisWeeklyInfo.CurrentAppVersion(),
                AiInsights = ai.Status,
                AiInsightsNote = ai.Note,
            };

            // Under the run's own prefix, so retention and a re-run of the same RunId remove it with the run.
            var path = week.BlobPrefix + RevenueAnalysisWeeklyInfo.PageFileSuffix;
            await _storeFactory.Store.UploadAsync(local, path, sha, ct, SnapshotContentTypes.GzipHtml);
            await _repository.AddFileAsync(week.SnapshotRunId, new SnapshotFileInfo(
                RevenueAnalysisWeeklyInfo.ReportCode, RevenueAnalysisWeeklyInfo.PageResultSet, path,
                built.Claims, size, sha, info.ToJson(), RevenueAnalysisWeeklyInfo.CurrentFormatVersion), ct);
            return info;
        }
        finally
        {
            foreach (var temp in temps)
                try { File.Delete(temp); } catch { /* temp file; swept by the work folder's cleanup */ }
        }
    }

    private static async Task<RevenueAnalysisBuildResult> BuildToFileAsync(
        RevenueAnalysisBuildInput input, byte[] claims, byte[] lines, string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        return await RevenueAnalysisBuilder.BuildFromParquetAsync(input, claims, lines, file, progress: null, ct);
    }

    /// <summary>Uploads a file under the run's prefix and indexes it (replacing the run's earlier row of that code and set).</summary>
    private async Task UploadAndIndexAsync(RevenueAnalysisWeek week, string localPath, string suffix, string contentType,
        string reportCode, string resultSet, int rowCount, string schemaJson, CancellationToken ct)
    {
        string sha;
        await using (var fs = File.OpenRead(localPath))
            sha = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
        var path = week.BlobPrefix + suffix;
        await _storeFactory.Store.UploadAsync(localPath, path, sha, ct, contentType);
        await _repository.AddFileAsync(week.SnapshotRunId, new SnapshotFileInfo(
            reportCode, resultSet, path, rowCount, new FileInfo(localPath).Length, sha, schemaJson,
            RevenueAnalysisWeeklyInfo.CurrentFormatVersion), ct);
    }

    /// <summary>The index row's SchemaJson of the two insights files: outcome and model, no figures.</summary>
    internal static string InsightsFileInfo(RevenueInsightWeeklyOutput ai) =>
        new System.Text.Json.Nodes.JsonObject
        {
            ["FormatVersion"] = RevenueAnalysisWeeklyInfo.CurrentFormatVersion,
            ["AiInsights"] = ai.Status,
            ["AiInsightsNote"] = ai.Note,
            ["OkPages"] = ai.Result?.OkPages ?? 0,
            ["Pages"] = ai.Result?.Pages.Count ?? 0,
            ["AccountSummary"] = ai.Result?.Summary.Status,
            ["Model"] = ai.Result?.Model,
            ["PromptVersion"] = ai.Result?.PromptVersion,
            ["GeneratedUtc"] = ai.Result?.GeneratedUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["TotalTokens"] = ai.Result?.Usage.TotalTokens ?? 0,
        }.ToJsonString();
}
