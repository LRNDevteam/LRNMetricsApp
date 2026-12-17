using System.IO.Compression;
using LabMetricsDashboard.Services.ReportSnapshots;

namespace LabMetricsDashboard.Services.RevenueAnalysis;

/// <summary>The lookups every build needs besides the claim and line rows (read once per build).</summary>
public sealed class RevenueAnalysisMasters
{
    /// <summary>Normalized denial code (DenialCodeKey) -> description and category.</summary>
    public Dictionary<string, (string Description, string Category)> Denials { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Normalized denial codes of LRNMaster.dbo.NonCollectibleDenialMaster.</summary>
    public HashSet<string> NonCollectible { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>CPT / HCPCS -> CLFS short description.</summary>
    public Dictionary<string, string> CptDescriptions { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A master that could not be read: the build goes on without it and says so on the page.</summary>
    public List<string> Warnings { get; } = [];

    /// <summary>
    /// Reads the Denial Category Master, the non-collectible denial master and the fee schedule's CPT
    /// descriptions. A master that fails is logged and becomes a warning; it never fails the build.
    /// </summary>
    public static async Task<RevenueAnalysisMasters> LoadAsync(
        IDenialCategoryMasterRepository? denialRepo, IFeeScheduleRepository? feeRepo, ILogger logger, CancellationToken ct)
    {
        var m = new RevenueAnalysisMasters();

        try
        {
            if (denialRepo is null) throw new InvalidOperationException("No denial category repository is registered.");
            foreach (var row in await denialRepo.GetCategoriesAsync(ct))
            {
                var key = DenialCodeKey.Normalize(row.DenialCode);
                if (key.Length == 0) continue;
                var entry = ((row.Description ?? "").Trim(), (row.ActionCategory ?? "").Trim());

                // Several master rows can normalize to one code ("96" and "OA96" -> 96). The master is
                // read ordered by category, so a row with a BLANK category arrives first - and taking
                // the first row let "OA96 (no category)" hide "96 = Medical Necessity", which sent
                // hundreds of claims to "Uncategorized". A row that has a category always wins; among
                // equals the first is kept, and a description fills in when the kept row has none.
                if (!m.Denials.TryGetValue(key, out var kept))
                    m.Denials[key] = entry;
                else if (kept.Category.Length == 0 && entry.Item2.Length > 0)
                    m.Denials[key] = (kept.Description.Length > 0 ? kept.Description : entry.Item1, entry.Item2);
                else if (kept.Description.Length == 0 && entry.Item1.Length > 0)
                    m.Denials[key] = (entry.Item1, kept.Category);
            }
            foreach (var row in await denialRepo.GetNonCollectibleAsync(ct))
            {
                var key = DenialCodeKey.Normalize(row.DenialCode);
                if (key.Length > 0) m.NonCollectible.Add(key);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Denial category master unavailable for Revenue Analysis.");
            m.Warnings.Add("The Denial Category Master could not be read - denial categories show as uncategorized.");
        }

        try
        {
            if (feeRepo is null) throw new InvalidOperationException("No fee schedule repository is registered.");
            foreach (var row in await feeRepo.GetAllAsync(ct))
                if (!string.IsNullOrWhiteSpace(row.ShortDescription))
                    m.CptDescriptions.TryAdd(row.Hcpcs.Trim().ToUpperInvariant(), row.ShortDescription.Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Fee schedule unavailable for Revenue Analysis CPT descriptions.");
            m.Warnings.Add("The Fee Schedule could not be read - CPT codes show without descriptions.");
        }

        return m;
    }
}

/// <summary>Everything about one build except where its rows come from.</summary>
public sealed record RevenueAnalysisBuildInput
{
    public required string LabDisplayName { get; init; }

    /// <summary>Shown on the page, e.g. "Weekly snapshot — week 12.04.2026-12.10.2026 (as of 12/11/2026)".</summary>
    public required string SourceLabel { get; init; }
    public required string SourceShort { get; init; }

    /// <summary>
    /// The page's "today": aging, the as-of date and the future-date cut-off. The weekly build passes
    /// the snapshot date, so building the same week again gives the same figures.
    /// </summary>
    public required DateTime AsOf { get; init; }

    /// <summary>Inclusive date-of-service window; null on both sides (the weekly build) keeps every claim.</summary>
    public DateOnly? DosFrom { get; init; }
    public DateOnly? DosTo { get; init; }

    public int MaxClaims { get; init; } = 600_000;

    public required RevenueAnalysisMasters Masters { get; init; }

    /// <summary>
    /// The week's validated AI Key Insights document, or null (custom builds, and weekly builds without AI):
    /// the page then shows its own computed insights.
    /// </summary>
    public string? AiInsightsJson { get; init; }
}

/// <summary>What a build produced (the page itself went to the output stream).</summary>
public sealed record RevenueAnalysisBuildResult
{
    public int Claims { get; init; }
    public int Lines { get; init; }
    public int DuplicateClaimsSkipped { get; init; }
    public int UnmatchedLinesSkipped { get; init; }

    /// <summary>The DOS range actually present in the data.</summary>
    public DateOnly? DataDosMin { get; init; }
    public DateOnly? DataDosMax { get; init; }

    public long UncompressedBytes { get; init; }
    public List<string> Warnings { get; init; } = [];
}

/// <summary>
/// Builds one Revenue Analysis page: fills <see cref="RevenueAnalysisDataset"/> from a row source and
/// writes the page, gzip-compressed, to the caller's stream. Shared by the admin's on-demand build
/// (<see cref="RevenueAnalysisService"/>, live database or snapshot) and the weekly build in
/// LRN.SnapshotGenerator (snapshot Parquet only). It keeps no state and stores nothing.
/// </summary>
public static class RevenueAnalysisBuilder
{
    /// <summary>Builds from a week's CLAIMLEVEL and LINELEVEL Parquet files.</summary>
    public static Task<RevenueAnalysisBuildResult> BuildFromParquetAsync(
        RevenueAnalysisBuildInput input, byte[] claimParquet, byte[] lineParquet, Stream gzipOutput,
        Action<string>? progress, CancellationToken ct) =>
        BuildAsync(input, async (data, report, token) =>
        {
            report("Reading the Claim Level snapshot…");
            await ParquetTableReader.ReadAllRowsAsync(claimParquet, RaColumns.ClaimLevel, data.BeginClaims, data.AddClaim, token);
            report($"Reading the Line Level snapshot for {data.Claims.Count:N0} claims…");
            await ParquetTableReader.ReadAllRowsAsync(lineParquet, RaColumns.LineLevel, data.BeginLines, data.AddLine, token);
        }, gzipOutput, progress, ct);

    /// <summary>
    /// Builds from any row source: <paramref name="fill"/> calls BeginClaims/AddClaim, then
    /// BeginLines/AddLine, on the dataset it is given.
    /// </summary>
    internal static async Task<RevenueAnalysisBuildResult> BuildAsync(
        RevenueAnalysisBuildInput input,
        Func<RevenueAnalysisDataset, Action<string>, CancellationToken, Task> fill,
        Stream gzipOutput, Action<string>? progress, CancellationToken ct)
    {
        var report = progress ?? (_ => { });
        var data = new RevenueAnalysisDataset(input.DosFrom, input.DosTo, input.MaxClaims);
        data.Warnings.AddRange(input.Masters.Warnings);

        await fill(data, report, ct);

        if (data.Claims.Count == 0)
            throw new InvalidOperationException("No claims fall in this date-of-service window for this source.");

        report($"Writing the dashboard ({data.Claims.Count:N0} claims, {data.Lines.Count:N0} lines)…");
        var ctx = new RevenueAnalysisWriteContext
        {
            LabName = input.LabDisplayName,
            SourceLabel = input.SourceLabel,
            SourceShort = input.SourceShort,
            FileTag = FileTag(input.LabDisplayName),
            GeneratedOn = input.AsOf.Date,
            DenialMaster = input.Masters.Denials,
            NonCollectible = input.Masters.NonCollectible,
            CptDescriptions = input.Masters.CptDescriptions,
            AiInsightsJson = input.AiInsightsJson,
        };

        long uncompressed;
        await using (var gz = new GZipStream(gzipOutput, CompressionLevel.Optimal, leaveOpen: true))
        await using (var counter = new CountingStream(gz))
        {
            await RevenueAnalysisHtmlWriter.WriteAsync(counter, data, ctx, ct);
            uncompressed = counter.BytesWritten;
        }

        var warnings = new List<string>(data.Warnings);
        if (data.DuplicateClaims > 0)
            warnings.Add($"{data.DuplicateClaims:N0} duplicate ClaimID row(s) were skipped (first row kept).");

        int? min = null, max = null;
        foreach (var c in data.Claims)
        {
            if (c.Dos is not { } d) continue;
            if (min is null || d < min) min = d;
            if (max is null || d > max) max = d;
        }

        return new RevenueAnalysisBuildResult
        {
            Claims = data.Claims.Count,
            Lines = data.Lines.Count,
            DuplicateClaimsSkipped = data.DuplicateClaims,
            UnmatchedLinesSkipped = data.UnmatchedLines,
            DataDosMin = min is { } lo ? RaValue.FromDays(lo) : null,
            DataDosMax = max is { } hi ? RaValue.FromDays(hi) : null,
            UncompressedBytes = uncompressed,
            Warnings = warnings,
        };
    }

    /// <summary>The lab's name as a file-name and script-safe tag ("Cove Labs" -> "cove_labs").</summary>
    internal static string FileTag(string labName)
    {
        var tag = new string(labName.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
        while (tag.Contains("__", StringComparison.Ordinal)) tag = tag.Replace("__", "_", StringComparison.Ordinal);
        return tag.Length == 0 ? "lab" : tag;
    }

    /// <summary>Counts the uncompressed bytes written through it.</summary>
    private sealed class CountingStream(Stream inner) : Stream
    {
        public long BytesWritten { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); BytesWritten += count; }
        public override void Write(ReadOnlySpan<byte> buffer) { inner.Write(buffer); BytesWritten += buffer.Length; }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken);
            BytesWritten += buffer.Length;
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
