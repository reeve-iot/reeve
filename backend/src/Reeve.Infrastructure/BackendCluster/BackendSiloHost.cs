using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed partial class BackendSiloHost(
    BackendSiloLauncher launcher,
    BackendClusterGate gate,
    BackendReplicas replicas,
    IEnumerable<IAfterSiloStop> afterSiloStop,
    ILogger<BackendSiloHost> logger) : IHostedLifecycleService, IAsyncDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly Lock stopGate = new();
    private BackendSilo? silo;
    private Task following = Task.CompletedTask;
    private Task? drain;
    private Task? stop;

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        silo = await launcher.LaunchAsync(cancellationToken).ConfigureAwait(false);
        following = replicas.FollowAsync(silo.Address, silo.Membership, stopping.Token);
        gate.Open(silo.Grains);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        lock (stopGate)
        {
            return drain ??= silo?.DrainAsync(cancellationToken) ?? Task.CompletedTask;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => StopSiloAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await StopSiloAsync(CancellationToken.None).ConfigureAwait(false);
        stopping.Dispose();
    }

    private Task StopSiloAsync(CancellationToken cancellationToken)
    {
        lock (stopGate)
        {
            return stop ??= StopOnceAsync(cancellationToken);
        }
    }

    private async Task StopOnceAsync(CancellationToken cancellationToken)
    {
        if (silo is null)
        {
            return;
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(BackendSilo.StopBudget);
        await silo.StopAsync(cancellationToken).ConfigureAwait(false);
        await following.ConfigureAwait(false);
        foreach (var work in afterSiloStop)
        {
            try
            {
                await work.AfterSiloStopAsync(budget.Token).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                LogAfterStopFailed(logger, exception);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The work that follows the stop of the Orleans silo failed.")]
    private static partial void LogAfterStopFailed(ILogger logger, Exception exception);
}
