using System.Collections.Concurrent;
using System.Reflection;
using AwesomeAssertions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Onboarding;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class OnboardingProviderEnumerationTests
{
    [Fact]
    public void GetOnboardingProviders_returns_every_live_onboarding_provider_of_different_kinds_and_excludes_plain()
    {
        var manager = CreateManagerWithRunningPlugins();
        var running = RunningPlugins(manager);

        var providerA = new FakeOnboardingPlugin("kind-a", "Alpha onboarding");
        var providerB = new FakeOnboardingPlugin("kind-b", "Beta onboarding");
        var plain = new PlainPlugin();

        AddRunning(running, providerA, "plugin.a");
        AddRunning(running, providerB, "plugin.b");
        AddRunning(running, plain, "plugin.plain");

        var providers = ((IPluginInstanceManager)manager).GetOnboardingProviders();

        providers.Should().HaveCount(2);
        providers.Should().Contain(new IDeviceOnboardingProvider[] { providerA, providerB });

        providers.Select(p => p.OnboardingKind).Should().BeEquivalentTo(new[] { "kind-a", "kind-b" });
        providers.Should().NotContain(p => ReferenceEquals(p, plain));
    }

    [Fact]
    public void GetOnboardingProviders_returns_empty_when_only_non_onboarding_plugins_run()
    {
        var manager = CreateManagerWithRunningPlugins();
        var running = RunningPlugins(manager);

        AddRunning(running, new PlainPlugin(), "plugin.plain-1");
        AddRunning(running, new PlainPlugin(), "plugin.plain-2");

        var providers = ((IPluginInstanceManager)manager).GetOnboardingProviders();

        providers.Should().NotBeNull();
        providers.Should().BeEmpty("no running instance implements IDeviceOnboardingProvider");
    }

    private sealed class PlainPlugin : IReevePlugin
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeOnboardingPlugin(string kind, string displayName)
        : IReevePlugin, IDeviceOnboardingProvider
    {
        public string OnboardingKind { get; } = kind;
        public string DisplayName { get; } = displayName;

        public Task<OnboardingContext> GetContextAsync(CancellationToken ct)
            => Task.FromResult(new OnboardingContext());

        public Task<CommissionResult> CompleteOnboardingAsync(
            OnboardingResult result, OnboardingContext context, CancellationToken ct)
            => Task.FromResult(new CommissionResult("node", "fabric", CommissionStatus.Commissioned));

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static ConcurrentDictionary<Guid, (IReevePlugin, InfrastructureDeviceEventSink, string, PluginLoadContext?, string, IPluginFactory, IPluginHostServices, long)>
        RunningPlugins(PluginInstanceManager manager)
    {
        var field = typeof(PluginInstanceManager)
            .GetField("runningPlugins", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("runningPlugins field not found on PluginInstanceManager");

        return (ConcurrentDictionary<Guid, (IReevePlugin, InfrastructureDeviceEventSink, string, PluginLoadContext?, string, IPluginFactory, IPluginHostServices, long)>)
            field.GetValue(manager)!;
    }

    private static void AddRunning(
        ConcurrentDictionary<Guid, (IReevePlugin, InfrastructureDeviceEventSink, string, PluginLoadContext?, string, IPluginFactory, IPluginHostServices, long)> running,
        IReevePlugin plugin,
        string pluginTypeId)
    {
        running[Guid.NewGuid()] = (plugin, null!, pluginTypeId, null, string.Empty, null!, null!, 1L);
    }

    private static PluginInstanceManager CreateManagerWithRunningPlugins()
    {
        var manager = (PluginInstanceManager)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(PluginInstanceManager));

        var field = typeof(PluginInstanceManager)
            .GetField("runningPlugins", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("runningPlugins field not found on PluginInstanceManager");

        field.SetValue(manager,
            new ConcurrentDictionary<Guid, (IReevePlugin, InfrastructureDeviceEventSink, string, PluginLoadContext?, string, IPluginFactory, IPluginHostServices, long)>());

        Set(manager, "<generationGuard>P", Reeve.Tests.Shared.PermissivePluginGenerationGuard.Instance);
        Set(manager, "instanceRevisions", new ConcurrentDictionary<Guid, RunningInstanceRevision>());
        Set(manager, "instanceGrantSnapshots", new ConcurrentDictionary<Guid, PluginGrantSnapshot>());

        return manager;
    }

    private static void Set(PluginInstanceManager manager, string name, object value) =>
        (typeof(PluginInstanceManager).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException(name + " field not found on PluginInstanceManager")).SetValue(manager, value);
}
