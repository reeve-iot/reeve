using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class ObservationFollowSetRemoteOwnerTests : PluginInstanceManagerExitTestBase
{
    [Fact]
    public async Task A_workload_whose_owner_runs_only_in_a_pool_another_backend_hosts_is_not_followed_here()
    {
        var rig = new RemotePluginRig(InstanceContracts.AdapterTelemetry, InstanceContracts.AdapterDataFrames);
        var remotes = new FakeRemotePlugins();
        var owner = rig.Forward.InstanceId;
        remotes.Add(new RemotePlugin(owner, RemotePluginRig.TypeId, PoolForwardRig.PoolId, false, rig.Plugin));
        var coordination = Substitute.For<IOwnershipCoordinationMode>();
        coordination.IsClustered.Returns(true);
        var replicas = new ControllableReplicas();
        var manager = NewManager(
            registryFactory: rig.Factory, registryTypeId: RemotePluginRig.TypeId,
            poolHostRule: new PoolHostRule(coordination, TestPoolLaunches.Child(), replicas, rig.Assignments), remotePlugins: () => remotes);
        var optIns = Substitute.For<IObservationOptInResolver>();
        var workload = Guid.NewGuid();
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
            [WorkloadInstance.Create(workload, owner, "acme/adapter", "wl-1", DateTimeOffset.UnixEpoch)]));
        var services = new ServiceCollection();
        services.AddScoped(_ => repository);
        var metrics = ObservationTestTelemetry.Metrics();
        var options = Options.Create(new WorkloadObservationReplicationOptions());
        var time = TimeProvider.System;
        var followSet = new ObservationFollowSet(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), new PluginDataFrameRouter(manager, () => FixedPoolHostRefusals.Never()), optIns,
            new RedisObservationStore(Substitute.For<IConnectionMultiplexer>(), metrics, NullLogger<RedisObservationStore>.Instance),
            new ObservationLocalSessions(time),
            new ObservationDispatchGate(options, time, metrics, NullLogger<ObservationDispatchGate>.Instance),
            Substitute.For<IWorkloadSessionRegistry>(), options, time, metrics, NullLoggerFactory.Instance);

        await followSet.RefreshAsync(CancellationToken.None);

        followSet.Instances.Should().BeEmpty();
        await optIns.DidNotReceiveWithAnyArgs().ResolveAsync(default, default);
        await followSet.DisposeAsync();
    }
}
