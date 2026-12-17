using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Tests.Shared;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway;

public sealed class PluginDataFrameRouterTests
{
    private static readonly Guid WorkloadInstanceId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ModuleInstanceId = new("22222222-2222-2222-2222-222222222222");
    private const string ModuleId = "acme/adapter";
    private const string WorkloadId = "wl-1";

    private const string SecretExternalId = "secret-external-id-DO-NOT-LOG";
    private const string SecretPayload = "secret-telemetry-value-DO-NOT-LOG";

    private static (DevicePipelineWorkloadSessionSink Sink, IDeviceEventSink Pipeline, IAdapterTelemetryIngestor Ingestor,
        IPluginDataFrameRouter Router, RecordingLogger Logger, IWorkloadDeviceIngestionResolver Resolver) Build(
        bool resolves = true, IAdapterTelemetryIngestor? ingestor = null, TimeProvider? time = null)
    {
        var pipeline = Substitute.For<IDeviceEventSink>();
        ingestor ??= Substitute.For<IAdapterTelemetryIngestor>();

        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        resolver.ResolveTargetAsync(WorkloadInstanceId, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadIngestionTarget?>(resolves
                ? new WorkloadIngestionTarget(pipeline, ModuleInstanceId, ModuleId, WorkloadId)
                : (WorkloadIngestionTarget?)null));
        resolver.ResolveAsync(WorkloadInstanceId, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IDeviceEventSink?>((IDeviceEventSink?)null));

        var router = Substitute.For<IPluginDataFrameRouter>();
        router.ResolveIngestor(ModuleInstanceId).Returns(ingestor);
        router.IsInstanceLoaded(ModuleInstanceId).Returns(true);

        var candidates = Substitute.For<IWorkloadDiscoveryCandidateSink>();
        var logger = new RecordingLogger();
        var sink = new DevicePipelineWorkloadSessionSink(resolver, candidates, logger, router, time ?? TimeProvider.System);
        return (sink, pipeline, ingestor, router, logger, resolver);
    }

    private static DeviceStateMessage StateFrame() =>
        new(SecretExternalId, new Dictionary<string, object> { ["power"] = SecretPayload });

    private static DiscoveredDeviceMessage DiscoveredFrame() =>
        new(SecretExternalId, Vendor: SecretPayload, FriendlyName: SecretPayload);

    [Fact]
    public async Task Routed_state_and_discovery_go_to_the_ingestor_and_NOT_the_generic_sink()
    {
        var (sink, pipeline, ingestor, _, _, _) = Build();
        var state = StateFrame();
        var discovered = DiscoveredFrame();

        await sink.OnDeviceStateAsync(WorkloadInstanceId, state);
        await sink.OnDiscoveredDeviceAsync(WorkloadInstanceId, discovered);

        await ingestor.Received(1).IngestDeviceStateAsync(
            Arg.Is<DeviceStateMessage>(m => ReferenceEquals(m, state)), Arg.Any<CancellationToken>());
        await ingestor.Received(1).IngestDiscoveredDeviceAsync(
            Arg.Is<DiscoveredDeviceMessage>(m => ReferenceEquals(m, discovered)), Arg.Any<CancellationToken>());

        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
    }

    [Fact]
    public async Task Unmapped_owner_falls_back_to_the_generic_sink()
    {
        var (sink, pipeline, ingestor, router, _, _) = Build();
        router.ResolveIngestor(ModuleInstanceId).Returns((IAdapterTelemetryIngestor?)null);
        var state = StateFrame();
        var discovered = DiscoveredFrame();

        await sink.OnDeviceStateAsync(WorkloadInstanceId, state);
        await sink.OnDiscoveredDeviceAsync(WorkloadInstanceId, discovered);

        await pipeline.Received(1).DeviceStateChangedAsync(SecretExternalId, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await pipeline.Received(1).DeviceDiscoveredAsync(
            Arg.Is<DiscoveredUnknownDevice>(d => d.SourceId == SecretExternalId), Arg.Any<CancellationToken>());
        await ingestor.DidNotReceiveWithAnyArgs().IngestDeviceStateAsync(default!, default);
        await ingestor.DidNotReceiveWithAnyArgs().IngestDiscoveredDeviceAsync(default!, default);
    }

    [Fact]
    public async Task Foreign_session_drops_and_warns_once_with_no_externalId_or_payload()
    {
        var (sink, pipeline, ingestor, _, logger, _) = Build(resolves: false);
        var state = StateFrame();

        await sink.OnDeviceStateAsync(WorkloadInstanceId, state);
        await sink.OnDeviceStateAsync(WorkloadInstanceId, state);
        await sink.OnDiscoveredDeviceAsync(WorkloadInstanceId, DiscoveredFrame());

        await ingestor.DidNotReceiveWithAnyArgs().IngestDeviceStateAsync(default!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);

        logger.Entries.Should().NotBeEmpty().And.OnlyContain(e => e.Level == LogLevel.Warning);
        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(1, "the drop warning is de-duped per instance");
        logger.Entries.Should().Contain(e => e.Message.Contains(WorkloadInstanceId.ToString()));
        logger.AllText.Should().NotContain(SecretExternalId).And.NotContain(SecretPayload);
    }

    [Fact]
    public async Task Owner_not_running_drops_the_frame_on_both_live_paths()
    {
        var (sink, pipeline, ingestor, router, logger, _) = Build();
        router.IsInstanceLoaded(ModuleInstanceId).Returns(false);

        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());
        await sink.OnDiscoveredDeviceAsync(WorkloadInstanceId, DiscoveredFrame());

        await ingestor.DidNotReceiveWithAnyArgs().IngestDeviceStateAsync(default!, default);
        await ingestor.DidNotReceiveWithAnyArgs().IngestDiscoveredDeviceAsync(default!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);

        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(2,
            "state and discovery are separate frame types, each warned once");
        logger.AllText.Should().NotContain(SecretExternalId).And.NotContain(SecretPayload);
    }

    [Fact]
    public async Task Owner_stopped_warning_is_emitted_for_each_workload_instance()
    {
        var pipeline = Substitute.For<IDeviceEventSink>();
        var resolver = Substitute.For<IWorkloadDeviceIngestionResolver>();
        var secondInstance = Guid.NewGuid();
        foreach (var instanceId in new[] { WorkloadInstanceId, secondInstance })
            resolver.ResolveTargetAsync(instanceId, Arg.Any<CancellationToken>())
                .Returns(new ValueTask<WorkloadIngestionTarget?>(new WorkloadIngestionTarget(pipeline, ModuleInstanceId, ModuleId, WorkloadId)));
        var router = Substitute.For<IPluginDataFrameRouter>();
        router.IsInstanceLoaded(ModuleInstanceId).Returns(false);
        var logger = new RecordingLogger();
        var sink = new DevicePipelineWorkloadSessionSink(
            resolver, Substitute.For<IWorkloadDiscoveryCandidateSink>(), logger, router, TimeProvider.System);

        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());
        await sink.OnDeviceStateAsync(secondInstance, StateFrame());

        logger.Entries.Count(entry => entry.Level == LogLevel.Warning).Should().Be(2);
        logger.AllText.Should().Contain(WorkloadInstanceId.ToString()).And.Contain(secondInstance.ToString());
    }

    [Fact]
    public async Task Owner_not_running_drops_the_whole_snapshot()
    {
        var (sink, pipeline, ingestor, router, logger, _) = Build();
        router.IsInstanceLoaded(ModuleInstanceId).Returns(false);

        await sink.OnSnapshotAsync(WorkloadInstanceId, new SnapshotPayloadEnvelope(
            Devices: [DiscoveredFrame()], States: [StateFrame()]));

        await ingestor.DidNotReceiveWithAnyArgs().IngestDiscoveredDeviceAsync(default!, default);
        await ingestor.DidNotReceiveWithAnyArgs().IngestDeviceStateAsync(default!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceDiscoveredAsync(default!, default);
        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);

        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(1,
            "the whole bundle is dropped as one unit, so it warns once — not once per entry");
        logger.AllText.Should().NotContain(SecretExternalId).And.NotContain(SecretPayload);
    }

    [Fact]
    public async Task Throwing_ingestor_is_contained_no_reFeed_no_leak_and_loop_survives()
    {
        var state = StateFrame();
        var secondState = new DeviceStateMessage("dev-after-throw", new Dictionary<string, object> { ["power"] = "on" });
        var throwing = Substitute.For<IAdapterTelemetryIngestor>();
        throwing.When(i => i.IngestDeviceStateAsync(Arg.Is<DeviceStateMessage>(m => ReferenceEquals(m, state)), Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("ingestor parse blew up"));
        var (sink, pipeline, _, _, logger, _) = Build(ingestor: throwing);

        var act = async () => await sink.OnDeviceStateAsync(WorkloadInstanceId, state);
        await act.Should().NotThrowAsync();

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error);
        logger.Entries.Should().Contain(e => e.EventId.Name == "WorkloadIngestorDispatchError");
        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
        logger.AllText.Should().NotContain(SecretExternalId).And.NotContain(SecretPayload);

        await sink.OnDeviceStateAsync(WorkloadInstanceId, secondState);
        await throwing.Received(1).IngestDeviceStateAsync(
            Arg.Is<DeviceStateMessage>(m => ReferenceEquals(m, secondState)), Arg.Any<CancellationToken>());
        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default(string)!, default);
    }

    [Fact]
    public async Task Ingestor_dispatch_errors_reach_Error_at_most_once_per_interval_even_between_successes()
    {
        var throws = true;
        var toggling = Substitute.For<IAdapterTelemetryIngestor>();
        toggling.When(i => i.IngestDeviceStateAsync(Arg.Any<DeviceStateMessage>(), Arg.Any<CancellationToken>()))
            .Do(_ => { if (throws) throw new InvalidOperationException("ingestor parse blew up"); });
        var time = new FakeTimeProvider();
        var (sink, _, _, _, logger, _) = Build(ingestor: toggling, time: time);

        int DispatchErrors() =>
            logger.Entries.Count(e => e.Level == LogLevel.Error && e.EventId.Name == "WorkloadIngestorDispatchError");
        int SuppressedErrors() =>
            logger.Entries.Count(e => e.Level == LogLevel.Trace && e.EventId.Name == "WorkloadIngestorDispatchError");

        for (var i = 0; i < 5; i++)
        {
            throws = true;
            await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());
            throws = false;
            await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());
        }
        DispatchErrors().Should().Be(1, "one unparseable device interleaved with healthy ones must not log an Error per frame");
        SuppressedErrors().Should().Be(4, "the suppressed failures keep the stable event id at Trace");

        time.Advance(DevicePipelineWorkloadSessionSink.IngestorErrorLogInterval);
        throws = true;
        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());
        DispatchErrors().Should().Be(2, "a failure that persists past the interval is visible at Error again");

        logger.AllText.Should().NotContain(SecretExternalId).And.NotContain(SecretPayload);
    }

    [Fact]
    public async Task A_dispatch_error_after_the_plugin_instance_was_started_again_is_logged_at_Error_within_the_interval()
    {
        var throwing = Substitute.For<IAdapterTelemetryIngestor>();
        throwing.When(i => i.IngestDeviceStateAsync(Arg.Any<DeviceStateMessage>(), Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("ingestor parse blew up"));
        var (sink, _, _, _, logger, resolver) = Build(ingestor: throwing, time: new FakeTimeProvider());
        int DispatchErrors() =>
            logger.Entries.Count(e => e.Level == LogLevel.Error && e.EventId.Name == "WorkloadIngestorDispatchError");

        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());
        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());
        DispatchErrors().Should().Be(1);

        resolver.LifecycleGenerationOf(ModuleInstanceId).Returns(1);
        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());

        DispatchErrors().Should().Be(2);
    }

    [Fact]
    public async Task A_dispatch_error_seen_under_an_older_lifecycle_generation_is_not_logged_again()
    {
        var throwing = Substitute.For<IAdapterTelemetryIngestor>();
        throwing.When(i => i.IngestDeviceStateAsync(Arg.Any<DeviceStateMessage>(), Arg.Any<CancellationToken>()))
            .Do(_ => throw new InvalidOperationException("ingestor parse blew up"));
        var (sink, _, _, _, logger, resolver) = Build(ingestor: throwing, time: new FakeTimeProvider());
        int DispatchErrors() =>
            logger.Entries.Count(e => e.Level == LogLevel.Error && e.EventId.Name == "WorkloadIngestorDispatchError");
        resolver.LifecycleGenerationOf(ModuleInstanceId).Returns(1);
        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());

        resolver.LifecycleGenerationOf(ModuleInstanceId).Returns(0);
        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());

        DispatchErrors().Should().Be(1);
    }

    public static TheoryData<string, Func<Exception>> PoolAbsentFailures() => new()
    {
        { "no replica hosts the pool", () => PooledCallFailures.NotPoolHost(new PoolHostRefusal("No replica hosts the pool 'pool' now.", false)) },
        { "another replica hosts the pool", () => PooledCallFailures.NotPoolHost(new PoolHostRefusal("Another replica hosts the pool 'pool'.", true)) },
        { "the pool session ended", () => new PoolFailures().PoolNotRunning("pool") },
        { "the pool is not connected", () => new PoolFailures().PoolNotRunningForOpen("pool") },
        { "the instance no longer runs in the pool as this replica saw it", () => new PooledPluginCallException(PoolForwardCodes.Gone, "The plugin instance no longer runs in the pool.") },
        { "the replica that took the call no longer hosts the pool", () => new PooledPluginCallException(PoolForwardCodes.NotHost, "The replica no longer hosts the pool.") },
        { "the host replica is fenced", () => new PooledPluginCallException(PoolForwardCodes.HostFenced, "The host is not serving the cluster now.") },
        { "the host replica does not admit the call yet", () => new PooledPluginCallException(PoolForwardCodes.NotAdmitted, "The host does not admit calls now.") },
        { "the forward was not taken", () => new PooledPluginCallException(PoolForwardCodes.NotTaken, "The call was not delivered.") },
        { "the host replica runs another build", () => new PooledPluginCallException(PoolForwardCodes.BuildMismatch, "The host runs another build.") },
    };

    [Theory]
    [MemberData(nameof(PoolAbsentFailures))]
    public async Task A_dispatch_failure_caused_by_pool_absence_or_a_roll_refusal_is_logged_at_Warning(string reason, Func<Exception> failure)
    {
        var throwing = Substitute.For<IAdapterTelemetryIngestor>();
        throwing.When(i => i.IngestDeviceStateAsync(Arg.Any<DeviceStateMessage>(), Arg.Any<CancellationToken>()))
            .Do(_ => throw failure());
        var (sink, _, _, _, logger, _) = Build(ingestor: throwing, time: new FakeTimeProvider());

        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());
        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());

        logger.Entries.Where(e => e.EventId.Name == "WorkloadIngestorDispatchError" && e.Level == LogLevel.Warning)
            .Should().HaveCount(1, reason);
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
        logger.Entries.Where(e => e.EventId.Name == "WorkloadIngestorDispatchError" && e.Level == LogLevel.Trace)
            .Should().HaveCount(1, "the mute holds for the Warning as it does for the Error");
    }

    [Fact]
    public async Task A_pool_absent_failure_does_not_mute_an_unexpected_failure_of_the_same_plugin_instance()
    {
        var failure = (Exception)new PoolFailures().PoolNotRunning("pool");
        var throwing = Substitute.For<IAdapterTelemetryIngestor>();
        throwing.When(i => i.IngestDeviceStateAsync(Arg.Any<DeviceStateMessage>(), Arg.Any<CancellationToken>()))
            .Do(_ => throw failure);
        var (sink, _, _, _, logger, _) = Build(ingestor: throwing, time: new FakeTimeProvider());

        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());
        failure = new InvalidOperationException("ingestor parse blew up");
        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());

        logger.Entries.Count(e => e.EventId.Name == "WorkloadIngestorDispatchError" && e.Level == LogLevel.Warning).Should().Be(1);
        logger.Entries.Count(e => e.EventId.Name == "WorkloadIngestorDispatchError" && e.Level == LogLevel.Error).Should().Be(1);
    }

    public static TheoryData<string, string> GenuineForwardFailureCodes() => new()
    {
        { "the call does not fit in the relay", PoolForwardCodes.TooLarge },
        { "the call is of a kind that is not forwarded", PoolForwardCodes.Refused },
        { "the relay or its answer failed", PoolForwardCodes.Failed },
    };

    [Theory]
    [MemberData(nameof(GenuineForwardFailureCodes))]
    public async Task A_forward_failure_that_is_not_a_roll_refusal_is_still_logged_at_Error(string reason, string code)
    {
        var throwing = Substitute.For<IAdapterTelemetryIngestor>();
        throwing.When(i => i.IngestDeviceStateAsync(Arg.Any<DeviceStateMessage>(), Arg.Any<CancellationToken>()))
            .Do(_ => throw new PooledPluginCallException(code, reason));
        var (sink, _, _, _, logger, _) = Build(ingestor: throwing);

        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());

        logger.Entries.Should().ContainSingle(e => e.EventId.Name == "WorkloadIngestorDispatchError" && e.Level == LogLevel.Error);
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_pooled_call_failure_that_is_not_a_pool_absence_is_still_logged_at_Error()
    {
        var throwing = Substitute.For<IAdapterTelemetryIngestor>();
        throwing.When(i => i.IngestDeviceStateAsync(Arg.Any<DeviceStateMessage>(), Arg.Any<CancellationToken>()))
            .Do(_ => throw new PooledPluginCallException("plugin_error", "The plugin refused the frame."));
        var (sink, _, _, _, logger, _) = Build(ingestor: throwing);

        await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame());

        logger.Entries.Should().ContainSingle(e => e.EventId.Name == "WorkloadIngestorDispatchError" && e.Level == LogLevel.Error);
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_genuine_cancellation_propagates_and_is_not_logged_as_a_dispatch_error()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelling = Substitute.For<IAdapterTelemetryIngestor>();
        cancelling.When(i => i.IngestDeviceStateAsync(Arg.Any<DeviceStateMessage>(), Arg.Any<CancellationToken>()))
            .Do(_ => throw new OperationCanceledException(cts.Token));
        var (sink, _, _, _, logger, _) = Build(ingestor: cancelling);

        var act = async () => await sink.OnDeviceStateAsync(WorkloadInstanceId, StateFrame(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error, "cancellation is not a dispatch failure");
    }

    [Fact]
    public void ResolveIngestor_returns_the_ingestor_only_when_the_loaded_plugin_implements_it()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var router = new PluginDataFrameRouter(manager, () => FixedPoolHostRefusals.Never());

        var implementerId = Guid.NewGuid();
        var nonImplementerId = Guid.NewGuid();
        var notLoadedId = Guid.NewGuid();

        var implementer = Substitute.For<IReevePlugin, IAdapterTelemetryIngestor>();
        manager.GetLoadedOrRemotePlugin(implementerId).Returns(implementer);
        manager.GetLoadedOrRemotePlugin(nonImplementerId).Returns(Substitute.For<IReevePlugin>());
        manager.GetLoadedOrRemotePlugin(notLoadedId).Returns((IReevePlugin?)null);

        router.ResolveIngestor(implementerId).Should().BeSameAs(implementer);
        router.ResolveIngestor(nonImplementerId).Should().BeNull();
        router.ResolveIngestor(notLoadedId).Should().BeNull();
    }

    [Fact]
    public void ResolveDataFrameIngestor_returns_the_ingestor_only_when_the_loaded_plugin_implements_it()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var router = new PluginDataFrameRouter(manager, () => FixedPoolHostRefusals.Never());

        var implementerId = Guid.NewGuid();
        var telemetryOnlyId = Guid.NewGuid();
        var notLoadedId = Guid.NewGuid();

        var implementer = Substitute.For<IReevePlugin, IAdapterDataFrameIngestor>();
        manager.GetLoadedOrRemotePlugin(implementerId).Returns(implementer);
        manager.GetLoadedOrRemotePlugin(telemetryOnlyId).Returns(Substitute.For<IReevePlugin, IAdapterTelemetryIngestor>());
        manager.GetLoadedOrRemotePlugin(notLoadedId).Returns((IReevePlugin?)null);

        router.ResolveDataFrameIngestor(implementerId).Should().BeSameAs(implementer);
        router.ResolveDataFrameIngestor(telemetryOnlyId).Should().BeNull();
        router.ResolveDataFrameIngestor(notLoadedId).Should().BeNull();
    }

    [Fact]
    public void ResolveObservationConsumer_returns_the_consumer_only_when_the_loaded_plugin_implements_it()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var router = new PluginDataFrameRouter(manager, () => FixedPoolHostRefusals.Never());

        var implementerId = Guid.NewGuid();
        var ingestorOnlyId = Guid.NewGuid();
        var notLoadedId = Guid.NewGuid();

        var implementer = Substitute.For<IReevePlugin, IAdapterObservationConsumer>();
        manager.GetLoadedPlugin(implementerId).Returns(implementer);
        manager.GetLoadedPlugin(ingestorOnlyId).Returns(Substitute.For<IReevePlugin, IAdapterDataFrameIngestor>());
        manager.GetLoadedPlugin(notLoadedId).Returns((IReevePlugin?)null);

        router.ResolveObservationConsumer(implementerId).Should().BeSameAs(implementer);
        router.ResolveObservationConsumer(ingestorOnlyId).Should().BeNull();
        router.ResolveObservationConsumer(notLoadedId).Should().BeNull();
    }

    [Fact]
    public void An_in_process_plugin_s_version_is_read_from_its_assembly()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var router = new PluginDataFrameRouter(manager, () => FixedPoolHostRefusals.Never());
        var loadedId = Guid.NewGuid();
        var notLoadedId = Guid.NewGuid();
        manager.GetLoadedPlugin(loadedId).Returns(new VersionedPlugin());
        manager.GetLoadedPlugin(notLoadedId).Returns((IReevePlugin?)null);

        var expected = typeof(VersionedPlugin).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        expected.Should().NotBeNullOrEmpty();
        router.GetPluginVersion(loadedId).Should().Be(expected);
        router.GetPluginVersion(notLoadedId).Should().BeNull();
    }

    [Fact]
    public async Task A_pooled_instance_s_version_is_the_one_its_pool_reported()
    {
        await using var rig = await PooledRig.StartAsync();
        var pooled = rig.NewInstance();
        var notStarted = rig.NewInstance();
        await pooled.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the pooled start");
        var manager = Substitute.For<IPluginInstanceManager>();
        var router = new PluginDataFrameRouter(manager, () => FixedPoolHostRefusals.Never());
        manager.GetLoadedPlugin(pooled.InstanceId).Returns(pooled.Plugin);
        manager.GetLoadedPlugin(notStarted.InstanceId).Returns(notStarted.Plugin);

        var reported = System.Diagnostics.FileVersionInfo.GetVersionInfo(PoolFixtureAssemblies.PathOf("PluginForPool")).ProductVersion;
        var backend = typeof(PluginDataFrameRouter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        reported.Should().NotBeNullOrEmpty().And.NotBe(backend);
        router.GetPluginVersion(pooled.InstanceId).Should().Be(reported);
        router.GetPluginVersion(notStarted.InstanceId).Should().BeNull();
    }

    [Fact]
    public void The_no_op_router_resolves_no_consumer_and_no_version()
    {
        var router = new NoPluginDataFrameRouter();

        router.ResolveObservationConsumer(Guid.NewGuid()).Should().BeNull();
        router.GetPluginVersion(Guid.NewGuid()).Should().BeNull();
    }

    [Fact]
    public async Task Plugin_specific_data_frame_is_forwarded_to_the_owning_plugins_frame_ingestor()
    {
        var frameIngestor = Substitute.For<IAdapterDataFrameIngestor>();
        var (sink, pipeline, _, router, logger, _) = Build();
        router.ResolveDataFrameIngestor(ModuleInstanceId).Returns(frameIngestor);

        var payload = JsonElement.Parse("""{"nodeId":42,"eventId":6,"payload":{"buttonIndex":1}}""");
        await sink.OnDataAsync(
            WorkloadInstanceId,
            new SessionEnvelope("m1", SessionFrameType.Data, payload, "matterClusterEvent"),
            CancellationToken.None);

        await frameIngestor.Received(1).IngestAdapterDataFrameAsync(
            "matterClusterEvent",
            Arg.Is<string>(json => json.Contains("\"buttonIndex\":1")),
            Arg.Any<CancellationToken>());
        await pipeline.DidNotReceiveWithAnyArgs().DeviceStateChangedAsync(default!, default!, default!);
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task Unclaimed_data_kind_is_dropped_but_warned_exactly_once_per_kind()
    {
        var (sink, _, _, router, logger, _) = Build();
        router.ResolveDataFrameIngestor(ModuleInstanceId).Returns((IAdapterDataFrameIngestor?)null);

        var frame = new SessionEnvelope("m1", SessionFrameType.Data, JsonElement.Parse("{}"), "matterClusterEvent");
        await sink.OnDataAsync(WorkloadInstanceId, frame, CancellationToken.None);
        await sink.OnDataAsync(WorkloadInstanceId, frame, CancellationToken.None);
        await sink.OnDataAsync(WorkloadInstanceId, frame, CancellationToken.None);

        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        warnings.Should().HaveCount(1);
        warnings[0].Message.Should().Contain("matterClusterEvent");

        await sink.OnDataAsync(
            WorkloadInstanceId,
            new SessionEnvelope("m2", SessionFrameType.Data, JsonElement.Parse("{}"), "matterThreadStatus"),
            CancellationToken.None);
        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(2);
    }

    [Fact]
    public async Task Routed_kind_clears_its_latch_and_instance_suppression_for_a_later_episode()
    {
        var (sink, _, _, router, logger, _) = Build();
        router.ResolveDataFrameIngestor(ModuleInstanceId).Returns((IAdapterDataFrameIngestor?)null);
        var payload = JsonElement.Parse("{}");
        await sink.OnDataAsync(WorkloadInstanceId, new SessionEnvelope("m1", SessionFrameType.Data, payload, "recovering"), CancellationToken.None);
        var cap = DevicePipelineWorkloadSessionSink.MaxUnclaimedDataKindWarnings;
        for (var i = 0; i < cap; i++)
            await sink.OnDataAsync(WorkloadInstanceId, new SessionEnvelope("m1", SessionFrameType.Data, payload, $"filler-{i}"), CancellationToken.None);
        logger.Entries.Count(e => e.Message.Contains("cap reached")).Should().Be(1);

        router.ResolveDataFrameIngestor(ModuleInstanceId).Returns(Substitute.For<IAdapterDataFrameIngestor>());
        await sink.OnDataAsync(WorkloadInstanceId, new SessionEnvelope("m1", SessionFrameType.Data, payload, "recovering"), CancellationToken.None);
        sink.UnclaimedDataKindWarningCount.Should().Be(cap - 1);

        router.ResolveDataFrameIngestor(ModuleInstanceId).Returns((IAdapterDataFrameIngestor?)null);
        await sink.OnDataAsync(WorkloadInstanceId, new SessionEnvelope("m1", SessionFrameType.Data, payload, "later"), CancellationToken.None);
        await sink.OnDataAsync(WorkloadInstanceId, new SessionEnvelope("m1", SessionFrameType.Data, payload, "over-cap-again"), CancellationToken.None);
        logger.Entries.Count(e => e.Message.Contains("cap reached")).Should().Be(2);
    }

    [Fact]
    public async Task Overlong_unclaimed_data_kind_is_not_latched_and_has_a_distinct_warning()
    {
        var (sink, _, _, router, logger, _) = Build();
        router.ResolveDataFrameIngestor(ModuleInstanceId).Returns((IAdapterDataFrameIngestor?)null);
        var kind = new string('x', DevicePipelineWorkloadSessionSink.MaxUnclaimedDataKindLength + 1);
        var frame = new SessionEnvelope("m1", SessionFrameType.Data, JsonElement.Parse("{}"), kind);
        await sink.OnDataAsync(WorkloadInstanceId, frame, CancellationToken.None);
        await sink.OnDataAsync(WorkloadInstanceId, frame, CancellationToken.None);
        sink.UnclaimedDataKindWarningCount.Should().Be(0);
        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(1);
        logger.Entries.Should().Contain(e => e.Message.Contains("over-long unclaimed DATA kind"));
        logger.Entries.Should().NotContain(e => e.Message.Contains("warning cap reached"));
    }

    [Fact]
    public async Task Claimed_overlong_data_kind_is_routed_to_its_handler()
    {
        var handler = Substitute.For<IAdapterDataFrameIngestor>();
        var (sink, _, _, router, _, _) = Build();
        router.ResolveDataFrameIngestor(ModuleInstanceId).Returns(handler);
        var kind = new string('x', DevicePipelineWorkloadSessionSink.MaxUnclaimedDataKindLength + 1);
        var payload = JsonElement.Parse("{}");

        await sink.OnDataAsync(WorkloadInstanceId, new SessionEnvelope("m1", SessionFrameType.Data, payload, kind), CancellationToken.None);

        await handler.Received(1).IngestAdapterDataFrameAsync(kind, "{}", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unclaimed_data_kind_latches_stay_bounded_and_an_instance_over_its_cap_warns_once_then_goes_quiet()
    {
        var (sink, _, _, router, logger, _) = Build();
        router.ResolveDataFrameIngestor(ModuleInstanceId).Returns((IAdapterDataFrameIngestor?)null);
        var cap = DevicePipelineWorkloadSessionSink.MaxUnclaimedDataKindWarnings;
        for (var i = 0; i < cap + 100; i++)
            await sink.OnDataAsync(WorkloadInstanceId, new SessionEnvelope("m1", SessionFrameType.Data,
                JsonElement.Parse("{}"), $"kind-{i}"), CancellationToken.None);
        sink.UnclaimedDataKindWarningCount.Should().Be(cap);
        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(cap + 1);
        logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("cap reached")).Should().Be(1);

        for (var i = 0; i < cap + 100; i++)
            await sink.OnDataAsync(WorkloadInstanceId, new SessionEnvelope("m1", SessionFrameType.Data,
                JsonElement.Parse("{}"), i % 2 == 0 ? $"kind-{i}" : "kind-recent"), CancellationToken.None);
        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(cap + 1);
    }

    [Fact]
    public async Task ResolveTargetAsync_reuses_the_owner_cache_and_adds_no_second_repository_read()
    {
        var workload = Guid.NewGuid();
        var pluginInstance = Guid.NewGuid();
        var repo = new SpyWorkloadInstanceRepository(
            WorkloadInstance.Create(workload, pluginInstance, ModuleId, WorkloadId, DateTimeOffset.UnixEpoch));
        var services = new ServiceCollection();
        var clock = new TestClock();
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(IngestViewCaching.Standalone(clock));
        services.AddScoped<IWorkloadInstanceRepository>(_ => repo);
        var provider = services.BuildServiceProvider();

        var resolver = new WorkloadDeviceIngestionResolver(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            clock,
            NullLoggerFactory.Instance,
            new NoOpOwnershipIndex());
        await using var _ = resolver;

        var target1 = await resolver.ResolveTargetAsync(workload);
        var target2 = await resolver.ResolveTargetAsync(workload);
        var sinkOnly = await resolver.ResolveAsync(workload);

        target1.Should().NotBeNull();
        target1!.Value.ModuleInstanceId.Should().Be(pluginInstance);
        target1.Value.ModuleId.Should().Be(ModuleId);
        target1.Value.WorkloadId.Should().Be(WorkloadId);
        target2!.Value.WorkloadId.Should().Be(WorkloadId);
        target2!.Value.Sink.Should().BeSameAs(target1.Value.Sink);
        sinkOnly.Should().BeSameAs(target1.Value.Sink);
        repo.LookedUp.Count(id => id == workload).Should().Be(1, "the owner mapping is read once then served from cache");
    }

    private sealed class VersionedPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingLogger : ILogger<DevicePipelineWorkloadSessionSink>
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = new();
        public string AllText => string.Join("\n", Entries.Select(e => e.Message));

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add((logLevel, eventId, formatter(state, exception)));
            }
        }
    }

    private sealed class SpyWorkloadInstanceRepository(params WorkloadInstance[] rows) : IWorkloadInstanceRepository
    {
        private readonly Dictionary<Guid, WorkloadInstance> _rows = rows.ToDictionary(r => r.Id);
        public List<Guid> LookedUp { get; } = new();

        public Task<WorkloadInstance?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        {
            LookedUp.Add(id);
            return Task.FromResult(_rows.GetValueOrDefault(id));
        }

        public Task<WorkloadInstance?> GetByWorkloadAsync(Guid pluginInstanceId, string workloadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkloadInstance>> ListByPluginInstanceAsync(Guid pluginInstanceId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkloadInstance>> ListByStateAsync(WorkloadInstanceState state, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<WorkloadInstance>> ListAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyDictionary<WorkloadInstanceState, int>> CountByStateAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AddAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UpdateAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> TrySetRestoreBindingUnresolvedAsync(Guid workloadInstanceId, DateTimeOffset nowUtc, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(WorkloadInstance instance, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class TestClock : ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private sealed class NoOpOwnershipIndex : IPluginDeviceOwnershipIndex
    {
        public bool TryGet(Guid pluginInstanceId, string externalId, out OwnedDevice owned) { owned = default; return false; }
        public bool TryGetByLogicalId(Guid logicalDeviceId, out OwnedDevice owned) { owned = default; return false; }
        public bool TryGetSource(Guid logicalDeviceId, string externalId, out OwnedDevice owned) { owned = default; return false; }
        public void Upsert(string externalId, OwnedDevice owned) { }
        public void Remove(Guid pluginInstanceId, string externalId) { }
    }
}
