using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.PluginAbstractions.Onboarding;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Runtime;

public sealed class PluginDispatchEligibilityTests
{
    private const string TypeId = "dispatch-package";

    private readonly AddedRemotePlugins remote = new();
    private readonly ReplicaEligibility eligibility = new();
    private readonly PluginInstanceManager manager;
    private readonly Guid instanceId;

    public PluginDispatchEligibilityTests()
    {
        manager = TestPluginInstanceManagers.Build(remote: remote, eligibility: eligibility);
        instanceId = remote.Add(TypeId, new DispatchablePlugin());
    }

    private void Readmit() => eligibility.TryReadmit(eligibility.Fences).Should().BeTrue();

    [Fact]
    public void A_running_instance_is_not_dispatched_to_while_the_replica_is_ineligible()
    {
        manager.GetInputPlugin(instanceId).Should().NotBeNull();

        eligibility.Fence();

        manager.GetInputPlugin(instanceId).Should().BeNull();
        manager.GetOutputPlugin(instanceId).Should().BeNull();
        manager.GetOutputPlugins().Should().BeEmpty();
        manager.GetRunningInstanceIds(TypeId).Should().BeEmpty();

        Readmit();

        manager.GetInputPlugin(instanceId).Should().NotBeNull();
        manager.GetOutputPlugins().Should().ContainSingle();
        manager.GetRunningInstanceIds(TypeId).Should().Equal(instanceId);
    }

    [Fact]
    public async Task A_fenced_replica_hands_out_no_peer_callable_instance_and_a_serving_one_does()
    {
        var caller = new PluginPeerInvokeAccess(Guid.NewGuid(), "caller-type", manager, Substitute.For<IPluginAuditSink>());
        manager.GetPeerCallableInstances().Should().ContainSingle(p => p.InstanceId == instanceId);
        caller.GetPeers().Should().ContainSingle(p => p.InstanceId == instanceId);

        eligibility.Fence();

        manager.GetPeerCallableInstances().Should().BeEmpty();
        caller.GetPeers().Should().BeEmpty();
        await caller.Invoking(c => c.InvokeAsync(TypeId, "{}")).Should().ThrowAsync<PeerPluginNotAvailableException>();

        Readmit();

        manager.GetPeerCallableInstances().Should().ContainSingle(p => p.InstanceId == instanceId);
        (await caller.InvokeAsync(TypeId, "{}")).Should().Be("pong");
    }

    [Fact]
    public void A_fenced_replica_hands_out_no_discovery_and_no_onboarding_provider_and_a_serving_one_does()
    {
        manager.GetDiscoveryProviders().Should().ContainSingle();
        manager.GetOnboardingProviders().Should().ContainSingle();

        eligibility.Fence();

        manager.GetDiscoveryProviders().Should().BeEmpty();
        manager.GetOnboardingProviders().Should().BeEmpty();

        Readmit();

        manager.GetDiscoveryProviders().Should().ContainSingle();
        manager.GetOnboardingProviders().Should().ContainSingle();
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

        eligibility.Fence();

        new OwnTypeOutputPluginLocator(manager, TypeId).GetOutputPlugins().Should().BeEmpty();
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
