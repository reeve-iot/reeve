using Microsoft.Extensions.Hosting;

namespace Reeve.Infrastructure.BackendCluster;

internal sealed class BackendSiloHost(
    BackendSiloLauncher launcher,
    BackendClusterGate gate,
    BackendReplicas replicas) : IHostedLifecycleService, IAsyncDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly Lock ending = new();
    private BackendSilo? silo;
    private Task following = Task.CompletedTask;
    private Task? ended;

    public async Task StartingAsync(CancellationToken cancellationToken)
    {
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

    private Task StopSiloAsync()
    {
        lock (ending)
        {
            return silo is { } running ? ended ??= EndAsync(running) : Task.CompletedTask;
        }
    }

    private async Task EndAsync(BackendSilo running)
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        await running.DisposeAsync().ConfigureAwait(false);
        await following.ConfigureAwait(false);
    }
}
