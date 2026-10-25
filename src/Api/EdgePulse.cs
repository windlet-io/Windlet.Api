using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Api;

/// <summary>
/// This host's pulse on the readings exchange, every <see cref="AppSettings.EdgePulseSeconds"/>: the edge is up and takes
/// readings. market-pm counts a node's silence only while the pulse is fresh. A pulse that cannot be sent is logged once when
/// the pulses stop and once when they are back, never once a tick.
/// </summary>
public sealed class EdgePulse(IReadingsBus bus, AppSettings settings, TimeProvider clock, ILogger<EdgePulse> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, settings.EdgePulseSeconds)), clock);
        var failing = false;
        try
        {
            do
            {
                try
                {
                    await bus.PublishPulseAsync(clock.GetUtcNow().UtcDateTime);
                    if (failing) logger.LogInformation("The edge's pulse reaches '{Exchange}' again", settings.ReadingsExchange);
                    failing = false;
                }
                catch (Exception) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (!failing) logger.LogError("The edge's pulse could not reach '{Exchange}': {Reason}", settings.ReadingsExchange, ex.GetBaseException().Message);
                    failing = true;
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
