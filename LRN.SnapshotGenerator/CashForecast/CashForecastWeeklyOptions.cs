namespace LRN.SnapshotGenerator.CashForecast;

/// <summary>The weekly Cash Forecast workbook (plan Part 13), section <c>CashForecastWeekly</c> in appsettings.json.</summary>
public sealed class CashForecastWeeklyOptions
{
    public const string SectionName = "CashForecastWeekly";

    /// <summary>
    /// Master switch. A lab is built when it also has <c>EnableCashForecast</c> in its LRN Metrics lab config and its
    /// Cash Forecast mapping is marked ready (Master Values &gt; Cash Forecast Mapping), and has a file in the Labs folder
    /// (for its LabId).
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>How often each enabled lab's loaded RunId is checked against the snapshot index.</summary>
    public int PollMinutes { get; set; } = 30;

    /// <summary>A week whose build keeps failing is left alone after this many tries, until the service restarts.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>A build (reading the lab and running the forecast, back-test and performance) that runs longer is stopped and counted as a failed try.</summary>
    public int BuildTimeoutMinutes { get; set; } = 30;

    /// <summary>ReportsWorkflowTracker.ReportName of the weekly build's status (a dbo.ReportTypeMaster row); empty = no tracker row.</summary>
    public string TrackerReportName { get; set; } = "Cash Forecast";
}
