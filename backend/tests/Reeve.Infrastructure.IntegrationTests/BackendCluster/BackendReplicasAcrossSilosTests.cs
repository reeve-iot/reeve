using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class BackendReplicasAcrossSilosTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(1, new SiloSetup { GrainAssemblies = BackendSilo.GrainAssemblies });

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task The_list_of_replicas_follows_a_joining_and_a_stopping_silo_and_carries_the_build()
    {
        var first = cluster.Silos[0].Replicas;
        var changes = 0;
        first.Changed += () => Interlocked.Increment(ref changes);
        first.Active.Should().Equal(first.Self);

        var second = await cluster.AddSiloAsync();
        await Spin.UntilAsync(() => Volatile.Read(ref changes) == 1, Generous, "the joining silo was not seen");

        first.Active.Should().BeEquivalentTo([first.Self, second.Replicas.Self]);
        first.Active.Should().OnlyContain(replica => replica.Build == BackendTestCluster.Build && replica.Address == "127.0.0.1");
        second.Replicas.Self.StartedAt.Should().BeAfter(first.Self.StartedAt.AddSeconds(-1));
        first.AddressOf(second.Replicas.Self.ReplicaId).Should().Be(second.Address);

        var stopped = second.Replicas.Self.ReplicaId;
        await cluster.StopAsync(second);
        await Spin.UntilAsync(() => Volatile.Read(ref changes) == 2, Generous, "the stopping silo was not seen");

        first.Active.Should().Equal(first.Self);
        first.AddressOf(stopped).Should().BeNull();
    }

    [Fact]
    public async Task A_joining_silo_describes_itself_as_the_others_see_it_from_the_moment_it_is_active()
    {
        ReplicaInfo? whenActive = null;

        await cluster.AddSiloAsync(new SiloSetup
        {
            GrainAssemblies = BackendSilo.GrainAssemblies,
            Silo = silo => silo.AddStartupTask((services, _) =>
            {
                whenActive = services.GetRequiredService<BackendReplicas>().Self;
                return Task.CompletedTask;
            }),
        });

        cluster.Silos[0].Replicas.Active.Should().Contain(whenActive!);
    }

    [Fact]
    public async Task A_grain_of_the_infrastructure_assembly_answers_on_the_production_allow_list_and_keeps_its_state_over_a_restart()
    {
        var before = cluster.Silos[0];
        await before.Grains.GetGrain<IBackendProbeGrain>("kept").Write("still here");
        await cluster.StopAsync(before);

        var after = await cluster.AddSiloAsync();

        (await after.Grains.GetGrain<IBackendProbeGrain>("kept").Read()).Should().Be("still here");
        (await after.Grains.GetGrain<IBackendProbeGrain>("never written").Read()).Should().BeNull();
    }
}
