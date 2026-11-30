using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationOptInResolverTests
{
    private static readonly Guid InstanceId = Guid.NewGuid();
    private static readonly Guid ModuleInstanceId = Guid.NewGuid();
    private const string ModuleId = "acme/adapter";
    private const string Version = "4.5.6";

    private readonly IWorkloadDeviceIngestionResolver _targets = Substitute.For<IWorkloadDeviceIngestionResolver>();
    private readonly IPluginDataFrameRouter _router = Substitute.For<IPluginDataFrameRouter>();
    private readonly RecordingLogger _logger = new();

    private ObservationOptInResolver Build(bool? enabled = true, bool multiReplica = true)
    {
        var mode = ObservationReplicationTestMode.Create(enabled ?? multiReplica);
        return new(mode, _targets, _router, _logger);
    }

    private void TargetResolves(Guid moduleInstanceId)
    {
        var target = new WorkloadIngestionTarget(Substitute.For<IDeviceEventSink>(), moduleInstanceId, ModuleId, "wl-1");
        _targets.ResolveTargetAsync(InstanceId, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadIngestionTarget?>(target));
    }

    private static IAdapterObservationConsumer Consumer(IReadOnlySet<string> kinds, ObservedTelemetry telemetry)
    {
        var consumer = Substitute.For<IAdapterObservationConsumer>();
        consumer.ObservedDataKinds.Returns(kinds);
        consumer.ObservedTelemetry.Returns(telemetry);
        return consumer;
    }

    [Fact]
    public async Task Disabled_replication_is_off_without_resolving_anything()
    {
        TargetResolves(ModuleInstanceId);
        var consumer = Consumer(new HashSet<string> { "a" }, ObservedTelemetry.State);
        _router.ResolveObservationConsumer(ModuleInstanceId).Returns(consumer);

        var optIn = await Build(enabled: false).ResolveAsync(InstanceId, CancellationToken.None);

        optIn.Should().BeSameAs(ObservationOptIn.Off);
        await _targets.DidNotReceiveWithAnyArgs().ResolveTargetAsync(default, default);
    }

    [Fact]
    public async Task An_unset_flag_on_one_replica_replicates_nothing()
    {
        TargetResolves(ModuleInstanceId);
        var consumer = Consumer(new HashSet<string> { "a" }, ObservedTelemetry.State);
        _router.ResolveObservationConsumer(ModuleInstanceId).Returns(consumer);

        var optIn = await Build(enabled: null, multiReplica: false).ResolveAsync(InstanceId, CancellationToken.None);

        optIn.Should().BeSameAs(ObservationOptIn.Off);
        await _targets.DidNotReceiveWithAnyArgs().ResolveTargetAsync(default, default);
    }

    [Fact]
    public async Task An_unset_flag_on_a_scaled_out_deployment_replicates()
    {
        TargetResolves(ModuleInstanceId);
        var consumer = Consumer(new HashSet<string> { "a" }, ObservedTelemetry.State);
        _router.ResolveObservationConsumer(ModuleInstanceId).Returns(consumer);

        var optIn = await Build(enabled: null, multiReplica: true).ResolveAsync(InstanceId, CancellationToken.None);

        optIn.Should().NotBeSameAs(ObservationOptIn.Off);
        optIn.IsOff.Should().BeFalse();
    }

    [Fact]
    public async Task An_operator_who_turned_it_off_keeps_it_off_after_scaling_out()
    {
        TargetResolves(ModuleInstanceId);
        var consumer = Consumer(new HashSet<string> { "a" }, ObservedTelemetry.State);
        _router.ResolveObservationConsumer(ModuleInstanceId).Returns(consumer);

        var optIn = await Build(enabled: false, multiReplica: true).ResolveAsync(InstanceId, CancellationToken.None);

        optIn.Should().BeSameAs(ObservationOptIn.Off);
        await _targets.DidNotReceiveWithAnyArgs().ResolveTargetAsync(default, default);
    }

    [Fact]
    public async Task The_workload_id_comes_from_the_row_whether_or_not_the_plugin_consumes_anything()
    {
        TargetResolves(ModuleInstanceId);

        (await Build().ResolveWorkloadIdAsync(InstanceId, CancellationToken.None)).Should().Be("wl-1");
        _router.DidNotReceiveWithAnyArgs().ResolveObservationConsumer(default);
    }

    [Fact]
    public async Task No_target_has_no_workload_id()
    {
        _targets.ResolveTargetAsync(InstanceId, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadIngestionTarget?>((WorkloadIngestionTarget?)null));

        (await Build().ResolveWorkloadIdAsync(InstanceId, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task No_target_is_off()
    {
        _targets.ResolveTargetAsync(InstanceId, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadIngestionTarget?>((WorkloadIngestionTarget?)null));

        (await Build().ResolveAsync(InstanceId, CancellationToken.None)).Should().BeSameAs(ObservationOptIn.Off);
    }

    [Fact]
    public async Task A_target_without_an_owner_identity_is_off()
    {
        TargetResolves(Guid.Empty);
        var consumer = Consumer(new HashSet<string> { "a" }, ObservedTelemetry.State);
        _router.ResolveObservationConsumer(Guid.Empty).Returns(consumer);

        (await Build().ResolveAsync(InstanceId, CancellationToken.None)).Should().BeSameAs(ObservationOptIn.Off);
    }

    [Fact]
    public async Task No_consumer_is_off()
    {
        TargetResolves(ModuleInstanceId);
        _router.ResolveObservationConsumer(ModuleInstanceId).Returns((IAdapterObservationConsumer?)null);

        (await Build().ResolveAsync(InstanceId, CancellationToken.None)).Should().BeSameAs(ObservationOptIn.Off);
    }

    [Fact]
    public async Task A_throwing_consumer_is_off_and_warned_once()
    {
        TargetResolves(ModuleInstanceId);
        var consumer = Substitute.For<IAdapterObservationConsumer>();
        consumer.ObservedDataKinds.Returns(_ => throw new InvalidOperationException("broken plugin"));
        _router.ResolveObservationConsumer(ModuleInstanceId).Returns(consumer);
        var resolver = Build();

        (await resolver.ResolveAsync(InstanceId, CancellationToken.None)).Should().BeSameAs(ObservationOptIn.Off);
        (await resolver.ResolveAsync(InstanceId, CancellationToken.None)).Should().BeSameAs(ObservationOptIn.Off);

        _logger.Levels.Count(l => l == LogLevel.Warning).Should().Be(1);
    }

    [Fact]
    public async Task A_consumer_resolves_to_the_opt_in_of_its_plugin_and_version()
    {
        TargetResolves(ModuleInstanceId);
        var kinds = new HashSet<string> { "matterClusterEvent" };
        var consumer = Consumer(kinds, ObservedTelemetry.State);
        _router.ResolveObservationConsumer(ModuleInstanceId).Returns(consumer);
        _router.GetPluginVersion(ModuleInstanceId).Returns(Version);

        var optIn = await Build().ResolveAsync(InstanceId, CancellationToken.None);

        optIn.IsOff.Should().BeFalse();
        optIn.Opt.Should().Be(ObservationOptIn.From(kinds, ObservedTelemetry.State, ModuleId, Version).Opt);
        optIn.Opt.Should().NotBe(ObservationOptIn.From(kinds, ObservedTelemetry.State, ModuleId, "other").Opt);
    }

    private sealed class RecordingLogger : ILogger<ObservationOptInResolver>
    {
        private readonly List<LogLevel> _levels = [];

        public IReadOnlyList<LogLevel> Levels
        {
            get { lock (_levels) return _levels.ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_levels) _levels.Add(logLevel);
        }
    }
}
