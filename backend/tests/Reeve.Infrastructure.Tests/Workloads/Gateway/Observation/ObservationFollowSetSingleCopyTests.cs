using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationFollowSetSingleCopyTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Instance = Guid.NewGuid();

    private readonly IPluginDataFrameRouter _router = Substitute.For<IPluginDataFrameRouter>();
    private readonly IObservationOptInResolver _optIns = Substitute.For<IObservationOptInResolver>();
    private readonly ObservationFollowSet _followSet;

    public ObservationFollowSetSingleCopyTests()
    {
        var metrics = ObservationTestTelemetry.Metrics();
        var options = Options.Create(new WorkloadObservationReplicationOptions());
        var consumer = Substitute.For<IAdapterObservationConsumer>();
        consumer.ObservedDataKinds.Returns(new HashSet<string> { "reading" });
        consumer.ObservedTelemetry.Returns(ObservedTelemetry.None);
        _router.IsInstanceLoaded(Owner).Returns(true);
        _router.ResolveObservationConsumer(Owner).Returns(consumer);
        _router.ResolvePluginIncarnation(Owner).Returns(new PluginIncarnation(ObservationTestPlugin.Of(consumer), 1));
        var optIn = ObservationOptIn.From(new HashSet<string> { "reading" }, ObservedTelemetry.None, "acme/adapter", "1.0.0");
        _optIns.ResolveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new ValueTask<ObservationOptIn>(optIn));
        _optIns.ResolveConsumerAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
            new ValueTask<ObservationConsumerTarget?>(new ObservationConsumerTarget(
                new Reeve.PluginAbstractions.WorkloadInstanceRef(call.Arg<Guid>(), "wl-1"), Owner, 1, consumer)));
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
            [WorkloadInstance.Create(Instance, Owner, "acme/adapter", "wl-1", DateTimeOffset.UnixEpoch)]));
        var services = new ServiceCollection();
        services.AddScoped(_ => repository);
        var time = TimeProvider.System;
        _followSet = new ObservationFollowSet(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), _router, _optIns,
            new RedisObservationStore(Substitute.For<IConnectionMultiplexer>(), metrics, NullLogger<RedisObservationStore>.Instance),
            new ObservationLocalSessions(time),
            new ObservationDispatchGate(options, time, metrics, NullLogger<ObservationDispatchGate>.Instance),
            Substitute.For<IWorkloadSessionRegistry>(), options, time, metrics, NullLoggerFactory.Instance);
    }

    [Fact]
    public async Task A_workload_of_an_owner_that_is_not_a_single_copy_is_followed()
    {
        await _followSet.RefreshAsync(CancellationToken.None);

        _followSet.Instances.Should().Equal(Instance);
        await _followSet.DisposeAsync();
    }

    [Fact]
    public async Task A_workload_of_a_single_copy_owner_is_not_followed_and_its_opt_in_is_never_asked()
    {
        _router.IsSingleCopy(Owner).Returns(true);

        await _followSet.RefreshAsync(CancellationToken.None);

        _followSet.Instances.Should().BeEmpty();
        await _optIns.DidNotReceiveWithAnyArgs().ResolveAsync(default, default);
        await _followSet.DisposeAsync();
    }

    [Fact]
    public async Task A_standing_reader_goes_when_its_owner_becomes_a_single_copy()
    {
        await _followSet.RefreshAsync(CancellationToken.None);
        _followSet.Instances.Should().Equal(Instance);
        _router.IsSingleCopy(Owner).Returns(true);

        await _followSet.RefreshAsync(CancellationToken.None);

        _followSet.Instances.Should().BeEmpty();
        await _followSet.DisposeAsync();
    }
}
