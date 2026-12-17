namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>The weekly Revenue Analysis build, section <c>RevenueAnalysisWeekly</c> in appsettings.json.</summary>
public sealed class RevenueAnalysisWeeklyOptions
{
    public const string SectionName = "RevenueAnalysisWeekly";

    /// <summary>Master switch. Each lab also needs <c>"RevenueAnalysis": { "Enabled": true }</c> in its lab file.</summary>
    public bool Enabled { get; set; }

    /// <summary>How often the snapshot index is checked for weeks without a built page.</summary>
    public int PollMinutes { get; set; } = 15;

    /// <summary>Only snapshot runs whose week ended within this many days are built (raise it once to backfill).</summary>
    public int LookbackDays { get; set; } = 14;

    /// <summary>A week whose build keeps failing is left alone after this many tries, until the service restarts.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>Upper bound on claims per page, as RevenueAnalysis:MaxClaims in the web app.</summary>
    public int MaxClaims { get; set; } = 600_000;

    /// <summary>A build that runs longer is stopped and counted as a failed try.</summary>
    public int BuildTimeoutMinutes { get; set; } = 30;

    /// <summary>
    /// Post to the Teams channel of Notifications:Teams (its WebhookUrl from the vault, as the master file processor's)
    /// when a week's AI insights are partial or missing, and when an admin rebuild fails. Needs
    /// Notifications:Teams:Enabled as well.
    /// </summary>
    public bool TeamsAlerts { get; set; } = true;

    /// <summary>AI Key Insights for the weekly page (steps 5-8 of the spec).</summary>
    public RevenueAnalysisAiOptions AiInsights { get; set; } = new();

    /// <summary>The headless browser that renders the page to read each page's figures.</summary>
    public RevenueAnalysisBrowserOptions Playwright { get; set; } = new();
}

/// <summary><c>RevenueAnalysisWeekly:AiInsights</c>.</summary>
public sealed class RevenueAnalysisAiOptions
{
    /// <summary>Master switch for the AI calls. Each lab also needs <c>"RevenueAnalysis": { "AiInsights": true }</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary>A page snapshot larger than this (JSON characters) has its tables cut to <see cref="MaxTableRows"/>.</summary>
    public int MaxSnapshotChars { get; set; } = 120_000;

    /// <summary>Rows kept per table when a page snapshot is over <see cref="MaxSnapshotChars"/>.</summary>
    public int MaxTableRows { get; set; } = 25;

    /// <summary>Page calls in flight at once for one week (the account summary call follows them).</summary>
    public int MaxParallelCalls { get; set; } = 3;

    /// <summary>
    /// Longest time for one week's insights (reading the page + all calls). Past it the week is stored without AI
    /// insights; the build's own <see cref="RevenueAnalysisWeeklyOptions.BuildTimeoutMinutes"/> is extended by it.
    /// </summary>
    public int TimeoutMinutes { get; set; } = 20;

    /// <summary>
    /// Most tokens (prompt + completion, all labs) the AI calls may use per budget week (Monday 00:00 UTC to the next),
    /// counted from dbo.RevenueInsightRun. Once used up, weeks are built with the pages' own insights until the next
    /// budget week. A lab's run already started finishes (about 10 calls). 0 = no limit.
    /// </summary>
    public long WeeklyTokenBudget { get; set; }
}

/// <summary><c>RevenueAnalysisWeekly:Playwright</c>.</summary>
public sealed class RevenueAnalysisBrowserOptions
{
    /// <summary>
    /// Where Playwright's Chromium is installed (<c>LRN.SnapshotGenerator.exe --install-browser</c> puts it there).
    /// Empty: Playwright's default, %LOCALAPPDATA%\ms-playwright of the account the service runs as.
    /// </summary>
    public string BrowsersPath { get; set; } = "";

    /// <summary>
    /// Empty: Playwright's own Chromium (installed with --install-browser). "msedge" or "chrome": the browser
    /// already installed on the server, with no download.
    /// </summary>
    public string Channel { get; set; } = "";

    /// <summary>Longest wait for the page to open and finish its first render, and for the whole extraction.</summary>
    public int PageTimeoutSeconds { get; set; } = 180;
}
