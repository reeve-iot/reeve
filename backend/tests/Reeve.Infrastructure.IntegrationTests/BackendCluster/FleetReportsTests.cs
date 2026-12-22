using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Fleet;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class FleetReportsTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        cluster = await BackendTestCluster.StartAsync(2, new SiloSetup(
            (services, _) =>
            {
                services.AddClusterBus();
                services.AddSingleton<Lifetime>();
                services.AddSingleton<IHostApplicationLifetime>(main => main.GetRequiredService<Lifetime>());
                services.AddReplicaRequestHandler<FullReportHandler, ReadReplicaReport, ReplicaStatusReport>();
                services.AddReplicaRequestHandler<StopReplicaHandler, StopReplica, StopAccepted>();
                services.AddSingleton<IFleetReports, FleetReports>();
            },
            BackendSilo.GrainAssemblies));
        await Spin.UntilAsync(
            () => cluster.Silos.All(silo => silo.Replicas.Active.Count == 2), Generous, "the replicas did not see each other");
    }

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task Each_replica_reads_the_whole_report_of_the_other_one()
    {
        foreach (var silo in cluster.Silos)
        {
            var fleet = await ReadAsync(silo);

            fleet.Silent.Should().BeEmpty();
            fleet.Active.Should().Equal("replica-0", "replica-1");
            fleet.Reports["replica-0"].Should().BeEquivalentTo(FullReportHandler.ReportOf("replica-0"));
            fleet.Reports["replica-1"].Should().BeEquivalentTo(FullReportHandler.ReportOf("replica-1"));
        }
    }

    [Fact]
    public async Task A_replica_that_was_killed_holds_up_no_read_and_leaves_the_list()
    {
        await cluster.StopUngracefullyAsync(cluster.Silos[1]);

        (await ReadAsync(cluster.Silos[0])).Reports.Keys.Should().Equal("replica-0");

        await Spin.UntilAsync(
            () => cluster.Silos[0].Replicas.Active.Count == 1, Generous, "the killed replica stayed in the list");
        (await ReadAsync(cluster.Silos[0])).Active.Should().Equal("replica-0");
    }

    [Fact]
    public async Task A_stop_is_answered_and_reaches_only_the_replica_it_names()
    {
        var answer = await cluster.Silos[0].Main.GetRequiredService<IReplicaRequests>()
            .AskAsync<StopReplica, StopAccepted>("replica-1", new StopReplica("admin"), Generous, CancellationToken.None);

        answer.Should().BeOfType<ReplicaAnswer<StopAccepted>.Answered>();
        await cluster.Silos[1].Main.GetRequiredService<Lifetime>().Stopped.WaitAsync(Generous);
        cluster.Silos[0].Main.GetRequiredService<Lifetime>().Stopped.IsCompleted.Should().BeFalse();
    }

    private static Task<Fleet> ReadAsync(ClusterSilo silo) =>
        silo.Main.GetRequiredService<IFleetReports>().ReadAsync(CancellationToken.None).WaitAsync(Generous);

    private sealed class FullReportHandler(IBackendReplicas replicas) : IReplicaRequestHandler<ReadReplicaReport, ReplicaStatusReport>
    {
        private static readonly DateTimeOffset At = new(2026, 10, 9, 8, 0, 0, TimeSpan.Zero);

        private static readonly Guid Id = Guid.Parse("0b0f7c1e-7a55-4b0e-9a37-6d0c9b1d2f10");

        public Task<ReplicaStatusReport> HandleAsync(ReadReplicaReport request, CancellationToken ct) =>
            Task.FromResult(ReportOf(replicas.Self.ReplicaId));

        public static ReplicaStatusReport ReportOf(string replicaId) => new(
            replicaId,
            "1.0.0+test",
            At,
            false,
            null,
            true,
            [new FaultedPluginStatus(Id, "matter", "no module")],
            [new SecretWaitStatus(Id, "vault is sealed")],
            true,
            [new SecretProviderStatus("vault", "degraded", "timed out", At)],
            2,
            At,
            At,
            null,
            Id,
            [new PluginInstanceHealthStatus(Id, "Healthy", "fine", "running")],
            [new ManagedConfigurationError("egress", "invalid", At)],
            [new DeclaredSnapshotStatus("egress", "abc", null, [new UnresolvedSnapshotReference("Token", "vault:kv/app#token")])],
            [new ManagedConfigurationError("capabilities", "changed", At)],
            [new PoolClientFaultStatus("garage", PoolClientFaultKind.BuildMismatch, At, ["10.0.0.7:30000"], "old", "2", "1")],
            "http://replica.invalid:8080/");
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Stopped => stopped.Task;

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => stopped.TrySetResult();
    }
}
