using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginDispatchTests
{
    private const string TypeId = "dispatch-package";

    private readonly AddedRemotePlugins remote = new();
    private readonly PluginInstanceManager manager;
    private readonly Guid instanceId;

    public PluginDispatchTests()
    {
        manager = TestPluginInstanceManagers.Build(remote: remote);
        instanceId = remote.Add(TypeId, new DispatchablePlugin());
    }

    [Fact]
    public async Task A_peer_call_reaches_the_running_instance_of_the_called_type()
    {
        var caller = new PluginPeerInvokeAccess(Guid.NewGuid(), "caller-type", manager, Substitute.For<IPluginAuditSink>());

        caller.GetPeers().Should().ContainSingle(p => p.InstanceId == instanceId);
        (await caller.InvokeAsync(TypeId, "{}")).Should().Be("pong");
    }

    [Fact]
    public void A_plugin_types_output_locator_returns_only_its_own_types_running_instances()
    {
        const string otherTypeId = "another-package";
        var other = remote.Add(otherTypeId, new DispatchablePlugin());
        manager.GetOutputPlugins().Select(p => p.InstanceId).Should().BeEquivalentTo([instanceId, other]);

        new OwnTypeOutputPluginLocator(manager, TypeId).GetOutputPlugins().Select(p => p.InstanceId)
            .Should().Equal(instanceId);
        new OwnTypeOutputPluginLocator(manager, otherTypeId.ToUpperInvariant()).GetOutputPlugins().Select(p => p.InstanceId)
            .Should().Equal(other);
    }

    [Fact]
    public void Only_the_instances_that_have_a_capability_are_handed_out_for_it()
    {
        var plain = remote.Add("plain-package", new PlainPlugin());

        manager.GetRunningInstanceIds("plain-package").Should().Equal(plain);
        manager.GetInputPlugin(plain).Should().BeNull();
        manager.GetOutputPlugins().Select(p => p.InstanceId).Should().Equal(instanceId);
        manager.GetDiscoveryProviders().Should().ContainSingle().Which.ProviderType.Should().Be("dispatch-test");
        manager.GetOnboardingProviders().Should().ContainSingle().Which.OnboardingKind.Should().Be("dispatch-kind");
        manager.GetPeerCallableInstances().Select(p => p.InstanceId).Should().Equal(instanceId);
    }

    private class PlainPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DispatchablePlugin
        : PlainPlugin, IInputPlugin, IOutputPlugin, IPeerCallHandler, IDiscoveryProvider, IDeviceOnboardingProvider
    {
        public string ProviderType => "dispatch-test";
        public string OnboardingKind => "dispatch-kind";
        public string DisplayName => "Dispatch onboarding";

        public Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DiscoveredCandidate>>([]);

        public Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct) => Task.FromResult("pong");

        public Task<OnboardingContext> GetContextAsync(CancellationToken ct) => Task.FromResult(new OnboardingContext());

        public Task<CommissionResult> CompleteOnboardingAsync(
            OnboardingResult result, OnboardingContext context, CancellationToken ct) =>
            Task.FromResult(new CommissionResult("node", "fabric", CommissionStatus.Commissioned));

        public Task TriggerResyncAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
