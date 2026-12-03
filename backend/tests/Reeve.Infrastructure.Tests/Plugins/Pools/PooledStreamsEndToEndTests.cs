using System.Security.Cryptography;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Feeds;
using Reeve.Infrastructure.Plugins.Pools.Pooled.Storage;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Feeds;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools;

public sealed class PooledStreamsEndToEndTests : PooledManagerTestBase, IAsyncLifetime
{
    private const string FixtureTypeId = "pool-fixture";
    private const string ObjectKey = "streams/object.bin";
    private const int PatternBytes = 1024 * 1024;

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    private readonly CapturingPoolLauncher launcher = new();
    private readonly PooledHandles handles = new(TimeProvider.System, NullLogger<PooledHandles>.Instance);
    private readonly PoolHostFakes host = PoolHostFakes.Create();
    private readonly InMemoryObjectStorage storage = new();
    private readonly List<ProbeFile> probes = [];
    private readonly List<PoolLossRecovery> recoveries = [];
    private DeviceFeeds? deviceFeeds;
    private PooledInstances instances = null!;
    private DefaultPoolSupervisor supervisor = null!;
    private PluginInstanceManager manager = null!;

    public async ValueTask InitializeAsync()
    {
        instances = new PooledInstances([handles], NullLogger<PooledInstances>.Instance);
        var endpoints = new HostEndpoints(instances, NullLogger<HostEndpoints>.Instance);
        var pool = new DefaultPoolOptions
        {
            HostPath = Path.Combine(AppContext.BaseDirectory, "Reeve.PluginHost.dll"),
            RestartDelay = TimeSpan.FromMilliseconds(100),
        };
        supervisor = new DefaultPoolSupervisor(
            launcher,
            Options.Create(new PluginPoolsOptions { Default = pool }),
            TimeProvider.System,
            NullLoggerFactory.Instance,
            [new BaselineHostEndpoints(endpoints), new StorageHostEndpoints(endpoints, handles), FeedEndpoints(endpoints)],
            new TestHostApplicationLifetime());
        var types = new PooledPluginTypes(
            StoredFixtureDescriptor(),
            supervisor,
            new PoolCalls(() => supervisor),
            instances,
            TimeProvider.System,
            Options.Create(new PluginPoolsOptions { Default = { Types = [FixtureTypeId] } }),
            PooledEgressParts.WithoutGates);
        manager = NewManager(pooledTypes: types);
        HostServicesAre(host.Host);
        InstallPoolFixture();
        await supervisor.StartAsync(CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var recovery in recoveries)
            {
                await Guarded(recovery.StopAsync(CancellationToken.None), "the loss recovery to stop");
            }

            await Guarded(manager.StopAllAsync(CancellationToken.None), "the manager to stop every instance");
            await Guarded(supervisor.StopAsync(CancellationToken.None), "the supervisor to stop the pool process");
        }
        finally
        {
            await launcher.KillAllAndWaitAsync();
            supervisor.Dispose();
            await handles.DisposeAsync();
            foreach (var recovery in recoveries)
            {
                recovery.Dispose();
            }

            deviceFeeds?.Dispose();
            foreach (var probe in probes)
            {
                probe.Dispose();
            }
        }
    }

    private FeedHostEndpoints FeedEndpoints(HostEndpoints endpoints) =>
        new(endpoints, handles, new PoolCalls(() => supervisor), TimeProvider.System, NullLogger<FeedHostEndpoints>.Instance);

    private static async Task Guarded(Task waited, string waitedFor)
    {
        try
        {
            await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
        }
    }

    private static async Task<T> Guarded<T>(Task<T> waited, string waitedFor)
    {
        try
        {
            return await waited.WaitAsync(HangGuard);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"The end-to-end rig waited {HangGuard.TotalSeconds:0} s for {waitedFor}.");
        }
    }

    private static byte[] Pattern(int length) =>
        Enumerable.Range(0, length).Select(index => (byte)((index * 31) + 7)).ToArray();

    private void StorageIsGranted()
    {
        var access = Substitute.For<IObjectStorageAccess>();
        access.Storage.Returns(storage);
        host.Host.TryGet<IObjectStorageAccess>().Returns(access);
        host.Host.Has<IObjectStorageAccess>().Returns(true);
    }

    private DeviceFeeds DeviceReadIsGranted(PluginDeviceTypeScope? scope = null)
    {
        var feeds = new DeviceFeeds(_instanceId, scope ?? PluginDeviceTypeScope.AllTypes);
        var access = Substitute.For<IDeviceReadAccess>();
        access.StateFeed.Returns(feeds.ScopedState);
        access.TypedStateFeed.Returns(feeds.ScopedTyped);
        host.Host.TryGet<IDeviceReadAccess>().Returns(access);
        host.Host.Has<IDeviceReadAccess>().Returns(true);
        deviceFeeds = feeds;
        return feeds;
    }

    private ProbeFile NewProbe()
    {
        var probe = new ProbeFile();
        probes.Add(probe);
        return probe;
    }

    private async Task<(IInputPlugin Input, PooledBinding Binding)> StartAsync(ProbeFile probe)
    {
        var replica = await supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None).WaitAsync(HangGuard);
        RequireOk(await manager.StartInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard));
        await probe.WaitForLineAsync($"started {replica.ProcessId}");
        var binding = instances.Find(_instanceId, replica.ReplicaId)
            ?? throw new InvalidOperationException("The started instance is not bound to the pool replica.");
        var input = manager.GetInputPlugin(_instanceId)
            ?? throw new InvalidOperationException("The started instance exposes no input plugin.");
        return (input, binding);
    }

    [Fact]
    public async Task A_pooled_plugin_stores_and_reads_back_an_object_larger_than_a_frame()
    {
        StorageIsGranted();
        var probe = NewProbe();
        SetConfig(("storage", ObjectKey), ("probe", probe.Path), ("facade", "storage.store"));
        _ = await StartAsync(probe);
        var expected = Convert.ToHexString(SHA256.HashData(Pattern(PatternBytes)));

        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Should().Be(new FacadeOutcome(false, $"\"{expected}\""));
        storage.Peek(ObjectKey).Should().NotBeNull();
        Convert.ToHexString(SHA256.HashData(storage.Peek(ObjectKey)!)).Should().Be(expected);
        storage.Peek(ObjectKey)!.Length.Should().Be(PatternBytes);
    }

    [Fact]
    public async Task A_pooled_plugin_without_storage_has_no_storage_facade()
    {
        var probe = NewProbe();
        SetConfig(("storage", ObjectKey), ("probe", probe.Path), ("facade", "storage.store"));
        var (_, binding) = await StartAsync(probe);

        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Should().Be(new FacadeOutcome(false, "\"no-storage\""));
        storage.Keys.Should().BeEmpty();
        handles.Count<IAsyncDisposable>(binding).Should().Be(0);
    }

    [Fact]
    public async Task Subscriptions_and_open_streams_end_when_the_instance_is_disposed()
    {
        StorageIsGranted();
        var feeds = DeviceReadIsGranted();
        storage.Seed(ObjectKey, Pattern(3 * StorageWireLimits.ChunkBytes));
        var probe = NewProbe();
        SetConfig(("storage", ObjectKey), ("probe", probe.Path), ("facade", "storage.open"), ("feed", "state"));
        var (_, binding) = await StartAsync(probe);
        var stream = storage.OpenedStreams.Single();
        var heldOpen = (handles.Count<IAsyncDisposable>(binding), stream.Disposed, feeds.State.Held);

        var stopped = await manager.StopInstanceWithResultAsync(_instanceId, CancellationToken.None).WaitAsync(HangGuard);
        await stream.DisposedSignal.WaitAsync(HangGuard);
        await feeds.State.Unsubscribed.WaitAsync(HangGuard);

        stopped.Should().BeOfType<CallResult.Stopped>();
        heldOpen.Should().Be((2, false, 1));
        FacadeOutcome.Of(probe).Should().ContainSingle().Which.Should().Be(new FacadeOutcome(false, "\"opened\""));
        handles.Count<IAsyncDisposable>(binding).Should().Be(0);
        feeds.State.Held.Should().Be(0);
        stream.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task A_pooled_plugin_receives_the_device_states_it_subscribed_to()
    {
        var feeds = DeviceReadIsGranted();
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("feed", "state"));
        _ = await StartAsync(probe);

        await feeds.PublishStateAsync("fixture-1", "{\"on\":true}");
        await probe.WaitForLineAsync("feed:fixture-1:{\"on\":true}");

        probe.Lines().Count(line => line.StartsWith("feed:", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task A_pooled_plugin_receives_the_typed_device_states_it_subscribed_to()
    {
        var feeds = DeviceReadIsGranted();
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("feed", "typed"));
        _ = await StartAsync(probe);

        await feeds.PublishTypedAsync("fixture-1", "light", true, new Dictionary<string, JsonElement> { ["on"] = JsonSerializer.SerializeToElement(true) });
        await probe.WaitForLineAsync("typed-feed:fixture-1:light:{\"on\":true}");

        probe.Lines().Count(line => line.StartsWith("typed-feed:", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task The_feed_works_again_after_the_pool_is_killed_and_relaunched()
    {
        var feeds = DeviceReadIsGranted();
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("feed", "state"));
        var first = await Guarded(supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None), "the first pool replica");
        _ = await StartAsync(probe);
        await feeds.PublishStateAsync("fixture-1", "{\"n\":1}");
        await Guarded(probe.WaitForLineAsync("feed:fixture-1:{\"n\":1}"), "the first state to reach the plugin");
        var restarted = new TaskCompletionSource<CallResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observingManager = Substitute.For<IPluginInstanceManager>();
        observingManager.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var result = await manager.RestartInstanceWithResultAsync(call.Arg<Guid>(), call.Arg<CancellationToken>());
                restarted.TrySetResult(result);
                return result;
            });
        var observed = new ObservedReplicas(supervisor);
        var recovery = new PoolLossRecovery(observed, instances, observingManager, NullLogger<PoolLossRecovery>.Instance);
        recoveries.Add(recovery);
        await recovery.StartAsync(CancellationToken.None);
        await Guarded(observed.FirstServedAsync(HangGuard), "the recovery to see the first pool replica");

        launcher.KillAll();

        RequireOk(await Guarded(restarted.Task, "the instance to restart in the relaunched pool"));
        var second = await Guarded(supervisor.WaitForLocalAsync(PoolIds.Default, CancellationToken.None), "the relaunched pool replica");
        await Guarded(probe.WaitForLineAsync($"started {second.ProcessId}"), "the instance to start in the relaunched pool");
        await Guarded(feeds.State.Unsubscribed, "the old subscription to be released");
        await feeds.PublishStateAsync("fixture-1", "{\"n\":2}");
        await Guarded(probe.WaitForLineAsync("feed:fixture-1:{\"n\":2}"), "the second state to reach the relaunched plugin");
        await feeds.PublishStateAsync("fixture-1", "{\"n\":3}");
        await Guarded(probe.WaitForLineAsync("feed:fixture-1:{\"n\":3}"), "the third state to reach the relaunched plugin");

        second.ProcessId.Should().NotBe(first.ProcessId);
        var lines = probe.Lines();
        var relaunched = lines.Skip(lines.ToList().IndexOf($"started {second.ProcessId}") + 1).Where(line => line.StartsWith("feed:", StringComparison.Ordinal)).ToList();
        relaunched.Should().Equal(["feed:fixture-1:{\"n\":2}", "feed:fixture-1:{\"n\":3}"], string.Join(" | ", lines));
        feeds.State.Held.Should().Be(1);
    }

    [Fact]
    public async Task A_pooled_plugin_sees_the_foreign_devices_of_its_device_types_only()
    {
        var feeds = DeviceReadIsGranted(PluginDeviceTypeScope.FromNames(["Light"]));
        var probe = NewProbe();
        SetConfig(("probe", probe.Path), ("feed", "state"));
        _ = await StartAsync(probe);

        await feeds.PublishForeignStateAsync("foreign-lock", "Lock", "{\"locked\":true}");
        await feeds.PublishForeignStateAsync("foreign-light", "Light", "{\"on\":true}");
        await Guarded(probe.WaitForLineAsync("feed:foreign-light:{\"on\":true}"), "the admitted foreign state to reach the plugin");

        probe.Lines().Where(line => line.StartsWith("feed:", StringComparison.Ordinal)).Should().Equal("feed:foreign-light:{\"on\":true}");
    }

    private sealed class DeviceFeeds : IDisposable
    {
        private static readonly Guid DeviceId = Guid.Parse("2d4f6a81-3b5c-4e7d-9f01-a2b3c4d5e6f7");

        private readonly Guid instanceId;
        private readonly PluginDeviceOwnershipIndex ownership = new();
        private readonly InfrastructureDeviceStateFeed stateSource = new(NullLogger<InfrastructureDeviceStateFeed>.Instance);
        private readonly InfrastructureTypedDeviceStateFeed typedSource = new(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance);
        private readonly PluginScopedDeviceStateFeed stateFeed;
        private readonly PluginScopedTypedDeviceStateFeed typedFeed;

        public DeviceFeeds(Guid instanceId, PluginDeviceTypeScope scope)
        {
            this.instanceId = instanceId;
            State = new FeedEndpointRig.ObservedStateFeed(stateSource);
            Typed = new FeedEndpointRig.ObservedTypedFeed(typedSource);
            stateFeed = new PluginScopedDeviceStateFeed(instanceId, scope, ownership, State, NullLogger.Instance, TimeProvider.System);
            typedFeed = new PluginScopedTypedDeviceStateFeed(instanceId, scope, ownership, Typed, NullLogger.Instance, TimeProvider.System);
        }

        public IDeviceStateFeed ScopedState => stateFeed;

        public ITypedDeviceStateFeed ScopedTyped => typedFeed;

        public FeedEndpointRig.ObservedStateFeed State { get; }

        public FeedEndpointRig.ObservedTypedFeed Typed { get; }

        public Task PublishStateAsync(string sourceId, string stateJson)
        {
            Own(sourceId);
            return stateSource.PublishAsync(new DeviceStateSnapshot(DeviceId, sourceId, stateJson, DateTimeOffset.UtcNow, null), CancellationToken.None);
        }

        public Task PublishForeignStateAsync(string sourceId, string deviceType, string stateJson)
        {
            var foreignDeviceId = Guid.NewGuid();
            ownership.Upsert(sourceId, new OwnedDevice(Guid.NewGuid(), foreignDeviceId, deviceType));
            return stateSource.PublishAsync(new DeviceStateSnapshot(foreignDeviceId, sourceId, stateJson, DateTimeOffset.UtcNow, null), CancellationToken.None);
        }

        public Task PublishTypedAsync(string sourceId, string deviceType, bool online, IReadOnlyDictionary<string, JsonElement> properties)
        {
            Own(sourceId);
            return typedSource.PublishAsync(new TypedDeviceSnapshot(DeviceId, sourceId, deviceType, online, properties, DateTimeOffset.UtcNow), CancellationToken.None);
        }

        public void Dispose()
        {
            stateFeed.Dispose();
            typedFeed.Dispose();
        }

        private void Own(string sourceId) => ownership.Upsert(sourceId, new OwnedDevice(instanceId, DeviceId, "lock"));
    }
}
