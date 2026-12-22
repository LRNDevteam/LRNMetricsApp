using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using LabMetricsDashboard.Controllers;
using LabMetricsDashboard.Services;
using LabMetricsDashboard.Services.ReportSnapshots;
using LabMetricsDashboard.Services.RevenueAnalysis;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LabMetricsDashboard.Tests;

/// <summary>
/// The weekly Revenue Analysis pages in the web app: listed per lab, opened only as REVENUEANALYSIS / Page files,
/// downloaded from storage once; and no way to build or rebuild one from the page.
/// </summary>
public sealed class RevenueAnalysisWeeklyTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ra-weekly-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private sealed class FakeIndex : IMasterDataSnapshotRepository
    {
        public Dictionary<long, MasterDataSnapshotFileDetail> Files { get; } = [];
        public List<RevenueAnalysisWeeklyRow>? Weeks { get; set; } = [];

        public Task<IReadOnlyList<MasterDataSnapshotRunRow>?> GetRunsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<MasterDataSnapshotFileRow>> GetFilesAsync(long snapshotRunId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<ReportSnapshotWeekRow>?> GetReportWeeksAsync(int weeks, CancellationToken ct) => throw new NotSupportedException();
        public Task<MasterDataSnapshotFileDetail?> GetFileAsync(long snapshotFileId, CancellationToken ct) =>
            Task.FromResult(Files.GetValueOrDefault(snapshotFileId));
        public Task<IReadOnlyList<RevenueAnalysisWeeklyRow>?> GetRevenueAnalysisWeeksAsync(int weeks, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RevenueAnalysisWeeklyRow>?>(Weeks);
    }

    private sealed class FakeStore : IReportSnapshotFileStore
    {
        public int Reads;
        public Task<byte[]> ReadAsync(string snapshotPath, CancellationToken ct)
        {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(new byte[] { 1, 2, 3 });
        }
    }

    private RevenueAnalysisWeeklyPages Pages(FakeIndex index, FakeStore store) => new(index, store,
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["RevenueAnalysis:OutputFolder"] = _folder }).Build(),
        NullLogger<RevenueAnalysisWeeklyPages>.Instance);

    private static MasterDataSnapshotFileDetail File(long id, string code = RevenueAnalysisWeeklyInfo.ReportCode, string set = RevenueAnalysisWeeklyInfo.PageResultSet) =>
        new() { SnapshotFileId = id, ReportCode = code, ResultSetName = set, BlobPath = $"Cove/R{id}_W_{code}.html.gz", LabName = "Cove", WeekFolder = "12.04.2026 - 12.10.2026" };

    [Fact]
    public async Task Only_a_weekly_page_file_opens_as_one()
    {
        var index = new FakeIndex();
        index.Files[1] = File(1);
        index.Files[2] = File(2, "CLAIMLEVEL", "Data");
        index.Files[3] = File(3, RevenueAnalysisWeeklyInfo.ReportCode, "Insights");
        var pages = Pages(index, new FakeStore());

        Assert.NotNull(await pages.GetAsync(1, CancellationToken.None));
        Assert.Null(await pages.GetAsync(2, CancellationToken.None));   // a data file: never served as a page
        Assert.Null(await pages.GetAsync(3, CancellationToken.None));
        Assert.Null(await pages.GetAsync(99, CancellationToken.None));  // gone (retention / re-run)
    }

    [Fact]
    public async Task A_page_is_downloaded_once_and_kept_by_its_file_id()
    {
        var store = new FakeStore();
        var pages = Pages(new FakeIndex(), store);

        var first = await pages.GetLocalPathAsync(File(7), CancellationToken.None);
        var second = await pages.GetLocalPathAsync(File(7), CancellationToken.None);
        var other = await pages.GetLocalPathAsync(File(8), CancellationToken.None);

        Assert.Equal(first, second);
        Assert.NotEqual(first, other);   // a rebuilt week is a new file id, never the old copy
        Assert.Equal(2, store.Reads);
        Assert.Equal(new byte[] { 1, 2, 3 }, System.IO.File.ReadAllBytes(first));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(first)!, "*.tmp"));
    }

    [Fact]
    public async Task The_list_is_the_labs_own_newest_week_first()
    {
        var index = new FakeIndex
        {
            Weeks =
            [
                new() { SnapshotFileId = 1, LabName = "Cove", WeekFolder = "11.27.2026 - 12.03.2026", SnapshotDate = new DateTime(2026, 12, 3) },
                new() { SnapshotFileId = 2, LabName = "Beech_Tree", WeekFolder = "12.04.2026 - 12.10.2026", SnapshotDate = new DateTime(2026, 12, 10) },
                new() { SnapshotFileId = 3, LabName = "Cove", WeekFolder = "12.04.2026 - 12.10.2026", SnapshotDate = new DateTime(2026, 12, 10) },
            ]
        };
        var list = await Pages(index, new FakeStore()).ListForLabAsync("Cove", "Cove", 12, CancellationToken.None);
        Assert.Equal([3L, 1L], list!.Select(w => w.SnapshotFileId));

        index.Weeks = null;   // snapshot tables not installed
        Assert.Null(await Pages(index, new FakeStore()).ListForLabAsync("Cove", "Cove", 12, CancellationToken.None));
    }

    [Theory]
    [InlineData("Cove", "12.04.2026 - 12.10.2026", "Cove_Revenue_Analysis_Week_12.04.2026-12.10.2026.html")]
    [InlineData("Analyze Pathology", "12.04.2026 - 12.10.2026", "Analyze_Pathology_Revenue_Analysis_Week_12.04.2026-12.10.2026.html")]
    [InlineData("Cove", "..\\..\\x", "Cove_Revenue_Analysis_Week_.._.._x.html")]
    public void Download_name_is_safe(string lab, string week, string expected) =>
        Assert.Equal(expected, RevenueAnalysisWeeklyPages.DownloadFileName(lab, week));

    // ---- the page only lists and serves weekly dashboards: nobody builds or rebuilds one from it

    [Fact]
    public void The_page_has_no_build_or_rebuild_actions()
    {
        var actions = typeof(RevenueAnalysisController)
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.Name)
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.Equal(["Index", "Weekly", "WeeklyDownload"], actions);

        Assert.DoesNotContain(typeof(RevenueAnalysisController).GetMethods(),
            m => m.GetCustomAttributes(typeof(HttpPostAttribute), inherit: true).Length > 0);
    }
}
