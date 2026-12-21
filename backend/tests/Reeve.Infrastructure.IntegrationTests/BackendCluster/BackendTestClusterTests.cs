using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orleans;
using Orleans.Configuration;
using Orleans.Runtime;
using Orleans.Serialization.Configuration;
using Reeve.Infrastructure.BackendCluster;
using Reeve.PluginHost.Cluster;
using Reeve.PluginHost.Grains;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.BackendCluster;

[Collection("InfrastructureIntegration")]
public sealed class BackendTestClusterTests : IAsyncLifetime
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(2);

    private readonly ProbeRecorder recorder = new();

    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync() =>
        cluster = await BackendTestCluster.StartAsync(
            3,
            new SiloSetup(BridgeProbeServices.For(recorder), [typeof(BridgeProbeGrain).Assembly]));

    public async ValueTask DisposeAsync() => await cluster.DisposeAsync();

    [Fact]
    public async Task Three_silos_form_one_cluster_and_all_are_active_in_the_membership_table()
    {
        var names = await cluster.ActiveSiloNamesAsync();

        names.Should().BeEquivalentTo(cluster.Silos.Select(silo => silo.Name));
        names.Should().HaveCount(3);
    }

    [Fact]
    public async Task The_active_silo_count_follows_the_membership_as_a_silo_stops()
    {
        var survivor = cluster.Silos[0];
        var backend = Substitute.For<IBackendCluster>();
        backend.Grains.Returns(survivor.Grains);
        var silos = new BackendSilos(backend, TimeProvider.System);

        (await silos.CountActiveAsync(CancellationToken.None)).Should().Be(3);

        await cluster.StopUngracefullyAsync(cluster.Silos[2]);

        var counted = 0;
        await Spin.UntilAsync(
            async () =>
            {
                try
                {
                    counted = await silos.CountActiveAsync(CancellationToken.None);
                    return counted == 2;
                }
                catch (Exception)
                {
                    return false;
                }
            },
            Generous,
            "the stopped silo was still counted as active");
        counted.Should().Be(2);
    }

    [Fact]
    public async Task A_silo_that_stopped_gracefully_has_left_the_active_count_when_its_stop_returns()
    {
        var backend = Substitute.For<IBackendCluster>();
        backend.Grains.Returns(cluster.Silos[0].Grains);
        var silos = new BackendSilos(backend, TimeProvider.System);
        (await silos.CountActiveAsync(CancellationToken.None)).Should().Be(3);

        await cluster.StopGracefullyAsync(cluster.Silos[2]);

        (await silos.CountActiveAsync(CancellationToken.None)).Should().Be(2);
    }

    [Fact]
    public async Task A_grain_reaches_the_main_host_singleton_and_a_scoped_service_of_the_silo_it_runs_on()
    {
        var caller = cluster.Silos[0];
        var answers = new List<BridgeProbeAnswer>();
        for (var key = 0; key < 60; key++)
        {
            answers.Add(await caller.Grains.GetGrain<IBridgeProbeGrain>($"probe-{key}").ProbeAsync());
        }

        answers.Should().OnlyContain(answer => answer.MainHost == answer.Silo && answer.ScopedHost == answer.Silo);
        answers.Select(answer => answer.Silo).Distinct().Should().Contain(name => name != caller.Name, "the answer must show the silo the grain ran on, not the caller's");
        answers.Select(answer => answer.Scope).Distinct().Should().HaveCount(answers.Count, "each call opens a scope of its own");
    }

    [Fact]
    public void No_grain_class_of_the_plugin_pool_is_registered_on_a_backend_silo()
    {
        var services = cluster.Silos[0].Services;
        var discovered = services.GetRequiredService<IOptions<TypeManifestOptions>>().Value.InterfaceImplementations;
        var registered = services.GetRequiredService<IOptions<GrainTypeOptions>>().Value.Classes;

        discovered.Should().Contain(type => type.Assembly == typeof(PoolIdentity).Assembly);
        registered.Should().Contain(typeof(BridgeProbeGrain));
        registered.Should().NotContain(type => type.Assembly == typeof(PoolIdentity).Assembly);
    }

    [Fact]
    public async Task A_call_to_a_plugin_pool_grain_through_a_backend_silo_fails_because_no_implementation_is_registered()
    {
        var factory = cluster.Silos[0].Grains;

        var call = async () => await factory.GetGrain<IHostRegistryGrain>("pool").Replicas();

        await call.Should().ThrowAsync<ArgumentException>().WithMessage("*Could not find an implementation for interface*");
    }

    [Fact]
    public async Task A_silo_with_the_production_allow_list_starts_and_answers_orleans_management_grain()
    {
        var silo = await cluster.AddSiloAsync(new SiloSetup(BridgeProbeServices.For(recorder), BackendSilo.GrainAssemblies));

        var hosts = await silo.Grains.GetGrain<IManagementGrain>(0).GetHosts(true);

        hosts.Should().HaveCount(cluster.Silos.Count);
    }

    [Fact]
    public async Task A_reminder_is_stored_in_the_cluster_store_is_known_to_the_reminder_service_and_fires_on_a_member()
    {
        var registeringSilo = cluster.Silos[1];
        var otherSilo = cluster.Silos[2];

        await registeringSilo.Grains.GetGrain<IBridgeProbeGrain>("reminder-owner").RegisterReminderAsync("tick");

        (await cluster.StoredReminderCountAsync("tick")).Should().Be(1);
        (await otherSilo.Grains.GetGrain<IBridgeProbeGrain>("reminder-owner").HasReminderAsync("tick")).Should().BeTrue();
        var firedOn = await recorder.FiredOn("tick").WaitAsync(Generous);
        (await cluster.ActiveSiloNamesAsync()).Should().Contain(firedOn);
    }

    [Fact]
    public async Task A_grain_that_lived_on_an_ungracefully_stopped_silo_is_activated_again_on_a_remaining_silo_and_answers()
    {
        var victim = cluster.Silos[2];
        var survivor = cluster.Silos[0];
        var key = await KeyActivatedOnAsync(survivor, victim.Name);

        await cluster.StopUngracefullyAsync(victim);

        BridgeProbeAnswer? answer = null;
        await Spin.UntilAsync(
            async () =>
            {
                try
                {
                    answer = await survivor.Grains.GetGrain<IBridgeProbeGrain>(key).ProbeAsync();
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            },
            Generous,
            "the grain was not activated again on a remaining silo");
        answer!.Silo.Should().NotBe(victim.Name);
        cluster.Silos.Select(silo => silo.Name).Should().Contain(answer.Silo);
    }

    [Fact]
    public async Task A_graceful_stop_of_one_silo_leaves_the_activations_on_the_remaining_silos_alive()
    {
        var leaving = cluster.Silos[2];
        var remaining = cluster.Silos.Take(2).ToList();
        var leavingAddress = leaving.Services.GetRequiredService<ILocalSiloDetails>().SiloAddress;
        var before = new Dictionary<string, LocalProbeAnswer>(StringComparer.Ordinal);
        foreach (var silo in remaining)
        {
            for (var index = 0; index < 40; index++)
            {
                var key = $"{silo.Name}-{index}";
                before[key] = await silo.Grains.GetGrain<ILocalProbeGrain>(key).WhereAsync();
            }
        }

        await cluster.StopGracefullyAsync(leaving);
        await Spin.UntilAsync(
            () => remaining.All(silo =>
                silo.Services.GetRequiredService<IClusterMembershipService>().CurrentSnapshot.GetSiloStatus(leavingAddress) == SiloStatus.Dead),
            Generous,
            "the remaining silos did not see the leaving silo dead");
        var after = new Dictionary<string, LocalProbeAnswer>(StringComparer.Ordinal);
        foreach (var key in before.Keys)
        {
            var caller = remaining.Single(silo => !key.StartsWith(silo.Name + "-", StringComparison.Ordinal));
            after[key] = await caller.Grains.GetGrain<ILocalProbeGrain>(key).WhereAsync();
        }

        before.Should().OnlyContain(entry => entry.Key.StartsWith(entry.Value.Silo + "-", StringComparison.Ordinal), "each probe runs on the silo that first called it");
        after.Should().BeEquivalentTo(before, "an activation on a silo that stays is neither ended nor replaced");
    }

    private static async Task<string> KeyActivatedOnAsync(ClusterSilo caller, string siloName)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var key = $"victim-{attempt}";
            if ((await caller.Grains.GetGrain<IBridgeProbeGrain>(key).ProbeAsync()).Silo == siloName)
            {
                return key;
            }
        }

        throw new InvalidOperationException($"No grain activated on {siloName} in 200 placements.");
    }
}
