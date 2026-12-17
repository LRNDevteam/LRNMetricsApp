using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LRN.Foundry.Shared;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>
/// The Revenue Analysis Key Insights prompt (docs/dashboard/Revenue Dashboard.md, copied to
/// Prompts\revenue-analysis-insights.md in the output) and its version: the first 16 hex digits of the SHA-256
/// of the text with line endings made LF, so a git checkout's CRLF does not change it.
/// </summary>
public sealed record RevenueInsightPrompt(string Text, string Version, string Path)
{
    public const string RelativePath = @"Prompts\revenue-analysis-insights.md";

    /// <summary>The heading the weekly summary call relies on (prompt Section 9).</summary>
    public const string SummaryModeHeading = "## 9. Account summary mode";

    public static RevenueInsightPrompt Load(string? baseDirectory = null)
    {
        var path = System.IO.Path.Combine(baseDirectory ?? AppContext.BaseDirectory, RelativePath);
        if (!File.Exists(path))
            throw new FileNotFoundException($"The Revenue Analysis insights prompt is missing: {path}. It is copied from docs\\dashboard\\Revenue Dashboard.md at build.", path);

        var text = File.ReadAllText(path, Encoding.UTF8);
        if (!text.Contains(SummaryModeHeading, StringComparison.Ordinal))
            throw new InvalidOperationException($"The prompt at {path} has no \"{SummaryModeHeading}\" section; the account summary call needs it.");

        return new RevenueInsightPrompt(text, VersionOf(text), path);
    }

    public static string VersionOf(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimStart('﻿');
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "sha256:" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }
}

/// <summary>
/// The structured-output schemas (embedded from RevenueAnalysis\Schemas): one page call returns
/// <see cref="Page"/>, the account summary call returns <see cref="Summary"/>. Both are checked against the
/// strict-mode subset when loaded.
/// </summary>
public static class RevenueInsightSchemas
{
    public const string PageResource = "RevenueAnalysis.Schemas.revenue-insights-page.schema.json";
    public const string SummaryResource = "RevenueAnalysis.Schemas.revenue-insights-summary.schema.json";

    private static readonly Lazy<FoundryJsonSchema> PageSchema = new(() => FoundryJsonSchema.Parse("revenue_insights_page", Read(PageResource)));
    private static readonly Lazy<FoundryJsonSchema> SummarySchema = new(() => FoundryJsonSchema.Parse("revenue_insights_summary", Read(SummaryResource)));

    public static FoundryJsonSchema Page => PageSchema.Value;

    public static FoundryJsonSchema Summary => SummarySchema.Value;

    internal static string Read(string logicalName)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(logicalName)
                           ?? throw new InvalidOperationException($"Embedded resource '{logicalName}' is missing from LRN.SnapshotGenerator.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
