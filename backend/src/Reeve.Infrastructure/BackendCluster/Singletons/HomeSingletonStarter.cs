using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Reeve.Application.Workflows;

namespace Reeve.Infrastructure.BackendCluster.Singletons;

internal sealed partial class HomeSingletonStarter(
    IEnumerable<HomeSingleton> singletons,
    IBackendCluster cluster,
    IBackendReplicas replicas,
    TimeProvider time,
    ILogger<HomeSingletonStarter> logger) : BackgroundService
{
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    private readonly IReadOnlyCollection<HomeSingleton> registered = singletons.ToList();

    private readonly Channel<bool> changes = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IGrainFactory grains;
        try
        {
            grains = cluster.Grains;
        }
        catch (WorkflowHostStartingException)
        {
            LogNoSilo(logger);
            return;
        }

        replicas.Changed += OnReplicasChanged;
        try
        {
            var due = registered;
            while (true)
            {
                var failed = await EnsureRunningAsync(grains, due, stoppingToken).ConfigureAwait(false);
                due = await ReplicasChangedWithinAsync(failed.Count == 0 ? Timeout.InfiniteTimeSpan : RetryDelay, stoppingToken).ConfigureAwait(false)
                    ? registered
                    : failed;
            }
        }
        finally
        {
            replicas.Changed -= OnReplicasChanged;
        }
    }

    private void OnReplicasChanged() => changes.Writer.TryWrite(true);

    private async Task<IReadOnlyCollection<HomeSingleton>> EnsureRunningAsync(
        IGrainFactory grains, IReadOnlyCollection<HomeSingleton> due, CancellationToken stoppingToken)
    {
        var running = await Task.WhenAll(due.Select(singleton => EnsureRunningAsync(grains, singleton, stoppingToken))).ConfigureAwait(false);
        return due.Where((_, index) => !running[index]).ToList();
    }

    private async Task<bool> EnsureRunningAsync(IGrainFactory grains, HomeSingleton singleton, CancellationToken stoppingToken)
    {
        try
        {
            await singleton.Find(grains).EnsureRunning().WaitAsync(stoppingToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            LogNotRunning(logger, exception, singleton.Name, RetryDelay.TotalSeconds);
            return false;
        }
    }

    private async Task<bool> ReplicasChangedWithinAsync(TimeSpan wait, CancellationToken stoppingToken)
    {
        using var elapsed = new CancellationTokenSource(wait, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(elapsed.Token, stoppingToken);
        try
        {
            return await changes.Reader.ReadAsync(either.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            return false;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "This replica has no silo in the backend cluster and starts no home singleton.")]
    private static partial void LogNoSilo(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The home singleton {Singleton} could not be reached and is tried again in {Seconds} s.")]
    private static partial void LogNotRunning(ILogger logger, Exception exception, string singleton, double seconds);
}
