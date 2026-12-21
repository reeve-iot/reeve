using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.Plugins.Pools.Clients;

public sealed partial class PoolClientView(string poolId, TimeProvider clock, ILogger logger)
{
    private readonly Lock gate = new();

    private PoolRows rows = new PoolRows.Unread();

    private PoolLink link = new PoolLink.Connecting();

    private string? refusal;

    private PoolBuildSpread spread = new PoolBuildSpread.Uniform();

    private PoolClientState state = new PoolClientState.Connecting();

    private DateTimeOffset since = clock.GetUtcNow();

    private CancellationTokenSource? connection;

    public PoolClientStatus Status
    {
        get
        {
            lock (gate)
            {
                return new PoolClientStatus(state, since);
            }
        }
    }

    public event Action? BecameConnected;

    public CancellationToken Lost
    {
        get
        {
            lock (gate)
            {
                return connection?.Token ?? new CancellationToken(true);
            }
        }
    }

    public void SetRows(PoolRows next) => Update(() =>
    {
        refusal = GatewaysOf(rows).SetEquals(GatewaysOf(next)) ? refusal : null;
        rows = next;
    });

    public void SetLink(PoolLink next) => Update(() => link = next);

    public void SetRefusal(string? next) => Update(() => refusal = next);

    private static HashSet<string> GatewaysOf(PoolRows rows) =>
        rows is PoolRows.Gateways gateways ? [.. gateways.Items.Select(gateway => gateway.Display)] : [];

    private void Update(Action change)
    {
        CancellationTokenSource? ended = null;
        var connected = false;
        lock (gate)
        {
            change();
            var previous = state;
            var before = spread;
            spread = PoolBuildSpread.Of(rows, spread, clock.GetUtcNow());
            var next = PoolClientState.Of(rows, link, refusal, spread);
            since = next.GetType() == previous.GetType() ? since : clock.GetUtcNow();
            state = next;
            Report(previous, next, before, spread);
            (ended, connected) = Track(next is PoolClientState.Connected);
        }

        ended?.Cancel();
        ended?.Dispose();
        if (connected)
        {
            BecameConnected?.Invoke();
        }
    }

    private (CancellationTokenSource? Ended, bool Connected) Track(bool isConnected)
    {
        if (isConnected == (connection is not null))
        {
            return (null, false);
        }

        var ended = connection;
        connection = isConnected ? new CancellationTokenSource() : null;
        return (ended, isConnected);
    }

    private void Report(PoolClientState previous, PoolClientState next, PoolBuildSpread before, PoolBuildSpread after)
    {
        switch (next, after)
        {
            case (PoolClientState.Connected, _) when previous.Fault is not null && previous is not PoolClientState.Connected:
                LogRecovered(logger, poolId);
                break;
            case (not PoolClientState.Connected, _) when next.Fault is not null && next.Fault != previous.Fault:
                LogFault(logger, poolId, next.Describe());
                break;
        }

        switch (before, after)
        {
            case (not PoolBuildSpread.LastingMismatch, PoolBuildSpread.LastingMismatch lasting):
                LogMismatch(logger, poolId, lasting.Difference.Actual, lasting.Difference.Expected, PoolBuildSpread.LastingAfter.TotalMinutes);
                break;
            case (PoolBuildSpread.LastingMismatch, not PoolBuildSpread.LastingMismatch) when next is PoolClientState.Connected:
                LogBuildsAgree(logger, poolId);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The client of the pool {PoolId} is not connected: {Reason}.")]
    private static partial void LogFault(ILogger logger, string poolId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "The client of the pool {PoolId} is connected again.")]
    private static partial void LogRecovered(ILogger logger, string poolId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The pool {PoolId} runs build {Actual} beside this backend's build {Expected} for more than {Minutes} minutes.")]
    private static partial void LogMismatch(ILogger logger, string poolId, string actual, string expected, double minutes);

    [LoggerMessage(Level = LogLevel.Information, Message = "The pool {PoolId} runs the build of this backend again.")]
    private static partial void LogBuildsAgree(ILogger logger, string poolId);
}
