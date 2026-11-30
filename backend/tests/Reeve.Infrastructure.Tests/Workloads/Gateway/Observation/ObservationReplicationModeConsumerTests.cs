using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationReplicationModeConsumerTests
{
    [Fact]
    public async Task Reader_polls_shared_streams_when_enabled_and_stays_off_when_disabled()
    {
        var disabled = BuildReader(enabled: false);
        using var disabledProvider = disabled.Provider;
        await disabled.Reader.StartAsync(CancellationToken.None);
        await disabled.Reader.RefreshNowAsync(CancellationToken.None);
        await disabled.Reader.StopAsync(CancellationToken.None);
        disabled.DatabaseReads().Should().Be(0);

        var enabled = BuildReader(enabled: true);
        using var enabledProvider = enabled.Provider;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await enabled.Reader.StartAsync(timeout.Token);
        await enabled.Reader.RefreshNowAsync(timeout.Token);
        await enabled.Reader.StopAsync(CancellationToken.None);
        enabled.DatabaseReads().Should().BeGreaterThan(1,
            "a full reader round extends liveness and reads the shared instance cursor");
    }

    [Fact]
    public async Task Sweeper_runs_the_shared_store_path_only_when_replication_is_enabled()
    {
        var disabled = BuildSweeper(enabled: false);
        await disabled.Sweeper.SweepAsync(CancellationToken.None);
        disabled.DatabaseReads().Should().Be(0);
        disabled.Sweeper.Sweeps.Should().Be(0);

        var enabled = BuildSweeper(enabled: true);
        await enabled.Sweeper.SweepAsync(CancellationToken.None);
        enabled.DatabaseReads().Should().BeGreaterThan(0,
            "an enabled sweep checks the shared liveness key before scanning observation state");
    }

    private static (ObservationReaderService Reader, Func<int> DatabaseReads, ServiceProvider Provider) BuildReader(bool enabled)
    {
        var metrics = ObservationTestTelemetry.Metrics();
        var options = Options.Create(new WorkloadObservationReplicationOptions());
        var (store, databaseReads) = Store(metrics);
        var time = TimeProvider.System;
        var instanceId = Guid.NewGuid();
        var pluginInstanceId = Guid.NewGuid();
        var consumer = Substitute.For<IAdapterObservationConsumer>();
        consumer.ObservedDataKinds.Returns(new HashSet<string> { "reading" });
        consumer.ObservedTelemetry.Returns(ObservedTelemetry.None);
        var router = Substitute.For<IPluginDataFrameRouter>();
        router.IsInstanceLoaded(pluginInstanceId).Returns(true);
        router.ResolveObservationConsumer(pluginInstanceId).Returns(consumer);
        router.ResolvePluginIncarnation(pluginInstanceId).Returns(new Reeve.Infrastructure.Plugins.PluginIncarnation(ObservationTestPlugin.Of(consumer), 1));
        var optIns = Substitute.For<IObservationOptInResolver>();
        optIns.ResolveConsumerAsync(instanceId, Arg.Any<CancellationToken>()).Returns(new ValueTask<ObservationConsumerTarget?>(
            new ObservationConsumerTarget(new Reeve.PluginAbstractions.WorkloadInstanceRef(instanceId, "wl-1"), pluginInstanceId, 1, consumer)));
        optIns.ResolveAsync(instanceId, Arg.Any<CancellationToken>()).Returns(
            new ValueTask<ObservationOptIn>(ObservationOptIn.From(new HashSet<string> { "reading" },
                ObservedTelemetry.None, "acme/adapter", "1.0.0")));
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromResult<IReadOnlyList<WorkloadInstance>>(
                [WorkloadInstance.Create(instanceId, pluginInstanceId, "acme/adapter", "wl-1", DateTimeOffset.UnixEpoch)]));
        var services = new ServiceCollection();
        services.AddScoped(_ => repository);
        var provider = services.BuildServiceProvider();
        var followSet = new ObservationFollowSet(provider.GetRequiredService<IServiceScopeFactory>(), router, optIns,
            store, new ObservationLocalSessions(time), new ObservationDispatchGate(options, time, metrics,
                NullLogger<ObservationDispatchGate>.Instance), Substitute.For<IWorkloadSessionRegistry>(), options,
            time, metrics, NullLoggerFactory.Instance);
        var shares = new ObservationShareProvider(_ => Task.FromResult(1L), options,
            time, metrics,
            NullLogger<ObservationShareProvider>.Instance);
        var reader = new ObservationReaderService(ObservationReplicationTestMode.Create(enabled), followSet, store,
            shares, Substitute.For<IClusterBus>(), options, time, metrics,
            NullLogger<ObservationReaderService>.Instance);
        return (reader, databaseReads, provider);
    }

    private static (ObservationSweeper Sweeper, Func<int> DatabaseReads) BuildSweeper(bool enabled)
    {
        var metrics = ObservationTestTelemetry.Metrics();
        var time = TimeProvider.System;
        var options = Options.Create(new WorkloadObservationReplicationOptions());
        var (store, databaseReads) = Store(metrics);
        var shares = new ObservationShareProvider(_ => Task.FromResult(0L), options,
            time, metrics,
            NullLogger<ObservationShareProvider>.Instance);
        var sweeper = new ObservationSweeper(ObservationReplicationTestMode.Create(enabled), store, shares,
            Substitute.For<IWorkloadSessionRegistry>(), options, time, metrics,
            NullLogger<ObservationSweeper>.Instance);
        return (sweeper, databaseReads);
    }

    private static (RedisObservationStore Store, Func<int> DatabaseReads) Store(ObservationMetrics metrics)
    {
        var calls = 0;
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(_ =>
        {
            Interlocked.Increment(ref calls);
            return Substitute.For<IDatabase>();
        });
        return (new RedisObservationStore(multiplexer, metrics, NullLogger<RedisObservationStore>.Instance),
            () => Volatile.Read(ref calls));
    }
}
