using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Cluster.PoolForward;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class PluginInstanceManagerRemoteAccessorTests : PluginInstanceManagerExitTestBase
{
    private readonly RemotePluginRig rig = new(
        InstanceContracts.Input, InstanceContracts.Output, InstanceContracts.Onboarding, InstanceContracts.Discovery, InstanceContracts.HttpEndpoint);

    private readonly FakeRemotePlugins remotes = new();
    private readonly FixedPoolHostRule hostRule = FixedPoolHostRule.Never().HostedElsewhere(PoolForwardRig.PoolId);
    private readonly Guid remoteId;
    private readonly PooledRemotePlugin remotePlugin;
    private PluginInstanceManager? manager;

    public PluginInstanceManagerRemoteAccessorTests()
    {
        remoteId = rig.Forward.InstanceId;
        remotePlugin = rig.Plugin;
    }

    private PluginInstanceManager Manager => manager ??= NewManager(poolHostRule: hostRule, remotePlugins: () => remotes);

    private void RemoteRuns(bool httpEndpoints = true, string typeId = RemotePluginRig.TypeId, string poolId = PoolForwardRig.PoolId) =>
        remotes.Add(new RemotePlugin(remoteId, typeId, poolId, httpEndpoints, remotePlugin));

    private (IReevePlugin Plugin, IInputPlugin Input, IOutputPlugin Output) LocalRuns(string typeId = RemotePluginRig.TypeId)
    {
        var plugin = Substitute.For<IReevePlugin, IInputPlugin, IOutputPlugin>();
        Manager.RegisterTestPlugin(remoteId, plugin, typeId);
        return (plugin, (IInputPlugin)plugin, (IOutputPlugin)plugin);
    }

    [Fact]
    public void A_remote_entry_is_answered_by_every_accessor_the_plan_names()
    {
        RemoteRuns();

        Manager.GetInputPlugin(remoteId).Should().BeSameAs(remotePlugin.TryGetCapability<IInputPlugin>());
        Manager.GetOutputPlugin(remoteId).Should().BeSameAs(remotePlugin.TryGetCapability<IOutputPlugin>());
        Manager.GetOutputPlugins().Should().ContainSingle().Which.InstanceId.Should().Be(remoteId);
        Manager.GetPlugin(remoteId).Should().BeSameAs(remotePlugin);
        Manager.GetLoadedOrRemotePlugin(remoteId).Should().BeSameAs(remotePlugin);
        Manager.GetOnboardingProviders().Should().ContainSingle().Which.Should().BeSameAs(remotePlugin.TryGetCapability<IDeviceOnboardingProvider>());
        Manager.GetRunningEndpointPlugin(RemotePluginRig.TypeId).Should().BeSameAs(remotePlugin.TryGetCapability<IHttpEndpointPlugin>());
        Manager.GetPluginTypeId(remoteId).Should().Be(RemotePluginRig.TypeId);
    }

    [Fact]
    public async Task The_type_id_of_a_remote_entry_is_answered_without_the_database()
    {
        RemoteRuns();

        (await Manager.GetPluginTypeIdAsync(remoteId, CancellationToken.None)).Should().Be(RemotePluginRig.TypeId);
    }

    [Fact]
    public void The_endpoint_of_a_type_is_answered_only_from_an_entry_with_the_endpoint_grant()
    {
        RemoteRuns(httpEndpoints: false);

        Manager.GetRunningEndpointPlugin(RemotePluginRig.TypeId).Should().BeNull();
        Manager.GetPlugin(remoteId).Should().BeSameAs(remotePlugin);
    }

    [Fact]
    public void A_local_copy_wins_over_a_remote_entry_for_every_accessor_and_no_enumeration_lists_the_instance_twice()
    {
        RemoteRuns();
        var (plugin, input, output) = LocalRuns();

        Manager.GetInputPlugin(remoteId).Should().BeSameAs(input);
        Manager.GetOutputPlugin(remoteId).Should().BeSameAs(output);
        Manager.GetPlugin(remoteId).Should().BeSameAs(plugin);
        Manager.GetLoadedOrRemotePlugin(remoteId).Should().BeSameAs(plugin);
        Manager.GetOutputPlugins().Should().ContainSingle().Which.Plugin.Should().BeSameAs(output);
        Manager.GetOnboardingProviders().Should().BeEmpty();
        Manager.GetRunningEndpointPlugin(RemotePluginRig.TypeId).Should().BeNull();
    }

    [Fact]
    public void Enumerations_list_a_local_instance_and_a_remote_one_of_another_id_once_each()
    {
        RemoteRuns();
        var localId = Guid.NewGuid();
        Manager.RegisterTestPlugin(localId, Substitute.For<IReevePlugin, IOutputPlugin>(), "local-type");

        Manager.GetOutputPlugins().Select(item => item.InstanceId).Should().BeEquivalentTo([localId, remoteId]);
    }

    [Fact]
    public void An_instance_two_remote_entries_name_is_listed_once_by_the_enumerations()
    {
        RemoteRuns();
        remotes.Extra.Add(new RemotePlugin(remoteId, RemotePluginRig.TypeId, PoolForwardRig.PoolId, true, remotePlugin));

        Manager.GetOutputPlugins().Should().ContainSingle().Which.InstanceId.Should().Be(remoteId);
        Manager.GetOnboardingProviders().Should().ContainSingle();
    }

    [Fact]
    public void The_manager_says_the_remote_table_is_unknown_exactly_while_the_cache_does()
    {
        Manager.RemoteTableUnknown.Should().BeFalse();

        remotes.TableKnown = false;

        Manager.RemoteTableUnknown.Should().BeTrue();
    }

    [Fact]
    public void The_type_of_a_remote_entry_is_known_remote_only_while_the_entry_is_handed_out()
    {
        RemoteRuns();

        Manager.HasRemoteInstanceOf(RemotePluginRig.TypeId).Should().BeTrue();
        Manager.HasRemoteInstanceOf("another-type").Should().BeFalse();
    }

    [Fact]
    public void The_type_is_not_known_remote_when_a_local_copy_runs_or_the_replica_is_ineligible_or_the_pool_is_not_hosted_elsewhere()
    {
        RemoteRuns();
        _eligibility.Fence();
        Manager.HasRemoteInstanceOf(RemotePluginRig.TypeId).Should().BeFalse("an ineligible replica hands out nothing remote");
        _eligibility.TryReadmit(_eligibility.Fences).Should().BeTrue();
        hostRule.HostedHere(PoolForwardRig.PoolId);
        Manager.HasRemoteInstanceOf(RemotePluginRig.TypeId).Should().BeFalse("the rule no longer holds");
        hostRule.HostedElsewhere(PoolForwardRig.PoolId);
        LocalRuns();
        Manager.HasRemoteInstanceOf(RemotePluginRig.TypeId).Should().BeFalse("a local copy wins");
    }

    [Fact]
    public void Nothing_is_answered_for_an_instance_neither_a_local_copy_nor_an_entry_knows()
    {
        var unknown = Guid.NewGuid();

        Manager.GetInputPlugin(unknown).Should().BeNull();
        Manager.GetOutputPlugin(unknown).Should().BeNull();
        Manager.GetPlugin(unknown).Should().BeNull();
        Manager.GetLoadedOrRemotePlugin(unknown).Should().BeNull();
        Manager.GetPluginTypeId(unknown).Should().BeNull();
        Manager.GetOutputPlugins().Should().BeEmpty();
        Manager.GetOnboardingProviders().Should().BeEmpty();
    }

    [Fact]
    public void Nothing_remote_is_handed_out_while_the_replica_is_ineligible()
    {
        RemoteRuns();
        _eligibility.Fence();

        Manager.GetInputPlugin(remoteId).Should().BeNull();
        Manager.GetOutputPlugin(remoteId).Should().BeNull();
        Manager.GetOutputPlugins().Should().BeEmpty();
        Manager.GetPlugin(remoteId).Should().BeNull();
        Manager.GetLoadedOrRemotePlugin(remoteId).Should().BeNull();
        Manager.GetOnboardingProviders().Should().BeEmpty();
        Manager.GetRunningEndpointPlugin(RemotePluginRig.TypeId).Should().BeNull();
        Manager.GetPluginTypeId(remoteId).Should().BeNull();
    }

    [Fact]
    public void Nothing_remote_is_handed_out_where_the_pool_is_not_hosted_by_another_backend()
    {
        hostRule.HostedHere(PoolForwardRig.PoolId);
        RemoteRuns();

        Manager.GetInputPlugin(remoteId).Should().BeNull();
        Manager.GetPlugin(remoteId).Should().BeNull();
        Manager.GetOutputPlugins().Should().BeEmpty();
    }

    [Fact]
    public void Nothing_remote_is_handed_out_when_the_entry_names_another_pool_than_the_local_assignment_of_the_type()
    {
        rig.Assignments.Assign(RemotePluginRig.TypeId, "cellar");
        RemoteRuns();

        Manager.GetInputPlugin(remoteId).Should().BeNull();
        Manager.GetPlugin(remoteId).Should().BeNull();
        Manager.GetRunningEndpointPlugin(RemotePluginRig.TypeId).Should().BeNull();
        Manager.GetOnboardingProviders().Should().BeEmpty();
    }

    [Fact]
    public void A_local_copy_that_is_not_admitted_answers_null_and_never_a_remote_object()
    {
        RemoteRuns();
        LocalRuns();
        refusing.Refuse(remoteId);

        Manager.GetInputPlugin(remoteId).Should().BeNull();
        Manager.GetPlugin(remoteId).Should().BeNull();
        Manager.GetOutputPlugin(remoteId).Should().BeNull();
    }

    [Fact]
    public void The_local_only_accessors_never_answer_a_remote_entry()
    {
        RemoteRuns();

        Manager.GetLoadedPlugin(remoteId).Should().BeNull();
        Manager.IsInstanceRunning(remoteId).Should().BeFalse();
        Manager.GetRunningInstanceIds(RemotePluginRig.TypeId).Should().BeEmpty();
        Manager.GetDeviceEventSink(remoteId).Should().BeNull();
        Manager.GetPluginIncarnation(remoteId).Should().BeNull();
        Manager.GetDiscoveryProviders().Should().BeEmpty();
        Manager.GetOutputPluginsOf(RemotePluginRig.TypeId).Should().BeEmpty();
        Manager.IsPermissionGranted(remoteId, PluginPermissions.HttpEndpoints).Should().BeFalse();
        Manager.GetRepairFlowFactory(remoteId).Should().BeNull();
        Manager.GetHealth(remoteId).Status.Should().Be(PluginHealthStatus.Unknown);
        Manager.GetHealthSnapshot(remoteId).PluginTypeId.Should().BeNull();
    }

    private readonly RefusingGuard refusing = new();

    protected override Reeve.Infrastructure.Plugins.Cluster.IPluginGenerationGuard CreateGenerationGuard() => refusing;

    private sealed class RefusingGuard : Reeve.Infrastructure.Plugins.Cluster.IPluginGenerationGuard
    {
        private readonly HashSet<Guid> refused = [];

        public void Refuse(Guid instanceId) => refused.Add(instanceId);

        public Reeve.Cluster.IGeneration? BeginBuild() => null;

        public bool TryRegister(Guid instanceId, Reeve.Cluster.IGeneration? builtOn, Func<bool> publish) => publish();

        public bool TryArm(string pluginTypeId, Reeve.Cluster.IGeneration? builtOn, Func<bool> publish) => publish();

        public Reeve.Infrastructure.Plugins.Cluster.IPluginDispatchView OpenDispatch() => new View(refused);

        private sealed class View(HashSet<Guid> refused) : Reeve.Infrastructure.Plugins.Cluster.IPluginDispatchView
        {
            public bool Admits(Guid instanceId, string pluginTypeId, long? runningConfigRevision) => !refused.Contains(instanceId);

            public bool GrantIsCurrent<TState>(
                Guid repositoryId, string pluginTypeId, TState held,
                Func<TState, (IReadOnlyCollection<string> Codes, IReadOnlyCollection<string> DeviceTypes, IReadOnlyCollection<string> Hosts)?, bool> matches) => true;

            public void Dispose()
            {
            }
        }
    }
}
