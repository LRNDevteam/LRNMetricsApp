using Microsoft.Extensions.Options;

namespace LRN.SnapshotGenerator.CashForecast;

/// <summary>Runs <see cref="CashForecastWeeklyService.PollAsync"/> every CashForecastWeekly:PollMinutes.</summary>
public sealed class CashForecastWeeklyWorker : BackgroundService
{
    private readonly CashForecastWeeklyService _service;
    private readonly CashForecastWeeklyOptions _options;
    private readonly ILogger<CashForecastWeeklyWorker> _logger;

    public CashForecastWeeklyWorker(CashForecastWeeklyService service, IOptions<CashForecastWeeklyOptions> options,
        ILogger<CashForecastWeeklyWorker> logger)
    {
        _service = service;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Cash Forecast weekly build is disabled (CashForecastWeekly:Enabled = false).");
            return;
        }

        // Let the report snapshot and Revenue Analysis workers start first; nothing is waiting on this.
        try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); }
        catch (OperationCanceledException) { return; }

        _logger.LogInformation("Cash Forecast weekly build: checking the enabled labs every {Minutes} minute(s).", _options.PollMinutes);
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
                    _logger.LogError(ex, "Cash Forecast weekly poll failed.");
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
