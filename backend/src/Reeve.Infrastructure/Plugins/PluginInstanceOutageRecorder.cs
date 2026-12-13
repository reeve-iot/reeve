using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.Gateway;

namespace Reeve.Infrastructure.Plugins;

public interface IPluginInstanceOutageDrain
{
    Task WhenAppliedAsync(CancellationToken cancellationToken);
}

public interface IPoolLossOutage
{
    void NotePoolLost(Guid instanceId);
}

public sealed partial class PluginInstanceOutageRecorder : BackgroundService, IPluginInstanceOutageDrain, IPoolLossOutage
{
    private readonly Channel<Change> _changes =
        Channel.CreateUnbounded<Change>(new UnboundedChannelOptions { SingleReader = true });
    private readonly IServiceScopeFactory _scopes;
    private readonly bool _clustered;
    private readonly PluginRegistry _registry;
    private readonly IPoolHostRule _poolHostRule;
    private readonly ILogger<PluginInstanceOutageRecorder> _logger;

    public PluginInstanceOutageRecorder(
        PluginRuntimeRecords records,
        IServiceScopeFactory scopes,
        IOwnershipCoordinationMode coordination,
        PluginRegistry registry,
        IPoolHostRule poolHostRule,
        ILogger<PluginInstanceOutageRecorder> logger)
    {
        _scopes = scopes;
        _clustered = coordination.IsClustered;
        _registry = registry;
        _poolHostRule = poolHostRule;
        _logger = logger;
        records.InstanceStatusChanged += record =>
        {
            if (record.Status is InstanceStatus.Running or InstanceStatus.Faulted)
                _changes.Writer.TryWrite(new Change(record.InstanceId, record.Status, null, record.PluginTypeId, record.Version, false));
        };
        records.InstanceStopCompleted += instanceId => _changes.Writer.TryWrite(new Change(instanceId, InstanceStatus.Stopped, null, string.Empty, null, false));
    }

    public void NotePoolLost(Guid instanceId) =>
        _changes.Writer.TryWrite(new Change(instanceId, InstanceStatus.Faulted, null, string.Empty, null, true));

    public Task WhenAppliedAsync(CancellationToken cancellationToken)
    {
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _changes.Writer.TryWrite(new Change(Guid.Empty, default, drained, string.Empty, null, false))
            ? drained.Task.WaitAsync(cancellationToken)
            : Task.CompletedTask;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => RunAsync(stoppingToken);

    internal async Task RunAsync(CancellationToken stoppingToken)
    {
        await foreach (var change in _changes.Reader.ReadAllAsync(stoppingToken))
        {
            if (change.Drained is not null)
            {
                change.Drained.TrySetResult();
                continue;
            }

            try
            {
                await ApplyAsync(change, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Recording the {Status} of plugin instance {InstanceId} on its sources failed.", change.Status, change.InstanceId);
            }
        }
    }

    private readonly record struct Change(
        Guid InstanceId, InstanceStatus Status, TaskCompletionSource? Drained, string PluginTypeId, string? Version, bool PoolLost);

    private async Task ApplyAsync(Change change, CancellationToken cancellationToken)
    {
        var (instanceId, status, _, _, _, _) = change;
        using var scope = _scopes.CreateScope();
        var outage = scope.ServiceProvider.GetRequiredService<IPluginInstanceOutage>();
        switch (status)
        {
            case InstanceStatus.Running:
                await LiftOnStartAsync(outage, scope.ServiceProvider.GetRequiredService<IAdapterSessionPresence>(), change, cancellationToken);
                break;
            case InstanceStatus.Faulted when RecordsFault(change):
                await outage.RecordAsync(instanceId, cancellationToken);
                break;
            case InstanceStatus.Stopped:
                await outage.RecordIfDisabledAsync(instanceId, cancellationToken);
                break;
        }
    }

    private bool RecordsFault(Change change) =>
        !_clustered || change.PoolLost || _poolHostRule.SingleCopyFor(_registry.Find(change.PluginTypeId));

    private async Task LiftOnStartAsync(
        IPluginInstanceOutage outage, IAdapterSessionPresence presence, Change change, CancellationToken cancellationToken)
    {
        var reading = await presence.ReadAsync(change.InstanceId, cancellationToken);
        if (reading == AdapterSessionReading.NotSessionInstance
            || (reading == AdapterSessionReading.Unknown
                && await presence.DeclaresSessionAsync(change.PluginTypeId, change.Version, cancellationToken) == false))
        {
            await outage.LiftAsync(change.InstanceId, cancellationToken);
            return;
        }

        if (reading == AdapterSessionReading.Present
            && await presence.LatestConnectedAtAsync(change.InstanceId, cancellationToken) is { } connectedAtUtc)
        {
            await outage.LiftSeenSinceAsync(change.InstanceId, connectedAtUtc, cancellationToken);
            return;
        }

        LogStartedWithoutConfirmedSession(_logger, change.InstanceId, reading);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plugin instance {InstanceId} started without a confirmed adapter session ({Reading}); its Offline sources stay until the driver reports.")]
    private static partial void LogStartedWithoutConfirmedSession(ILogger logger, Guid instanceId, AdapterSessionReading reading);
}
