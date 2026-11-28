using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

internal sealed class ScriptedRowStore : IPluginInstanceRowStore
{
    internal static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);
    private readonly Channel<HeldRead> _reads = Channel.CreateUnbounded<HeldRead>();
    private int _count;
    internal bool Cooperative { get; set; } = true;
    internal int Reads => Volatile.Read(ref _count);
    internal ConcurrentDictionary<Guid, PluginInstanceRow> Rows { get; } = new();
    internal IReadOnlyList<(Guid Id, string PluginTypeId)> EnabledRows { get; set; } = [];

    public Task<IReadOnlyList<(Guid Id, string PluginTypeId)>> LoadEnabledAsync(CancellationToken ct)
        => Task.FromResult(EnabledRows);

    internal Task<IReadOnlyDictionary<Guid, PluginInstanceRow>> LoadAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<Guid, PluginInstanceRow>>(Rows.Where(pair => ids.Contains(pair.Key)).ToDictionary());

    public Task<PluginInstanceRow?> LoadForStartAsync(Guid id, Reeve.Cluster.IGeneration? generation, CancellationToken ct)
    {
        var held = new HeldRead(id, ct);
        Interlocked.Increment(ref _count);
        _reads.Writer.TryWrite(held);
        if (Cooperative)
            ct.Register(() => held.Result.TrySetCanceled(ct));
        return held.Result.Task;
    }

    internal Task<HeldRead> NextReadAsync() => _reads.Reader.ReadAsync().AsTask().WaitAsync(Guard);

    internal sealed class HeldRead(Guid id, CancellationToken token)
    {
        internal Guid Id { get; } = id;
        internal CancellationToken Token { get; } = token;
        internal TaskCompletionSource<PluginInstanceRow?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Release(PluginInstanceRow? row) => Result.TrySetResult(row);
        internal void Fail(Exception exception) => Result.TrySetException(exception);
    }
}

internal sealed class BlockingPlugin : IReevePlugin
{
    internal TaskCompletionSource StopEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ReleaseStop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal CancellationToken StopToken { get; private set; }
    internal int Stops;
    internal int Disposes;
    internal bool DisposeThrows { get; init; }
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        StopToken = cancellationToken;
        Interlocked.Increment(ref Stops);
        StopEntered.TrySetResult();
        await ReleaseStop.Task;
    }
    public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref Disposes);
        Disposed.TrySetResult();
        return DisposeThrows ? ValueTask.FromException(new InvalidOperationException("dispose failed")) : ValueTask.CompletedTask;
    }
}

internal static class RowPass
{
    internal static async Task<PluginInstanceRowOutcome> RunAsync(
        PluginInstanceManager manager, IPluginInstanceRowReconciler reconciler,
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlyDictionary<Guid, PluginInstanceRow>>> load,
        CancellationToken ct = default)
    {
        IRunningPluginInstances instances = manager;
        var ids = instances.PendingStarts().Concat(instances.RunningRevisions().Select(revision => revision.InstanceId))
            .Concat(instances.FaultedNotRunning()).Distinct().ToList();
        var stored = await load(ids, ct).ConfigureAwait(false);
        var readSeq = instances.NextReadSequence();
        var state = Reeve.Infrastructure.Plugins.Cluster.PluginInstanceState.Build(
            stored.Select(pair => (pair.Key, pair.Value.PluginTypeId, pair.Value.IsEnabled, pair.Value.ConfigRevision)), null);
        return await reconciler.ReconcileFromStateAsync(state, readSeq, _ => true, ct).ConfigureAwait(false);
    }
}

internal static class LaneHarness
{
    internal static void RegisterRunning(PluginInstanceManager manager, Guid id, IReevePlugin plugin, long revision)
    {
        var field = typeof(PluginInstanceManager).GetField("runningPlugins", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var entries = (ConcurrentDictionary<Guid, (IReevePlugin, InfrastructureDeviceEventSink, string, PluginLoadContext?, string, IPluginFactory, IPluginHostServices, long)>)field.GetValue(manager)!;
        entries[id] = (plugin, CreateSink(id), "lazy-dependency", null, string.Empty,
            Substitute.For<IPluginFactory>(), Substitute.For<IPluginHostServices>(), 1);
        var revisions = (ConcurrentDictionary<Guid, Reeve.Infrastructure.Plugins.RunningInstanceRevision>)typeof(PluginInstanceManager)
            .GetField("instanceRevisions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        revisions[id] = new(id, 1, revision);
    }

    private static InfrastructureDeviceEventSink CreateSink(Guid id)
    {
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var scope = Substitute.For<IServiceScope>();
        var services = Substitute.For<IServiceProvider>();
        var clock = Substitute.For<ISystemClock>();
        services.GetService(typeof(DeviceIngestViewCache)).Returns(IngestViewCaching.Standalone(clock));
        services.GetService(typeof(Reeve.Application.Devices.ModelChanges.IDeviceModelGate)).Returns(Substitute.For<Reeve.Application.Devices.ModelChanges.IDeviceModelGate>());
        scope.ServiceProvider.Returns(services);
        scopeFactory.CreateScope().Returns(scope);
        return new InfrastructureDeviceEventSink(id, scopeFactory, IngestViewCaching.Standalone(clock),
            (InfrastructureDeviceStateFeed)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(InfrastructureDeviceStateFeed)),
            (InfrastructureTypedDeviceStateFeed)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(InfrastructureTypedDeviceStateFeed)),
            (InfrastructureDeviceEventFeed)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(InfrastructureDeviceEventFeed)),
            clock, Microsoft.Extensions.Logging.Abstractions.NullLogger<InfrastructureDeviceEventSink>.Instance, "test-plugin");
    }
}
