using LabMetricsDashboard.Services.ReportSnapshots;

namespace LabMetricsDashboard.Services.RevenueAnalysis;

/// <summary>
/// The weekly Revenue Analysis pages LRN.SnapshotGenerator stores in the snapshot container, for the web app.
/// A page is downloaded from blob once and kept on local disk by its index file id, because opening a dashboard
/// requests the same page once per window (up to nine). The id identifies one upload: a rebuilt week is a new
/// index row with a new id, so a kept copy is never stale. Copies older than <see cref="KeepDays"/> days are removed.
/// </summary>
public sealed class RevenueAnalysisWeeklyPages
{
    private const int KeepDays = 7;

    private readonly IMasterDataSnapshotRepository _index;
    private readonly IReportSnapshotFileStore _store;
    private readonly ILogger<RevenueAnalysisWeeklyPages> _logger;
    private readonly string _folder;

    public RevenueAnalysisWeeklyPages(IMasterDataSnapshotRepository index, IReportSnapshotFileStore store,
        IConfiguration configuration, ILogger<RevenueAnalysisWeeklyPages> logger)
    {
        _index = index;
        _store = store;
        _logger = logger;
        var root = configuration["RevenueAnalysis:OutputFolder"];
        _folder = Path.Combine(string.IsNullOrWhiteSpace(root)
            ? Path.Combine(Path.GetTempPath(), "LabMetricsDashboard", "RevenueAnalysis")
            : root, "weekly");
    }

    /// <summary>The lab's weekly pages, newest week first. Null when the snapshot index is not installed.</summary>
    public async Task<IReadOnlyList<RevenueAnalysisWeeklyRow>?> ListForLabAsync(string labKey, string? labDisplayName, int weeks, CancellationToken ct) =>
        ForLab(await ListAllAsync(weeks, ct), labKey, labDisplayName);

    /// <summary>Every lab's weekly pages (each lab's newest <paramref name="weeks"/>). Null when the snapshot index is not installed.</summary>
    public Task<IReadOnlyList<RevenueAnalysisWeeklyRow>?> ListAllAsync(int weeks, CancellationToken ct) =>
        _index.GetRevenueAnalysisWeeksAsync(weeks, ct);

    /// <summary>One lab's rows of <see cref="ListAllAsync"/>, newest week first.</summary>
    public static IReadOnlyList<RevenueAnalysisWeeklyRow>? ForLab(IReadOnlyList<RevenueAnalysisWeeklyRow>? rows, string labKey, string? labDisplayName) =>
        rows?
            .Where(w => LabMatches(w.LabName, labKey, labDisplayName))
            .OrderByDescending(w => w.SnapshotDate)
            .ToList();

    /// <summary>True when a snapshot run's lab name is the given lab (same normalisation as the Report Board).</summary>
    public static bool LabMatches(string? snapshotLabName, string labKey, string? labDisplayName)
    {
        var token = ReportCatalog.LabToken(snapshotLabName);
        return token.Length > 0
               && (token == ReportCatalog.LabToken(labKey) || token == ReportCatalog.LabToken(labDisplayName));
    }

    /// <summary>The index entry of a weekly page, or null when <paramref name="snapshotFileId"/> is not one (or is gone).</summary>
    public async Task<MasterDataSnapshotFileDetail?> GetAsync(long snapshotFileId, CancellationToken ct)
    {
        var file = await _index.GetFileAsync(snapshotFileId, ct);
        return file is not null
               && string.Equals(file.ReportCode, RevenueAnalysisWeeklyInfo.ReportCode, StringComparison.OrdinalIgnoreCase)
               && string.Equals(file.ResultSetName, RevenueAnalysisWeeklyInfo.PageResultSet, StringComparison.OrdinalIgnoreCase)
            ? file
            : null;
    }

    /// <summary>A local copy of the page (gzip-compressed HTML), downloaded from the container on first use.</summary>
    public async Task<string> GetLocalPathAsync(MasterDataSnapshotFileDetail file, CancellationToken ct)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, file.SnapshotFileId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".html.gz");
        if (File.Exists(path)) return path;

        var bytes = await _store.ReadAsync(file.BlobPath, ct);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllBytesAsync(temp, bytes, ct);
        try
        {
            File.Move(temp, path, overwrite: false);
        }
        catch (IOException)
        {
            // Another request stored it first: use theirs.
            TryDelete(temp);
        }

        RemoveOldCopies();
        return path;
    }

    /// <summary>The file name offered on download, e.g. Cove_Revenue_Analysis_Week_12.04.2026-12.10.2026.html.</summary>
    public static string DownloadFileName(string labDisplayName, string weekFolder)
    {
        static string Clean(string s, string keep)
        {
            var c = new string(s.Select(ch => char.IsLetterOrDigit(ch) || keep.Contains(ch) ? ch : '_').ToArray()).Trim('_');
            while (c.Contains("__", StringComparison.Ordinal)) c = c.Replace("__", "_", StringComparison.Ordinal);
            return c;
        }
        var week = Clean(weekFolder.Replace(" ", "", StringComparison.Ordinal), ".-");
        return $"{Clean(labDisplayName, "")}_Revenue_Analysis_Week_{(week.Length == 0 ? "unknown" : week)}.html";
    }

    private void RemoveOldCopies()
    {
        var cutoff = DateTime.UtcNow.AddDays(-KeepDays);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_folder))
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                    TryDelete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Old weekly Revenue Analysis copies could not be listed in {Folder}.", _folder);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
