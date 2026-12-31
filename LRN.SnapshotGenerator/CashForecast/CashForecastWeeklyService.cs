using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using LabMetricsDashboard.Models;
using LabMetricsDashboard.Services.CashForecast;
using LRN.MasterFileProcessorWorker.Snapshots;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace LRN.SnapshotGenerator.CashForecast;

public enum CashForecastWeeklyOutcome { Built, AlreadyBuilt, Waiting, Skipped, Superseded, GaveUp, Failed }

/// <summary>The RunId of the week a lab's database holds now (the newest RunId in ClaimLevelData).</summary>
public interface ICashForecastLabRunInfo
{
    Task<string?> LoadedRunIdAsync(string labConnectionString, CancellationToken ct);
}

/// <summary>The Production Report's own read of the loaded run (LRN.ProductionReports), so both agree on "this week".</summary>
public sealed class ProductionReportLabRunInfo(LRN.ProductionReports.Services.IProductionReportRepository production) : ICashForecastLabRunInfo
{
    public async Task<string?> LoadedRunIdAsync(string labConnectionString, CancellationToken ct)
    {
        var (_, runId) = await production.GetRunInfoAsync(labConnectionString, ct);
        return string.IsNullOrWhiteSpace(runId) ? null : runId.Trim();
    }
}

/// <summary>
/// Plan Part 13: each enabled lab's Cash Forecast workbook, once per weekly load. The forecast reads the lab's live
/// database (ClaimLevelData / LineLevelData / ARWB_Claim), not a Parquet snapshot, so a week can only be built while
/// the lab still holds it: each poll reads the RunId the lab has loaded, finds that run in the snapshot index
/// (dbo.ReportSnapshotRun, written by the master file processor once the load is done), and builds it when its
/// workbook is missing. The workbook is the page's Download &gt; Excel at the lab's default as-of with no what-ifs,
/// the default back-test and the default Performance view, and never the Claim detail sheet (aggregates only).
/// <para>
/// Stored under the run's prefix as <c>&lt;BlobPrefix&gt;_CASHFORECAST.xlsx</c> and indexed in dbo.ReportSnapshotFile
/// (ReportCode CASHFORECAST, SchemaJson <see cref="CashForecastWeeklyInfo"/>), so retention removes it with its run.
/// Its status goes to ReportsWorkflowTracker as "Cash Forecast" (the Report Board's column). A week is not built
/// when the lab's loaded RunId changes during the build (a new load started); the next poll builds the new week.
/// </para>
/// </summary>
public sealed class CashForecastWeeklyService
{
    private readonly CashForecastWeeklyIndex _index;
    private readonly ReportSnapshotRepository _repository;
    private readonly SnapshotStoreFactory _storeFactory;
    private readonly SnapshotWorkflowTracker _tracker;
    private readonly ICashForecastConfigRepository _configs;
    private readonly ICashForecastLabRunInfo _runInfo;
    private readonly IServiceScopeFactory _scopes;
    private readonly LabSettings _labSettings;
    private readonly MasterDataSnapshotOptions _storage;
    private readonly ReportSnapshotOptions _snapshotOptions;
    private readonly CashForecastWeeklyOptions _options;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger<CashForecastWeeklyService> _logger;

    // Failed tries per snapshot run, so a week that cannot be built is not rebuilt every poll forever.
    private readonly Dictionary<long, int> _failures = new();

    public CashForecastWeeklyService(
        CashForecastWeeklyIndex index,
        ReportSnapshotRepository repository,
        SnapshotStoreFactory storeFactory,
        SnapshotWorkflowTracker tracker,
        ICashForecastConfigRepository configs,
        ICashForecastLabRunInfo runInfo,
        IServiceScopeFactory scopes,
        LabSettings labSettings,
        IOptions<MasterDataSnapshotOptions> storage,
        IOptions<ReportSnapshotOptions> snapshotOptions,
        IOptions<CashForecastWeeklyOptions> options,
        ILoggerFactory loggers)
    {
        _index = index;
        _repository = repository;
        _storeFactory = storeFactory;
        _tracker = tracker;
        _configs = configs;
        _runInfo = runInfo;
        _scopes = scopes;
        _labSettings = labSettings;
        _storage = storage.Value;
        _snapshotOptions = snapshotOptions.Value;
        _options = options.Value;
        _loggers = loggers;
        _logger = loggers.CreateLogger<CashForecastWeeklyService>();
    }

    public bool Enabled => _options.Enabled;

    private string LabsFolder =>
        Path.IsPathRooted(_snapshotOptions.LabsFolder) ? _snapshotOptions.LabsFolder : Path.Combine(AppContext.BaseDirectory, _snapshotOptions.LabsFolder);

    /// <summary>
    /// One poll: every enabled lab's loaded week that has no workbook yet. A failed lab never stops the others.
    /// <paramref name="ignoreMasterSwitch"/> (--cashforecast-once) runs it with CashForecastWeekly:Enabled off; the labs'
    /// own switches (EnableCashForecast and the mapping marked ready) still apply. Returns one line per lab.
    /// </summary>
    public async Task<IReadOnlyList<string>> PollAsync(CancellationToken ct, bool ignoreMasterSwitch = false)
    {
        if (!_options.Enabled && !ignoreMasterSwitch)
        {
            _logger.LogInformation("Cash Forecast weekly build is disabled (CashForecastWeekly:Enabled = false).");
            return ["Disabled (CashForecastWeekly:Enabled = false)."];
        }

        var (labs, errors) = LabSnapshotConfig.LoadAll(LabsFolder);
        foreach (var error in errors)
            _logger.LogWarning("Cash Forecast lab config: {Error}", error);

        var enabled = labs
            .Where(l => _labSettings.Labs.TryGetValue(l.LabKey, out var c) && c.EnableCashForecast && !string.IsNullOrWhiteSpace(c.DbConnectionString))
            .OrderBy(l => l.LabKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (enabled.Count == 0)
        {
            _logger.LogInformation("Cash Forecast weekly build: no lab in {Folder} has EnableCashForecast in its lab config.", LabsFolder);
            return ["No lab has EnableCashForecast (and a file in the Labs folder)."];
        }

        var results = new List<string>();
        foreach (var lab in enabled)
        {
            string line;
            try { line = await PollLabAsync(lab, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // LRNMaster or the lab database unreachable before a build started: try again next poll.
                _logger.LogError(ex, "Cash Forecast {Lab}: the weekly check failed.", lab.LabKey);
                line = $"{CashForecastWeeklyOutcome.Failed}: the check failed ({ex.Message})";
            }
            results.Add($"{lab.LabKey}: {line}");
        }
        _logger.LogInformation("Cash Forecast weekly build - {Outcomes}.", string.Join("; ", results));
        return results;
    }

    private async Task<string> PollLabAsync(LabSnapshotConfig lab, CancellationToken ct)
    {
        var stored = await _configs.GetAsync(lab.LabKey, ct);
        if (stored is null) return $"{CashForecastWeeklyOutcome.Skipped}: no Cash Forecast mapping saved";
        if (!stored.IsEnabled) return $"{CashForecastWeeklyOutcome.Skipped}: the mapping is not marked ready";

        var connection = _labSettings.Labs[lab.LabKey].DbConnectionString!;
        var runId = await _runInfo.LoadedRunIdAsync(connection, ct);
        if (runId is null) return $"{CashForecastWeeklyOutcome.Waiting}: no RunId in the lab's ClaimLevelData";

        var week = await _index.FindRunAsync(lab.LabId, runId, ct);
        if (week is null) return $"{CashForecastWeeklyOutcome.Waiting}: run {runId} is not in the snapshot index yet";
        if (string.Equals(week.Status, "InProgress", StringComparison.OrdinalIgnoreCase))
            return $"{CashForecastWeeklyOutcome.Waiting}: run {runId} ({week.WeekFolder}) is still being snapshotted";
        if (week.WorkbookBuiltOnUtc is { } built)
            return $"{CashForecastWeeklyOutcome.AlreadyBuilt}: run {runId} ({week.WeekFolder}) on {built:yyyy-MM-dd HH:mm} UTC";

        return await BuildWeekAsync(lab, week, connection, ct);
    }

    private async Task<string> BuildWeekAsync(LabSnapshotConfig lab, CashForecastWeek week, string connection, CancellationToken ct)
    {
        var tag = $"{lab.LabKey} {week.RunId} ({week.WeekFolder})";
        var tries = _failures.GetValueOrDefault(week.SnapshotRunId);
        var max = Math.Max(1, _options.MaxAttempts);
        if (tries >= max) return $"{CashForecastWeeklyOutcome.GaveUp}: run {week.RunId} failed {tries} time(s); restart the service to try again";

        var minutes = Math.Max(1, _options.BuildTimeoutMinutes);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(minutes));
        try
        {
            var info = await BuildAndStoreAsync(lab, week, connection, timeout.Token);
            if (info is null)
            {
                _logger.LogInformation("Cash Forecast {Tag}: the lab loaded a new run during the build; not stored, the next poll builds the new week.", tag);
                return $"{CashForecastWeeklyOutcome.Superseded}: the lab loaded a new run during the build";
            }
            _failures.Remove(week.SnapshotRunId);
            var remarks = Remarks(info);
            _logger.LogInformation("Cash Forecast {Tag}: built - {Remarks} {Seconds}s.", tag, remarks, info.Seconds);
            await _tracker.WriteStatusAsync(_options.TrackerReportName, week.RunId, lab.LabId, week.LabName, week.WeekFolder,
                failed: false, info.Claims, remarks, ct);
            return $"{CashForecastWeeklyOutcome.Built}: run {week.RunId} ({week.WeekFolder}) - {remarks}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var why = ex is OperationCanceledException ? $"the build took longer than {minutes} minutes" : ex.Message;
            _failures[week.SnapshotRunId] = ++tries;
            var again = tries >= max ? "not tried again until the service restarts" : "retried on the next poll";
            _logger.LogError(ex, "Cash Forecast {Tag} failed ({Why}); try {Try} of {Max}, {Again}.", tag, why, tries, max, again);
            await _tracker.WriteStatusAsync(_options.TrackerReportName, week.RunId, lab.LabId, week.LabName, week.WeekFolder,
                failed: true, 0, $"Weekly workbook failed (try {tries} of {max}, {again}): {why}", ct);
            return $"{CashForecastWeeklyOutcome.Failed}: {why} (try {tries} of {max})";
        }
    }

    /// <summary>
    /// Reads the lab, builds the workbook and stores it. Null when the lab's loaded RunId changed meanwhile (nothing stored).
    /// The forecast runs on its own cache, dropped afterwards, so the service does not keep a lab's rows between weeks.
    /// </summary>
    private async Task<CashForecastWeeklyInfo?> BuildAndStoreAsync(LabSnapshotConfig lab, CashForecastWeek week, string connection, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(week.BlobPrefix))
            throw new InvalidOperationException("The snapshot run has no BlobPrefix, so the workbook has nowhere to go.");

        CashForecastWorkbookResult built;
        using (var cache = new MemoryCache(new MemoryCacheOptions()))
        {
            var service = new CashForecastService(_configs, new CashForecastSourceCache(cache, _scopes), cache,
                _loggers.CreateLogger<CashForecastService>(), new CashForecastPayerGroupSource(cache, _scopes));
            built = await CashForecastWorkbookBuilder.BuildAsync(service, lab.LabKey, labEnabled: true, asOf: null, overrides: null,
                backtestAsOf: null, performance: null, includeClaimDetail: false, refresh: true, ct);
        }
        if (!built.Run.Lab.MappingReady)
            throw new InvalidOperationException("The mapping was marked not ready while the workbook was built.");

        // The lab's data must still be the week's: a load that started meanwhile replaces ClaimLevelData.
        var now = await _runInfo.LoadedRunIdAsync(connection, ct);
        if (!string.Equals(now, week.RunId, StringComparison.OrdinalIgnoreCase)) return null;

        var run = built.Run.Run;
        var bt = built.Backtest?.Result;
        var info = new CashForecastWeeklyInfo
        {
            LabKey = lab.LabKey,
            RunId = week.RunId,
            WeekFolder = week.WeekFolder,
            AsOf = run.AsOf,
            ConfigVersion = built.Run.Lab.ConfigVersion,
            HorizonWeeks = run.Params.HorizonWeeks,
            Claims = run.Detail.Count,
            ExpectedTotal = Math.Round((decimal)run.Totals.Total, 2),
            BacktestAsOf = bt?.AsOf,
            BacktestForecast = bt is null ? null : Math.Round((decimal)bt.ForecastTotal, 2),
            BacktestActual = bt is null ? null : Math.Round((decimal)bt.ActualTotal, 2),
            BacktestNote = built.BacktestError,
            DataReadAtUtc = built.Run.Lab.DataReadAtUtc,
            BuiltOnUtc = DateTime.UtcNow,
            Seconds = Math.Round(sw.Elapsed.TotalSeconds, 1),
            AppVersion = CashForecastWeeklyInfo.CurrentAppVersion(),
        };

        var work = string.IsNullOrWhiteSpace(_storage.WorkFolder)
            ? Path.Combine(Path.GetTempPath(), "LRN-CashForecast")
            : Path.Combine(_storage.WorkFolder, "CashForecast");
        Directory.CreateDirectory(work);
        var local = Path.Combine(work, Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            await File.WriteAllBytesAsync(local, built.Bytes, ct);
            var sha = Convert.ToHexString(SHA256.HashData(built.Bytes)).ToLowerInvariant();
            // Under the run's own prefix, so retention and a re-run of the same RunId remove it with the run.
            var path = week.BlobPrefix + CashForecastWeeklyInfo.FileSuffix;
            await _storeFactory.Store.UploadAsync(local, path, sha, ct, CashForecastExport.XlsxContentType);
            await _repository.AddFileAsync(week.SnapshotRunId, new SnapshotFileInfo(
                CashForecastWeeklyInfo.ReportCode, CashForecastWeeklyInfo.ResultSet, path,
                info.Claims, built.Bytes.LongLength, sha, info.ToJson(), CashForecastWeeklyInfo.CurrentFormatVersion), ct);
            return info;
        }
        finally
        {
            try { File.Delete(local); } catch { /* temp file; swept by the work folder's cleanup */ }
        }
    }

    /// <summary>The tracker's Remarks: what the week's forecast came to (aggregates only).</summary>
    internal static string Remarks(CashForecastWeeklyInfo i)
    {
        var us = CultureInfo.GetCultureInfo("en-US");
        var s = string.Format(us, "As of {0:yyyy-MM-dd}: {1:C0} expected over {2} weeks from {3:N0} claims (mapping v{4}).",
            i.AsOf, i.ExpectedTotal, i.HorizonWeeks, i.Claims, i.ConfigVersion);
        if (i.BacktestForecast is { } f && i.BacktestActual is { } a)
            s += string.Format(us, " Back-test from {0:yyyy-MM-dd}: {1:C0} forecast vs {2:C0} paid.", i.BacktestAsOf, f, a);
        else if (i.BacktestNote is not null)
            s += " " + i.BacktestNote;
        return s;
    }
}
