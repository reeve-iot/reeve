using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cameras;
using Reeve.PluginAbstractions.Devices;
using Reeve.PluginAbstractions.Diagnostics;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Navigation;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.PluginAbstractions.Reload;
using Reeve.PluginAbstractions.Views;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Cluster.PoolForward;

public sealed class PooledRemotePluginTests
{
    private static readonly string[] Everything = [.. InstanceContracts.All];

    [Fact]
    public void A_remote_object_exposes_the_capabilities_a_non_host_may_use()
    {
        var plugin = new RemotePluginRig(Everything).Plugin;

        plugin.TryGetCapability<IInputPlugin>().Should().NotBeNull();
        plugin.TryGetCapability<IOutputPlugin>().Should().NotBeNull();
        plugin.TryGetCapability<IPeerCallHandler>().Should().NotBeNull();
        plugin.TryGetCapability<IPluginViewProvider>().Should().NotBeNull();
        plugin.TryGetCapability<IPluginNavigationProvider>().Should().NotBeNull();
        plugin.TryGetCapability<IPluginDiagnostics>().Should().NotBeNull();
        plugin.TryGetCapability<IPluginDiagnosticsView>().Should().NotBeNull();
        plugin.TryGetCapability<IDeviceSourceRemovalHandler>().Should().NotBeNull();
        plugin.TryGetCapability<IDiscoveryProvider>().Should().NotBeNull();
        plugin.TryGetCapability<IDeviceOnboardingProvider>().Should().NotBeNull();
        plugin.TryGetCapability<IHttpEndpointPlugin>().Should().NotBeNull();
    }

    [Fact]
    public void A_remote_object_exposes_the_adapter_telemetry_and_data_frame_ingestors_the_entry_lists()
    {
        var plugin = new RemotePluginRig(Everything).Plugin;

        plugin.TryGetCapability<IAdapterTelemetryIngestor>().Should().NotBeNull();
        plugin.TryGetCapability<IAdapterDataFrameIngestor>().Should().NotBeNull();
    }

    [Fact]
    public void A_remote_object_without_the_adapter_contracts_has_no_ingestor()
    {
        var plugin = new RemotePluginRig(InstanceContracts.Input).Plugin;

        plugin.TryGetCapability<IAdapterTelemetryIngestor>().Should().BeNull();
        plugin.TryGetCapability<IAdapterDataFrameIngestor>().Should().BeNull();
    }

    [Fact]
    public void A_remote_object_exposes_no_observation_checkpoint_or_drain_capability_even_when_the_entry_lists_the_contract()
    {
        var plugin = new RemotePluginRig(Everything).Plugin;

        plugin.TryGetCapability<IAdapterObservationConsumer>().Should().BeNull();
        plugin.TryGetCapability<IAdapterObservationCheckpointSource>().Should().BeNull();
        plugin.TryGetCapability<IPluginDrainable>().Should().BeNull();
    }

    [Fact]
    public void A_remote_object_without_a_contract_has_no_capability_for_it()
    {
        var plugin = new RemotePluginRig(InstanceContracts.Input).Plugin;

        plugin.TryGetCapability<IHttpEndpointPlugin>().Should().BeNull();
        plugin.TryGetCapability<IPluginViewProvider>().Should().BeNull();
        plugin.TryGetCapability<IReevePlugin>().Should().BeSameAs(plugin);
    }

    [Fact]
    public void A_remote_object_carries_the_facts_of_the_entry_and_names_the_pool_of_the_entry_for_failure_texts()
    {
        var rig = new RemotePluginRig(InstanceContracts.Discovery, InstanceContracts.Onboarding);
        var entry = rig.Entry with { DiscoveryProviderType = "Fixture.Provider", OnboardingKind = "fixture", OnboardingDisplayName = "Fixture", PluginVersion = "1.2.3" };

        var plugin = rig.Factory.CreateRemote(entry, rig.Forward.Sender, rig.Forgotten.Add, RemotePluginRig.Interval, rig.Sessions);

        plugin.Facts.Should().BeEquivalentTo(new InstanceFacts("Fixture.Provider", "fixture", "Fixture", null, null, "1.2.3"));
        ((IPluginVersionFact)plugin).PluginVersion.Should().Be("1.2.3");
        plugin.Contracts.Should().BeEquivalentTo(InstanceContracts.Discovery, InstanceContracts.Onboarding);
        plugin.PoolForFailures.Should().Be(PoolForwardRig.PoolId);
        plugin.InstanceId.Should().Be(rig.Forward.InstanceId);
        plugin.BoundReplica.Should().BeNull();
    }

    [Fact]
    public async Task A_device_command_on_a_remote_object_is_a_forward_to_the_host_of_the_entry_and_runs_in_its_pool()
    {
        var rig = new RemotePluginRig();
        rig.Forward.PoolAnswers("{}");

        await rig.Plugin.TryGetCapability<IInputPlugin>()!.SendDeviceCommandAsync("source-1", "echo", "{\"on\":true}", CancellationToken.None);

        var call = rig.Forward.PoolCalls().Single().GetArguments();
        call[0].Should().Be(InputTargets.Command);
        var body = (JsonElement)call[1]!;
        body.GetProperty("instanceId").GetGuid().Should().Be(rig.Forward.InstanceId);
        body.GetProperty("deviceSourceId").GetString().Should().Be("source-1");
        body.GetProperty("commandName").GetString().Should().Be("echo");
    }

    [Fact]
    public async Task A_pool_failure_keeps_its_code_and_message_through_the_forward()
    {
        var rig = new RemotePluginRig();
        rig.Forward.PoolFails(new PoolCallException("plugin_failed", "the device refused"));

        var send = () => rig.Plugin.TryGetCapability<IInputPlugin>()!.SendDeviceCommandAsync("source-1", "echo", "{}", CancellationToken.None);

        var thrown = (await send.Should().ThrowAsync<PooledPluginCallException>()).Which;
        (thrown.Code, thrown.Message).Should().Be(("plugin_failed", "the device refused"));
        rig.Forgotten.Should().BeEmpty();
    }

    [Theory]
    [InlineData("gone")]
    [InlineData("not-host")]
    public async Task A_host_that_answers_gone_or_not_host_makes_the_cache_forget_the_key_of_the_entry(string code)
    {
        var rig = new RemotePluginRig();
        if (code == "gone")
        {
            rig.Forward.Plugins.GetPluginIncarnation(rig.Forward.InstanceId).Returns((Reeve.Infrastructure.Plugins.PluginIncarnation?)null);
        }
        else
        {
            rig.Forward.Plugin.BoundReplica.Returns((PoolReplicaId?)null);
        }

        var send = () => rig.Plugin.TryGetCapability<IInputPlugin>()!.TriggerResyncAsync(CancellationToken.None);

        (await send.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(code);
        rig.Forgotten.Should().Equal(rig.Entry.Key);
    }

    [Fact]
    public async Task A_host_that_does_not_admit_the_call_leaves_the_entry_in_the_cache()
    {
        var rig = new RemotePluginRig();
        rig.Forward.Plugins.GetPlugin(rig.Forward.InstanceId).Returns((IReevePlugin?)null);

        var send = () => rig.Plugin.TryGetCapability<IInputPlugin>()!.TriggerResyncAsync(CancellationToken.None);

        (await send.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be("not-admitted");
        rig.Forgotten.Should().BeEmpty();
    }

    [Fact]
    public async Task A_forward_that_is_not_confirmed_is_a_timeout_and_the_entry_stays()
    {
        var rig = new RemotePluginRig();
        rig.Forward.SenderRouter.AskOwnerAsync(
                Arg.Any<Reeve.Application.Abstractions.OwnerKey>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Reeve.Application.Abstractions.OwnerBudget>(), Arg.Any<CancellationToken>())
            .Returns((Reeve.Application.Abstractions.OwnerAnswer)new Reeve.Application.Abstractions.OwnerAnswer.Unconfirmed(Reeve.Application.Abstractions.OwnerUnconfirmedReason.NoAnswer));

        var send = () => rig.Plugin.TryGetCapability<IInputPlugin>()!.TriggerResyncAsync(CancellationToken.None);

        await send.Should().ThrowAsync<TimeoutException>();
        rig.Forgotten.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_answer_that_does_not_fit_the_expected_type_is_a_malformed_response()
    {
        var rig = new RemotePluginRig(InstanceContracts.Views);
        rig.Forward.PoolAnswers("[1,2]");

        var build = () => rig.Plugin.TryGetCapability<IPluginViewProvider>()!.BuildViewAsync("v", CancellationToken.None);

        (await build.Should().ThrowAsync<PooledPluginCallException>()).Which.Code.Should().Be(PoolCallCodes.MalformedResponse);
    }

    [Fact]
    public async Task A_remote_object_refuses_start_stop_and_dispose_naming_the_instance_and_that_it_is_remote()
    {
        var rig = new RemotePluginRig();
        var plugin = rig.Plugin;

        var start = () => plugin.StartAsync(CancellationToken.None);
        var stop = () => plugin.StopAsync(CancellationToken.None);
        var dispose = async () => await plugin.DisposeAsync();

        foreach (var call in new[] { start, stop, dispose })
        {
            var thrown = await call.Should().ThrowAsync<InvalidOperationException>();
            thrown.Which.Message.Should().Contain(rig.Forward.InstanceId.ToString()).And.Contain("remote");
        }

        rig.Forward.PoolCalls().Should().BeEmpty();
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unknown);
    }
}
