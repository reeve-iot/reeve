using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Egress;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceOutageRecorderTests : IAsyncLifetime
{
    private const string TypeId = "test-plugin";
    private static readonly DateTimeOffset ConnectedAt = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly CancellationTokenSource _hostStopping = new();
    private readonly RecordingOutage _outage = new();
    private readonly IAdapterSessionPresence _presence = Substitute.For<IAdapterSessionPresence>();
    private PluginInstanceOutageRecorder? _recorder;
    private PluginRuntimeRecords _records = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_recorder is not null)
            await _recorder.StopAsync(CancellationToken.None);
        _hostStopping.Dispose();
    }

    [Fact]
    public async Task A_fault_records_the_outage_and_the_next_start_lifts_it()
    {
        await StartAsync(clustered: false);

        _records.SetStarting(_instanceId, TypeId);
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Faulted);
        _records.SetStarting(_instanceId, TypeId);
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);

        (await _outage.WaitForAsync(2)).Should().Equal(("record", _instanceId), ("lift", _instanceId));
    }

    [Fact]
    public async Task A_stop_asks_for_the_outage_only_once_it_has_completed()
    {
        await StartAsync(clustered: false);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);
        await _outage.WaitForAsync(1);
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Stopped);
        _outage.Calls.Should().Equal([("lift", _instanceId)], "the sink may still be draining reports");
        _records.NoteStopCompleted(_instanceId);

        (await _outage.WaitForAsync(1)).Should().Equal(("lift", _instanceId), ("record-if-disabled", _instanceId));
    }

    [Fact]
    public async Task The_drain_completes_only_after_the_stops_queued_before_it_are_recorded()
    {
        Create(clustered: false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _outage.HoldStopRecords(release.Task);
        using var stop = new CancellationTokenSource();

        _records.NoteStopCompleted(_instanceId);
        var drained = _recorder!.WhenAppliedAsync(CancellationToken.None);
        var loop = _recorder.RunAsync(stop.Token);

        _outage.Calls.Should().Equal(("record-if-disabled", _instanceId));
        drained.IsCompleted.Should().BeFalse("the stop's record is still being written, and a truncate would meet it");
        release.SetResult();
        await drained.WaitAsync(TimeSpan.FromSeconds(5));

        await stop.CancelAsync();
        await FluentActions.Awaiting(() => loop.WaitAsync(TimeSpan.FromSeconds(5))).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task The_drain_of_an_empty_queue_completes()
    {
        await StartAsync(clustered: false);

        await _recorder!.WhenAppliedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_fault_in_a_clustered_fleet_is_left_to_the_peers()
    {
        await StartAsync(clustered: true);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Faulted);
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);

        (await _outage.WaitForAsync(1)).Should().Equal(("lift", _instanceId));
    }

    [Fact]
    public async Task A_fault_of_an_instance_of_a_pool_that_connects_is_recorded_in_a_clustered_fleet_and_the_next_start_lifts_it()
    {
        await StartAsync(clustered: true, pooledIn: "garage");

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Faulted);
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);

        (await _outage.WaitForAsync(2)).Should().Equal(("record", _instanceId), ("lift", _instanceId));
    }

    [Fact]
    public async Task A_fault_of_an_instance_of_the_pool_the_backend_launches_is_left_to_the_peers_in_a_clustered_fleet()
    {
        await StartAsync(clustered: true, pooledIn: PoolIds.Default);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Faulted);
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);

        (await _outage.WaitForAsync(1)).Should().Equal(("lift", _instanceId));
    }

    [Fact]
    public async Task A_fault_of_an_instance_of_a_default_pool_that_connects_is_recorded_in_a_clustered_fleet()
    {
        await StartAsync(clustered: true, pooledIn: PoolIds.Default, launch: DefaultPoolLaunch.None);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Faulted);

        (await _outage.WaitForAsync(1)).Should().Equal(("record", _instanceId));
    }

    [Fact]
    public async Task A_pool_that_was_lost_is_recorded_as_an_outage_in_a_clustered_fleet_until_a_start_lifts_it()
    {
        await StartAsync(clustered: true);

        _recorder!.NotePoolLost(_instanceId);
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);

        (await _outage.WaitForAsync(2)).Should().Equal(("record", _instanceId), ("lift", _instanceId));
    }

    [Fact]
    public async Task A_repeated_status_records_nothing_more()
    {
        await StartAsync(clustered: false);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);
        _records.SetFinal(_instanceId, TypeId, "1.0.1", InstanceStatus.Running);
        _records.SetFinal(_instanceId, TypeId, "1.0.1", InstanceStatus.Faulted);

        (await _outage.WaitForAsync(2)).Should().Equal(("lift", _instanceId), ("record", _instanceId));
    }

    [Fact]
    public async Task A_host_shutdown_records_no_outage()
    {
        await StartAsync(clustered: false);
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);
        await _outage.WaitForAsync(1);

        var raisedAfterShutdown = 0;
        _records.InstanceStatusChanged += _ => Interlocked.Increment(ref raisedAfterShutdown);
        _records.InstanceStopCompleted += _ => Interlocked.Increment(ref raisedAfterShutdown);
        _hostStopping.Cancel();
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Stopped);
        _records.NoteStopCompleted(_instanceId);
        _records.SetFinal(Guid.NewGuid(), TypeId, "1.0.0", InstanceStatus.Faulted);

        raisedAfterShutdown.Should().Be(0, "the stops of a shutdown never reach the recorder");
        _outage.Calls.Should().Equal(("lift", _instanceId));
    }

    [Fact]
    public async Task Running_NotSession_Lifts()
    {
        Reads(AdapterSessionReading.NotSessionInstance);
        await StartAsync(clustered: false);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);

        (await _outage.WaitForAsync(1)).Should().Equal(("lift", _instanceId));
    }

    [Fact]
    public async Task Running_Present_LiftsOnlyWhatTheCurrentSessionReported()
    {
        Reads(AdapterSessionReading.Present);
        Connected(ConnectedAt);
        await StartAsync(clustered: false);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);

        (await _outage.WaitForAsync(1)).Should().Equal(("lift-seen-since", _instanceId));
        _outage.SeenSince.Should().Equal(ConnectedAt);
    }

    [Fact]
    public async Task Running_PresentButTheSessionIsGoneByTheSecondRead_NoLift()
    {
        Reads(AdapterSessionReading.Present);
        Connected(null);
        await StartAsync(clustered: false);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);
        await _recorder!.WhenAppliedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        _outage.Calls.Should().BeEmpty("without a connect time nothing can be said to have been reported in the session");
    }

    [Theory]
    [InlineData(AdapterSessionReading.Absent)]
    [InlineData(AdapterSessionReading.Unknown)]
    public async Task Running_AbsentOrUnknown_NoLift(AdapterSessionReading reading)
    {
        Reads(reading);
        _presence.DeclaresSessionAsync(TypeId, "1.0.0", Arg.Any<CancellationToken>()).Returns(Task.FromResult<bool?>(true));
        await StartAsync(clustered: false);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);
        await _recorder!.WhenAppliedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        _outage.Calls.Should().BeEmpty("a session that is not up proves nothing about the devices");
    }

    [Fact]
    public async Task Running_ManifestUnreadableNonSession_Lifts()
    {
        Reads(AdapterSessionReading.Unknown);
        _presence.DeclaresSessionAsync(TypeId, "1.0.0", Arg.Any<CancellationToken>()).Returns(Task.FromResult<bool?>(false));
        await StartAsync(clustered: false);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);

        (await _outage.WaitForAsync(1)).Should().Equal(("lift", _instanceId));
    }

    [Fact]
    public async Task Running_UnknownAndTheStartedManifestUnreadable_NoLift()
    {
        Reads(AdapterSessionReading.Unknown);
        _presence.DeclaresSessionAsync(TypeId, Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<bool?>(null));
        await StartAsync(clustered: false);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);
        await _recorder!.WhenAppliedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        _outage.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task Running_ReaderThrows_NoLift_NextProcessed()
    {
        _presence.ReadAsync(_instanceId, Arg.Any<CancellationToken>()).Returns<Task<AdapterSessionReading>>(
            _ => throw new InvalidOperationException("db"));
        var other = Guid.NewGuid();
        _presence.ReadAsync(other, Arg.Any<CancellationToken>()).Returns(AdapterSessionReading.Present);
        _presence.LatestConnectedAtAsync(other, Arg.Any<CancellationToken>()).Returns(Task.FromResult<DateTimeOffset?>(ConnectedAt));
        await StartAsync(clustered: false);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);
        _records.SetFinal(other, TypeId, "1.0.0", InstanceStatus.Running);

        (await _outage.WaitForAsync(1)).Should().Equal(("lift-seen-since", other));
    }

    [Fact]
    public async Task A_faulted_start_in_a_session_plugin_stays_recorded_until_the_session_is_present()
    {
        Reads(AdapterSessionReading.Absent);
        await StartAsync(clustered: false);

        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Faulted);
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);
        await _recorder!.WhenAppliedAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        _outage.Calls.Should().Equal(("record", _instanceId));

        Reads(AdapterSessionReading.Present);
        Connected(ConnectedAt);
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Faulted);
        _records.SetFinal(_instanceId, TypeId, "1.0.0", InstanceStatus.Running);

        (await _outage.WaitForAsync(3)).Should().Equal(("record", _instanceId), ("record", _instanceId), ("lift-seen-since", _instanceId));
    }

    private void Connected(DateTimeOffset? connectedAt) =>
        _presence.LatestConnectedAtAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(connectedAt));

    private void Reads(AdapterSessionReading reading) =>
        _presence.ReadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(reading));

    private async Task StartAsync(bool clustered, string? pooledIn = null, DefaultPoolLaunch launch = DefaultPoolLaunch.Child)
    {
        Create(clustered, pooledIn, launch);
        await _recorder!.StartAsync(CancellationToken.None);
    }

    private void Create(bool clustered, string? pooledIn = null, DefaultPoolLaunch launch = DefaultPoolLaunch.Child)
    {
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_hostStopping.Token);
        var identity = Substitute.For<IReplicaIdentity>();
        identity.ReplicaId.Returns("replica-A");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Cluster.IReplicaIdentity>());
        var assignments = new FixedPoolAssignments();
        var factories = new Dictionary<string, IPluginFactory>(StringComparer.Ordinal);
        if (pooledIn is not null)
        {
            assignments.Assign(TypeId, pooledIn);
            factories[TypeId] = PooledType(assignments);
        }

        var registry = new PluginRegistry(factories, new DiscoveryMatcherIndex([]));
        var launches = TestPoolLaunches.Of(launch);
        var absence = new PoolAbsenceRule(
            registry, assignments, Substitute.For<IPoolPresence>(), TimeProvider.System, StartedHosts.StartedNow(TimeProvider.System), launches);
        _records = new PluginRuntimeRecords(
            registry, new NativeBootLedger(), new SafeModeState(isActive: false, reason: null),
            identity, membership, Substitute.For<ISystemClock>(), lifetime);

        var services = new ServiceCollection();
        services.AddSingleton<IPluginInstanceOutage>(_outage);
        services.AddSingleton(_presence);
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(clustered);
        _recorder = new PluginInstanceOutageRecorder(
            _records, services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), coordination, absence,
            NullLogger<PluginInstanceOutageRecorder>.Instance);
    }

    private static PooledPluginFactory PooledType(IPoolAssignments assignments)
    {
        var replicas = Substitute.For<IPoolReplicas>();
        var descriptor = new PluginTypeDescriptor(
            TypeId,
            new PluginFactoryDescriptor("Fixture", "A fixture", PluginCategory.InputOutput, [], [], [], [], [], false),
            new PluginPartsDescriptor([], [], []));
        return PooledFactories.Of(
            descriptor, PoolFixtureAssemblies.PathOf("PluginForPool"), replicas, new PoolCalls(() => replicas, TestPoolLaunches.Child()),
            new PooledBindings(), TimeProvider.System, PooledEgressParts.WithoutGates, NullLoggerFactory.Instance, TimeSpan.FromSeconds(3),
            PooledTestBudgets.Defaults, new PooledHandles(TimeProvider.System, NullLogger<PooledHandles>.Instance), 10_000, assignments: assignments);
    }

    private sealed class RecordingOutage : IPluginInstanceOutage
    {
        private readonly object _gate = new();
        private readonly List<(string, Guid)> _calls = [];
        private readonly SemaphoreSlim _signal = new(0);

        public IReadOnlyList<(string, Guid)> Calls
        {
            get { lock (_gate) return _calls.ToList(); }
        }

        public Task RecordAsync(Guid instanceId, CancellationToken cancellationToken) => Add("record", instanceId);

        private Task _stopRecordHold = Task.CompletedTask;

        public void HoldStopRecords(Task hold) => _stopRecordHold = hold;

        public async Task RecordIfDisabledAsync(Guid instanceId, CancellationToken cancellationToken)
        {
            await Add("record-if-disabled", instanceId);
            await _stopRecordHold;
        }

        public Task LiftAsync(Guid instanceId, CancellationToken cancellationToken) => Add("lift", instanceId);

        public Task<IReadOnlyList<Guid>> RecordSessionAbsentAsync(Guid instanceId, DateTimeOffset readAtUtc, CancellationToken cancellationToken) =>
            Add("record-session", instanceId).ContinueWith<IReadOnlyList<Guid>>(_ => [], TaskScheduler.Default);

        public Task LiftAsync(Guid instanceId, IReadOnlyCollection<Guid> sourceIds, CancellationToken cancellationToken) => Add("lift-ids", instanceId);

        public IReadOnlyList<DateTimeOffset> SeenSince
        {
            get { lock (_gate) return _seenSince.ToList(); }
        }

        private readonly List<DateTimeOffset> _seenSince = [];

        public Task LiftSeenSinceAsync(Guid instanceId, DateTimeOffset connectedAtUtc, CancellationToken cancellationToken)
        {
            lock (_gate) _seenSince.Add(connectedAtUtc);
            return Add("lift-seen-since", instanceId);
        }

        public async Task<IReadOnlyList<(string, Guid)>> WaitForAsync(int count)
        {
            for (var i = 0; i < count; i++)
                (await _signal.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeTrue("the recorder applies every status change");
            return Calls;
        }

        private Task Add(string call, Guid instanceId)
        {
            lock (_gate) _calls.Add((call, instanceId));
            _signal.Release();
            return Task.CompletedTask;
        }
    }
}
