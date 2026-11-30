using System.Collections.Concurrent;
using System.Reflection;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginInstanceManagerDiscoveryTests
{
    private sealed class FakeDiscoveryPlugin : IReevePlugin, IDiscoveryProvider
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() =>
            new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public string ProviderType => "unifi";

        public Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DiscoveredCandidate>>(Array.Empty<DiscoveredCandidate>());
    }

    private sealed class PlainPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public PluginHealthReport GetHealth() =>
            new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void GetDiscoveryProviders_returns_running_instances_implementing_IDiscoveryProvider()
    {
        var manager = CreateMinimalManager();

        var discoveryId = Guid.NewGuid();
        var plainId = Guid.NewGuid();

        SetRunningEntry(manager, discoveryId, new FakeDiscoveryPlugin(), "unifi-plugin");
        SetRunningEntry(manager, plainId, new PlainPlugin(), "plain-plugin");

        var providers = manager.GetDiscoveryProviders();

        providers.Should().ContainSingle("only the instance implementing IDiscoveryProvider is a provider");
        providers.Single().ProviderType.Should().Be("unifi");
    }

    [Fact]
    public void GetDiscoveryProviders_returns_empty_when_no_instance_provides_discovery()
    {
        var manager = CreateMinimalManager();
        SetRunningEntry(manager, Guid.NewGuid(), new PlainPlugin(), "plain-plugin");

        manager.GetDiscoveryProviders().Should().BeEmpty();
    }

    private static PluginInstanceManager CreateMinimalManager()
    {
        var manager = (PluginInstanceManager)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(PluginInstanceManager));

        InitField(manager, "runningPlugins",
            new ConcurrentDictionary<Guid, (IReevePlugin, InfrastructureDeviceEventSink, string, PluginLoadContext?, string, IPluginFactory, IPluginHostServices, long)>());
        InitField(manager, "<generationGuard>P", Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance);
        InitField(manager, "<eligibility>P", new Reeve.Infrastructure.Cluster.ReplicaEligibility());
        InitField(manager, "instanceRevisions", new ConcurrentDictionary<Guid, RunningInstanceRevision>());
        InitField(manager, "instanceGrantSnapshots", new ConcurrentDictionary<Guid, PluginGrantSnapshot>());

        return manager;
    }

    private static void SetRunningEntry(
        PluginInstanceManager manager,
        Guid instanceId,
        IReevePlugin plugin,
        string pluginTypeId)
    {
        var field = typeof(PluginInstanceManager)
            .GetField("runningPlugins", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("runningPlugins field not found");

        var dict = (ConcurrentDictionary<Guid, (IReevePlugin, InfrastructureDeviceEventSink, string, PluginLoadContext?, string, IPluginFactory, IPluginHostServices, long)>)field.GetValue(manager)!;
        dict[instanceId] = (plugin, null!, pluginTypeId, null, string.Empty, Substitute.For<IPluginFactory>(), Substitute.For<IPluginHostServices>(), 1L);
    }

    private static void InitField(object target, string fieldName, object value)
    {
        var field = typeof(PluginInstanceManager)
            .GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on PluginInstanceManager");
        field.SetValue(target, value);
    }
}
