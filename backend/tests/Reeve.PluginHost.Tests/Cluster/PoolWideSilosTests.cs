using System.Net;
using AwesomeAssertions;
using Orleans.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Envelope;
using Reeve.PluginHost.Grains;
using Reeve.PluginHost.Tests.Egress;
using Xunit;

namespace Reeve.PluginHost.Tests.Cluster;

public sealed class PoolWideSilosTests
{
    private const string Fixture = PoolWideSilos.Fixture;
    private const string PoolId = "pool-wide";

    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task A_block_lists_the_output_instance_of_the_other_silo_next_to_its_own()
    {
        await using var silos = await PoolWideSilos.StartAsync();
        var onPeer = await PoolWideSilos.StartedAsync(silos.Peer);
        var onObserver = await PoolWideSilos.StartedAsync(silos.Observer);
        silos.Observations.Report(PoolWideSilos.Observed(onObserver), PoolWideSilos.Observed(onPeer));
        var locator = await silos.LocatorOfAScopeOnTheObserverAsync();

        var found = await Task.Run(locator.GetOutputPlugins).WaitAsync(HangGuard);

        found.Select(entry => entry.InstanceId).Should().BeEquivalentTo([onObserver, onPeer]);
        silos.Observer.Rig.Host.InstanceIds.Should().NotContain(onPeer);
    }

    [Fact]
    public async Task The_instance_of_the_other_silo_answers_a_notification_through_the_pool_grain()
    {
        await using var silos = await PoolWideSilos.StartAsync();
        var onPeer = await PoolWideSilos.StartedAsync(silos.Peer);
        silos.Observations.Report(PoolWideSilos.Observed(onPeer));
        var locator = await silos.LocatorOfAScopeOnTheObserverAsync();

        var sink = (await Task.Run(locator.GetOutputPlugins).WaitAsync(HangGuard)).Single().Plugin.Should().BeAssignableTo<INotificationSink>().Which;
        var results = await sink.TestNotificationAsync("title", "message").WaitAsync(HangGuard);

        results.Should().ContainSingle().Which.ChannelName.Should().Be("fixture");
    }

    [Fact]
    public async Task An_instance_on_a_silo_that_is_gone_is_left_out_while_the_others_are_listed()
    {
        await using var silos = await PoolWideSilos.StartAsync();
        var onPeer = await PoolWideSilos.StartedAsync(silos.Peer);
        var onObserver = await PoolWideSilos.StartedAsync(silos.Observer);
        silos.Observations.Report(PoolWideSilos.Observed(onObserver), PoolWideSilos.Observed(onPeer));
        var locator = await silos.LocatorOfAScopeOnTheObserverAsync();
        await silos.StopPeerAsync();

        var found = await Task.Run(locator.GetOutputPlugins).WaitAsync(HangGuard);

        found.Select(entry => entry.InstanceId).Should().Equal(onObserver);
    }

    [Fact]
    public async Task A_release_unloads_the_type_on_both_silos()
    {
        await using var silos = await PoolWideSilos.StartAsync();
        await LoadedAsync(silos.Observer);
        await LoadedAsync(silos.Peer);
        silos.Observer.Rig.Types.ContextCount.Should().Be(1);
        silos.Peer.Rig.Types.ContextCount.Should().Be(1);

        await silos.Observer.Grains.GetGrain<IPoolSupervisorGrain>(PoolId).ReleaseType(Fixture).WaitAsync(HangGuard);

        silos.Observer.Rig.Types.ContextCount.Should().Be(0);
        silos.Peer.Rig.Types.ContextCount.Should().Be(0);
    }

    [Fact]
    public async Task A_release_grain_acts_only_on_the_silo_named_by_its_key()
    {
        await using var silos = await PoolWideSilos.StartAsync();
        await LoadedAsync(silos.Observer);
        await LoadedAsync(silos.Peer);

        var result = await silos.Observer.Grains.GetGrain<ISiloTypeReleaseGrain>(silos.Peer.Address.ToParsableString()).Release(Fixture).WaitAsync(HangGuard);

        result.Should().BeOfType<CallResult.Ok>();
        silos.Peer.Rig.Types.ContextCount.Should().Be(0);
        silos.Observer.Rig.Types.ContextCount.Should().Be(1);
    }

    [Fact]
    public async Task A_release_for_a_silo_that_is_not_in_the_cluster_is_not_answered_with_success()
    {
        await using var silos = await PoolWideSilos.StartAsync();
        var absent = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 1), 1);

        var result = await new GrainSiloReleases(silos.Observer.Grains, TimeProvider.System).ReleaseAsync(absent, Fixture, TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(HangGuard);

        result.Should().NotBeOfType<CallResult.Ok>();
    }

    private static async Task LoadedAsync(FlowStepSilo silo)
    {
        var binding = Guid.NewGuid();
        await Guarded.For(silo.Rig.OpenScopeAsync(binding), "the scope opening");
        await Guarded.For(silo.Rig.CloseScopeAsync(binding), "the scope closing");
    }
}
