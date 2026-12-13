using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.Feeds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled.Feeds;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.Feeds;

public sealed class ForeignFeedWiringTests : IAsyncDisposable
{
    private static readonly Guid Device = PublisherRig.Device;
    private static readonly Guid SystemUser = Guid.Parse("00000000-0000-0000-0000-0000000000cf");
    private const string Source = "0xabc";

    private readonly Guid instanceId = Guid.NewGuid();
    private readonly PublisherRig local = new();
    private readonly FakeClusterBus foreignBus = new();
    private readonly PluginDeviceOwnershipIndex ownership = new();
    private readonly FeedEndpointRig.ObservedStateFeed observedState;
    private readonly FeedEndpointRig.ObservedTypedFeed observedTyped;
    private readonly PooledFeedStateReceiver receiver;
    private readonly List<DeviceStateSnapshot> states = [];
    private readonly List<TypedDeviceSnapshot> typed = [];
    private readonly SemaphoreSlim arrivals = new(0);

    public ForeignFeedWiringTests()
    {
        observedState = new FeedEndpointRig.ObservedStateFeed(local.State);
        observedTyped = new FeedEndpointRig.ObservedTypedFeed(local.Typed);
        receiver = new PooledFeedStateReceiver(foreignBus, local.Typed, NullLogger<PooledFeedStateReceiver>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        receiver.Dispose();
        await local.DisposeAsync();
    }

    private IDeviceReadAccess Access(IPoolHostRule rule, PluginRegistry registry, string typeId)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var ssrfOptions = Options.Create(new SsrfGuardOptions());
        var wiring = new DefaultSubFacadeWiring(
            services.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IConnectionMultiplexer>(),
            observedState,
            observedTyped,
            ownership,
            new SsrfGuard(ssrfOptions, NullLogger<SsrfGuard>.Instance, HostTlsTrust.None, CertificateRejectionAlertReporter.None),
            ssrfOptions,
            HostTlsTrust.None,
            NullLoggerFactory.Instance,
            Substitute.For<Reeve.Infrastructure.Cluster.Mutex.IClusterMutexProvider>(),
            Reeve.Infrastructure.Tests.Plugins.Cluster.HolderCalls.PluginHolderCallDoubles.Unused(),
            Substitute.For<Reeve.Infrastructure.Workloads.Gateway.IWorkloadSessionRegistry>(),
            Reeve.Infrastructure.Workloads.Gateway.Observation.NoWorkloadObservationViews.Instance,
            new OpenEgressAlerts(),
            Options.Create(new PluginEgressOptions()),
            receiver,
            rule,
            () => registry);
        var bag = wiring.Wire(
            [PluginPermissions.DevicesRead], PluginDeviceTypeScope.AllTypes, PluginEgressScope.DenyAll,
            new PluginHostServicesContext(
                PluginHostServicesFlow.SteadyState, instanceId, true, RepositoryId: Guid.NewGuid(), PluginTypeId: typeId,
                Requested: PluginManifestPermissions.Empty, SystemUserId: SystemUser, Logger: NullLogger.Instance));
        return (IDeviceReadAccess)bag[typeof(IDeviceReadAccess)];
    }

    private IDeviceReadAccess SingleCopyAccess(DefaultPoolLaunch launch = DefaultPoolLaunch.Child, bool clustered = true, string? pool = null)
    {
        var rig = new RemotePluginRig();
        if (pool is not null)
        {
            rig.Assignments.Assign(RemotePluginRig.TypeId, pool);
        }

        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(clustered);
        var rule = new PoolHostRule(coordination, TestPoolLaunches.Of(launch), Substitute.For<IPoolReplicas>());
        return Access(rule, rig.Registry, RemotePluginRig.TypeId);
    }

    private IDeviceReadAccess InProcessAccess()
    {
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(true);
        var rule = new PoolHostRule(coordination, TestPoolLaunches.Child(), Substitute.For<IPoolReplicas>());
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["in.process"] = Substitute.For<IPluginFactory>() }, new DiscoveryMatcherIndex([]));
        return Access(rule, registry, "in.process");
    }

    private Task OnState(DeviceStateSnapshot snapshot, CancellationToken cancellationToken)
    {
        lock (states)
        {
            states.Add(snapshot);
        }

        arrivals.Release();
        return Task.CompletedTask;
    }

    private Task OnTyped(TypedDeviceSnapshot snapshot, CancellationToken cancellationToken)
    {
        lock (typed)
        {
            typed.Add(snapshot);
        }

        arrivals.Release();
        return Task.CompletedTask;
    }

    private IReadOnlyList<string> StateSources()
    {
        lock (states)
        {
            return [.. states.Select(snapshot => snapshot.SourceId)];
        }
    }

    private Task Arrival() => arrivals.WaitAsync(FeedEndpointRig.Guard);

    private void Owns(string source) => ownership.Upsert(source, new OwnedDevice(instanceId, Device, "lock"));

    private Task ForeignState(string source = Source, string json = "{}") =>
        foreignBus.DeliverAsync(ClusterChannels.PooledFeedStates, PooledFeedStateMessage.OfState(
            new DeviceStateSnapshot(Device, source, json, PublisherRig.Captured, null)));

    private Task ForeignTyped(string source, Guid stampSource, long version) =>
        foreignBus.DeliverAsync(ClusterChannels.PooledFeedStates, PooledFeedStateMessage.OfTyped(
            new TypedDeviceSnapshot(Device, source, "Light", true, new Dictionary<string, JsonElement>(), PublisherRig.Captured),
            new PooledFeedStamp(stampSource, version)));

    private async Task SentinelAsync()
    {
        Owns("local-sentinel");
        await local.State.PublishAsync(
            new DeviceStateSnapshot(Device, "local-sentinel", "{}", PublisherRig.Captured, null), CancellationToken.None);
        await Arrival();
    }

    [Fact]
    public async Task A_foreign_state_reaches_the_scoped_feed_of_an_instance_with_one_copy()
    {
        var access = SingleCopyAccess();
        Owns(Source);
        access.StateFeed.Subscribe(OnState);

        await ForeignState();
        await Arrival();

        StateSources().Should().Equal(Source);
    }

    [Fact]
    public async Task A_foreign_typed_state_reaches_the_scoped_typed_feed_of_an_instance_with_one_copy()
    {
        var access = SingleCopyAccess();
        Owns(Source);
        access.TypedStateFeed.Subscribe(OnTyped);

        await ForeignTyped(Source, Guid.NewGuid(), 1);
        await Arrival();

        typed.Should().ContainSingle().Which.SourceId.Should().Be(Source);
    }

    [Fact]
    public async Task A_local_state_still_reaches_the_scoped_feed_of_an_instance_with_one_copy()
    {
        var access = SingleCopyAccess();
        Owns(Source);
        access.StateFeed.Subscribe(OnState);

        await local.State.PublishAsync(new DeviceStateSnapshot(Device, Source, "{}", PublisherRig.Captured, null), CancellationToken.None);
        await Arrival();

        StateSources().Should().Equal(Source);
    }

    [Fact]
    public async Task A_foreign_state_reaches_no_handler_of_the_in_process_feeds_and_is_not_published_again()
    {
        var access = SingleCopyAccess();
        Owns(Source);
        access.StateFeed.Subscribe(OnState);
        access.TypedStateFeed.Subscribe(OnTyped);
        await local.SubscriberReportsAsync(true);
        await local.Publisher.StartAsync(CancellationToken.None);
        var inProcess = new List<string>();
        local.State.Subscribe((snapshot, _) =>
        {
            lock (inProcess)
            {
                inProcess.Add(snapshot.SourceId);
            }

            return Task.CompletedTask;
        });
        local.State.Subscribe((snapshot, _, _) =>
        {
            lock (inProcess)
            {
                inProcess.Add(snapshot.SourceId);
            }

            return Task.CompletedTask;
        });
        local.Typed.Subscribe((snapshot, _) =>
        {
            lock (inProcess)
            {
                inProcess.Add(snapshot.SourceId);
            }

            return Task.CompletedTask;
        });
        local.Typed.SubscribeCanonical((snapshot, _, _, _) =>
        {
            lock (inProcess)
            {
                inProcess.Add(snapshot.SourceId);
            }

            return Task.CompletedTask;
        });

        await ForeignState();
        await Arrival();
        await ForeignTyped(Source, Guid.NewGuid(), 1);
        await Arrival();
        await SentinelAsync();
        await local.SettledAsync();

        lock (inProcess)
        {
            inProcess.Should().OnlyContain(source => source == "local-sentinel" || source.StartsWith("sentinel-", StringComparison.Ordinal));
        }

        local.Bus.Real.Select(message => message.SourceId).Should().Equal("local-sentinel");
    }

    [Theory]
    [InlineData("in-process")]
    [InlineData("one-backend")]
    [InlineData("launched-default")]
    public async Task A_foreign_state_reaches_no_scoped_feed_of_an_instance_without_one_copy(string kind)
    {
        var access = kind switch
        {
            "in-process" => InProcessAccess(),
            "one-backend" => SingleCopyAccess(clustered: false),
            _ => SingleCopyAccess(pool: PoolIds.Default),
        };
        Owns(Source);
        access.StateFeed.Subscribe(OnState);
        access.TypedStateFeed.Subscribe(OnTyped);

        await ForeignState();
        await ForeignTyped(Source, Guid.NewGuid(), 1);
        await SentinelAsync();

        StateSources().Should().Equal("local-sentinel");
        typed.Should().BeEmpty();
        foreignBus.HandlerCount(ClusterChannels.PooledFeedStates).Should().Be(0);
    }

    [Fact]
    public async Task Unsubscribing_removes_the_handler_from_the_in_process_and_the_foreign_feed()
    {
        var access = SingleCopyAccess();
        Owns(Source);
        access.StateFeed.Subscribe(OnState);
        access.TypedStateFeed.Subscribe(OnTyped);
        observedState.Held.Should().Be(1);
        observedTyped.Held.Should().Be(1);
        foreignBus.HandlerCount(ClusterChannels.PooledFeedStates).Should().Be(1);

        access.StateFeed.Unsubscribe(OnState);
        access.TypedStateFeed.Unsubscribe(OnTyped);

        observedState.Held.Should().Be(0);
        observedTyped.Held.Should().Be(0);
        foreignBus.HandlerCount(ClusterChannels.PooledFeedStates).Should().Be(0);
        receiver.Listening.Should().BeFalse();
        await ForeignState();
        StateSources().Should().BeEmpty();
    }

    [Fact]
    public async Task A_foreign_state_of_a_source_the_host_does_not_own_yet_is_dropped_and_the_next_one_after_it_does_is_delivered()
    {
        var access = SingleCopyAccess();
        access.StateFeed.Subscribe(OnState);

        await ForeignState("0xnew");
        await SentinelAsync();
        StateSources().Should().Equal("local-sentinel");

        Owns("0xnew");
        await ForeignState("0xnew");
        await Arrival();

        StateSources().Should().Equal("local-sentinel", "0xnew");
    }
}
