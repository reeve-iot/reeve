using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Feeds;
using Reeve.Infrastructure.Plugins.Pools.Supervision;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Lifecycle;
using Reeve.PluginPackaging.Declarations;
using Reeve.PluginHost.Protocol.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Envelope;

internal sealed class FeedHandler
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly Lock gate = new();
    private readonly List<(Guid Device, int Sequence)> seen = [];
    private readonly List<(Func<FeedHandler, bool> Condition, TaskCompletionSource Signal)> waiting = [];
    private TaskCompletionSource? held;
    private int arrived;
    private int running;
    private int overlapped;

    public IReadOnlyList<(Guid Device, int Sequence)> Seen
    {
        get
        {
            lock (gate)
            {
                return [.. seen];
            }
        }
    }

    public int Arrived
    {
        get
        {
            lock (gate)
            {
                return arrived;
            }
        }
    }

    public bool Overlapped => Volatile.Read(ref overlapped) > 0;

    public void Hold()
    {
        lock (gate)
        {
            held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Release()
    {
        lock (gate)
        {
            held?.TrySetResult();
        }
    }

    public Task WhenArrived(int count) => When(handler => handler.arrived >= count);

    public Task WhenSeen(Guid device, int sequence) => When(handler => handler.seen.Contains((device, sequence)));

    public Task WhenSeenCount(int count) => When(handler => handler.seen.Count >= count);

    public void Arrive()
    {
        lock (gate)
        {
            arrived++;
            Signal();
        }
    }

    public async Task Handle(DeviceStateSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref running) > 1)
        {
            Interlocked.Increment(ref overlapped);
        }

        try
        {
            Task? hold;
            lock (gate)
            {
                hold = held?.Task;
            }

            if (hold is not null)
            {
                await hold;
            }

            lock (gate)
            {
                seen.Add((snapshot.LogicalDeviceId, JsonDocument.Parse(snapshot.StateJson!).RootElement.GetProperty("n").GetInt32()));
                Signal();
            }
        }
        finally
        {
            Interlocked.Decrement(ref running);
        }
    }

    private Task When(Func<FeedHandler, bool> condition)
    {
        lock (gate)
        {
            if (condition(this))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.Add((condition, signal));
            return signal.Task.WaitAsync(Guard);
        }
    }

    private void Signal()
    {
        foreach (var (condition, signal) in waiting.ToList())
        {
            if (condition(this))
            {
                waiting.Remove((condition, signal));
                signal.TrySetResult();
            }
        }
    }
}

internal sealed class AllTypesFeedScopes() : PooledFeedScopes(NSubstitute.Substitute.For<Reeve.Cluster.IClusterGenerations>(), null!)
{
    public override PluginDeviceTypeScope? Of(string pluginTypeId) => PluginDeviceTypeScope.AllTypes;
}

internal sealed class FeedingInstanceRuntime(FeedHandler handler, TimeProvider clock) : IInstanceRuntime
{
    private readonly Lock gate = new();
    private readonly Dictionary<Guid, PoolStateFeeds> feeds = [];

    public bool SubscribesAtStart { get; set; } = true;

    public int Created
    {
        get
        {
            lock (gate)
            {
                return creations;
            }
        }
    }

    private int creations;

    public Task<PluginTypeDescriptor?> DescribeAsync(InstanceBuild build, string? home, CancellationToken cancellationToken) =>
        Task.FromResult<PluginTypeDescriptor?>(null);

    public Task<InstanceCapabilities> CreateAsync(CreateInstanceRequest spec, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            creations++;
            feeds[spec.InstanceId] = new PoolStateFeeds(spec.InstanceId, clock, NullLogger.Instance);
        }

        return Task.FromResult(new InstanceCapabilities(["input"], new InstanceFacts(null, null, null, null, null, "1.0.0")));
    }

    public Task<PluginHealthReport> StartAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        if (SubscribesAtStart)
        {
            PoolStateFeeds started;
            lock (gate)
            {
                started = feeds[instanceId];
            }

            started.State.Subscribe(handler.Handle);
        }

        return Task.FromResult(new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch));
    }

    public Task<byte[]?> CaptureDrainAsync(Guid instanceId, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);

    public Task RestoreDrainAsync(Guid instanceId, byte[] state, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task DisposeAsync(Guid instanceId, CancellationToken cancellationToken)
    {
        PoolStateFeeds? ended;
        lock (gate)
        {
            feeds.Remove(instanceId, out ended);
        }

        if (ended is not null)
        {
            await ended.DisposeAsync();
        }
    }

    public Task<PluginHealthReport> HealthAsync(Guid instanceId, CancellationToken cancellationToken) =>
        Task.FromResult(new PluginHealthReport(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch));

    public void SubscribeLate(Guid instanceId)
    {
        PoolStateFeeds late;
        lock (gate)
        {
            late = feeds[instanceId];
        }

        late.State.Subscribe(handler.Handle);
    }

    public void Feed(Guid instanceId, FeedDelivery delivery)
    {
        PoolStateFeeds? target;
        lock (gate)
        {
            feeds.TryGetValue(instanceId, out target);
        }

        target?.Deliver(delivery);
        handler.Arrive();
    }
}
