using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Reeve.Infrastructure.Plugins.Runtime;

namespace Reeve.Infrastructure.Workloads.PluginRoll;

public interface IPluginRollFenceCheck
{
    Task CheckBeforeFenceAsync(CancellationToken ct);

    bool StoppingInsideTurn { get; }
}

public sealed class PluginRollMonotonicClock(TimeProvider provider)
{
    public long GetTimestamp() => provider.GetTimestamp();

    public TimeSpan GetElapsedTime(long startingTimestamp) => provider.GetElapsedTime(startingTimestamp);

    public Task Delay(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, provider, ct);
}

internal sealed class PluginRollFenceCheck(
    IHostApplicationLifetime lifetime,
    IPluginRollTurns turns,
    IOptions<PluginRollOptions> options,
    PluginRollMonotonicClock clock) : IPluginRollFenceCheck
{
    private bool Stopping => lifetime.ApplicationStopping.IsCancellationRequested;

    public bool StoppingInsideTurn => LiveTurn() is not null && Stopping;

    public async Task CheckBeforeFenceAsync(CancellationToken ct)
    {
        var turn = LiveTurn();
        if (turn is null)
        {
            return;
        }

        if (Stopping)
        {
            throw new PluginRollTurnRefusedException(RefusalKind.Stopping);
        }

        var sent = clock.GetTimestamp();
        RenewResult renewed;
        try
        {
            renewed = await turns.RenewAsync(turn.PluginTypeId, turn.IntentId, turn.TurnId, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            renewed = RenewResult.LeaseLost;
        }

        switch (renewed)
        {
            case RenewResult.BudgetSpent:
                throw new PluginRollTurnRefusedException(RefusalKind.BudgetSpent);
            case RenewResult.LeaseLost:
                throw new PluginRollTurnRefusedException(RefusalKind.LeaseLost);
        }

        var lease = options.Value.TurnLease;
        if (clock.GetElapsedTime(sent) >= lease - (lease / 3))
        {
            throw new PluginRollTurnRefusedException(RefusalKind.LeaseLost);
        }
    }

    private static PluginRollTurnHandle? LiveTurn() => PluginRollAmbientTurn.Current is { Finished: false } turn ? turn : null;
}
