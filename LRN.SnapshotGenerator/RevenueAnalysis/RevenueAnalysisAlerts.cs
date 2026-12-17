using LRN.MasterFileProcessorWorker.Notifications;
using Microsoft.Extensions.Options;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>
/// Teams messages of the weekly Revenue Analysis build (RevenueAnalysisWeekly:TeamsAlerts, and Notifications:Teams with
/// its webhook from the vault): a week whose AI Key Insights are partial or missing, a rebuild that failed. Messages
/// carry lab, week, run and outcome kinds only, never figures or model text. Sending never fails the build.
/// </summary>
public sealed class RevenueAnalysisAlerts
{
    private readonly ITeamsNotifier? _teams;
    private readonly bool _enabled;
    private readonly ILogger _logger;

    public RevenueAnalysisAlerts(IOptions<RevenueAnalysisWeeklyOptions> options, ILogger<RevenueAnalysisAlerts> logger, ITeamsNotifier? teams = null)
        : this(teams, options.Value.TeamsAlerts, logger)
    {
    }

    internal RevenueAnalysisAlerts(ITeamsNotifier? teams, bool enabled, ILogger logger)
    {
        _teams = teams;
        _enabled = enabled;
        _logger = logger;
    }

    /// <summary>After a week was built for a lab with AI insights on: says so when they are not all there.</summary>
    public Task InsightsAsync(string labKey, string weekFolder, string runId, string status, string? note, bool rebuild, CancellationToken ct)
    {
        if (status == "ok") return Task.CompletedTask;
        var what = status == "partial" ? "some pages show the standard insights" : "every page shows the standard insights";
        return SendAsync(
            $"Revenue Analysis {labKey}: AI Key Insights {status} for week {weekFolder}",
            $"The {(rebuild ? "rebuilt" : "weekly")} dashboard of {labKey}, week {weekFolder} (run {runId}), was stored, but {what}.\n\n"
            + $"Why: {note ?? "not recorded"}.\n\nAn admin can rebuild the week from LRN Metrics → Revenue Analysis (Rebuild + new AI).",
            ct);
    }

    /// <summary>An admin rebuild that did not happen (failed every try, or could not be done).</summary>
    public Task RebuildAsync(string labName, string? weekFolder, long snapshotRunId, string status, string message, CancellationToken ct) =>
        SendAsync(
            $"Revenue Analysis {labName}: rebuild {status.ToLowerInvariant()}",
            $"The requested rebuild of {labName}{(weekFolder is null ? "" : ", week " + weekFolder)} (snapshot run {snapshotRunId}) was {status.ToLowerInvariant()}: "
            + $"{message}\n\nThe week's previous dashboard is still in place.",
            ct);

    private async Task SendAsync(string title, string message, CancellationToken ct)
    {
        if (!_enabled || _teams is null) return;
        try
        {
            await _teams.SendAsync(new TeamsNotification { Title = title, Message = message }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Revenue Analysis: the Teams message \"{Title}\" could not be sent.", title);
        }
    }
}
