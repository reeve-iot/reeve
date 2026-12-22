using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Application.Bootstrap;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed partial class BackendSiloHost(
    BackendSiloLauncher launcher,
    BackendClusterGate gate,
    BackendReplicas replicas,
    ISafeModeState safeMode,
    ILogger<BackendSiloHost> logger) : IHostedLifecycleService, IAsyncDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private BackendSilo? silo;
    private Task following = Task.CompletedTask;

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
        if (safeMode.IsActive)
        {
            LogSafeMode(logger);
            return;
        }

        silo = await launcher.LaunchAsync(cancellationToken).ConfigureAwait(false);
        following = replicas.FollowAsync(silo.Address, silo.Membership, stopping.Token);
        gate.Open(silo.Grains);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => StopSiloAsync();

    public async ValueTask DisposeAsync()
    {
        await StopSiloAsync().ConfigureAwait(false);
        stopping.Dispose();
    }

    private async Task StopSiloAsync()
    {
        if (Interlocked.Exchange(ref silo, null) is not { } running)
        {
            return;
        }

        await stopping.CancelAsync().ConfigureAwait(false);
        await running.DisposeAsync().ConfigureAwait(false);
        await following.ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica runs in safe mode and starts no silo of the backend cluster.")]
    private static partial void LogSafeMode(ILogger logger);
}
