using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

internal sealed class PluginRollTurnDrain(
    PluginRollTurnsInFlight inFlight,
    IOptions<PluginRollOptions> options,
    PluginRollMonotonicClock clock,
    ILogger<PluginRollTurnDrain> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (inFlight.Count == 0)
        {
            return;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var drained = clock.Delay(options.Value.TurnDrain, budget.Token);
        while (inFlight.Count > 0)
        {
            if (await Task.WhenAny(inFlight.WhenEmpty, drained).ConfigureAwait(false) == drained)
            {
                logger.LogWarning(
                    "Plugin roll: stopping with {Count} turn(s) unreleased after {Seconds} s; each leaves a halt to retry.",
                    inFlight.Count, options.Value.TurnDrainSeconds);
                return;
            }
        }

        await budget.CancelAsync().ConfigureAwait(false);
    }
}
