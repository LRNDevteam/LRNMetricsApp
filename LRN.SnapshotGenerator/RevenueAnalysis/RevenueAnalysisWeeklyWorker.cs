using Microsoft.Extensions.Options;

namespace LRN.SnapshotGenerator.RevenueAnalysis;

/// <summary>Runs <see cref="RevenueAnalysisWeeklyService.PollAsync"/> every RevenueAnalysisWeekly:PollMinutes.</summary>
public sealed class RevenueAnalysisWeeklyWorker : BackgroundService
{
    private readonly RevenueAnalysisWeeklyService _service;
    private readonly RevenueAnalysisWeeklyOptions _options;
    private readonly ILogger<RevenueAnalysisWeeklyWorker> _logger;

    public RevenueAnalysisWeeklyWorker(RevenueAnalysisWeeklyService service, IOptions<RevenueAnalysisWeeklyOptions> options,
        ILogger<RevenueAnalysisWeeklyWorker> logger)
    {
        _service = service;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Revenue Analysis weekly build is disabled (RevenueAnalysisWeekly:Enabled = false).");
            return;
        }

        // Let the report snapshot worker start first; a build is heavy and nothing is waiting on it.
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
        catch (OperationCanceledException) { return; }

        _logger.LogInformation("Revenue Analysis weekly build: checking the snapshot index every {Minutes} minute(s).", _options.PollMinutes);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(1, _options.PollMinutes)));
        try
        {
            do
            {
                try
                {
                    await _service.PollAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // LRNMaster or storage unreachable: log and try again next poll.
                    _logger.LogError(ex, "Revenue Analysis weekly poll failed.");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }
}
