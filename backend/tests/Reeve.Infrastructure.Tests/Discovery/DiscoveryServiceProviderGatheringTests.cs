using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Discovery;

public sealed class DiscoveryServiceProviderGatheringTests
{
    private sealed class StubProvider(string type) : IDiscoveryProvider
    {
        public string ProviderType => type;

        public Task<IReadOnlyList<DiscoveredCandidate>> DiscoverAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DiscoveredCandidate>>(Array.Empty<DiscoveredCandidate>());
    }

    [Fact]
    public void GetActiveProviders_includes_di_and_plugin_providers()
    {
        var di = new IDiscoveryProvider[] { new StubProvider("mdns") };

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetDiscoveryProviders()
            .Returns(new IDiscoveryProvider[] { new StubProvider("unifi") });

        var service = CreateService(di, instanceManager);

        service.GetActiveProviders().Select(p => p.ProviderType)
            .Should().Contain(new[] { "mdns", "unifi" });
    }

    [Fact]
    public void GetActiveProviders_reflects_plugin_providers_fresh_each_call()
    {
        var di = new IDiscoveryProvider[] { new StubProvider("mdns") };

        var instanceManager = Substitute.For<IPluginInstanceManager>();
        instanceManager.GetDiscoveryProviders()
            .Returns(Array.Empty<IDiscoveryProvider>());

        var service = CreateService(di, instanceManager);

        service.GetActiveProviders().Select(p => p.ProviderType).Should().BeEquivalentTo(new[] { "mdns" });

        instanceManager.GetDiscoveryProviders()
            .Returns(new IDiscoveryProvider[] { new StubProvider("unifi") });

        service.GetActiveProviders().Select(p => p.ProviderType)
            .Should().BeEquivalentTo(new[] { "mdns", "unifi" });
    }

    private static DiscoveryService CreateService(
        IEnumerable<IDiscoveryProvider> providers,
        IPluginInstanceManager instanceManager)
    {
        var registry = new PluginRegistry(
            factories: new Dictionary<string, IPluginFactory>(),
            matcherIndex: new DiscoveryMatcherIndex(Array.Empty<DiscoveryMatcher>()), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

        var safeModeState = Substitute.For<ISafeModeState>();

        return new DiscoveryService(
            scopeFactory: Substitute.For<IServiceScopeFactory>(),
            providers: providers,
            pluginRegistry: registry,
            pluginInstanceManager: instanceManager,
            options: Options.Create(new DiscoveryOptions()),
            metrics: new DomainMetrics(new NoOpMeterFactory()),
            safeModeState: safeModeState,
            systemClock: Substitute.For<ISystemClock>(),
            logger: NullLogger<DiscoveryService>.Instance);
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly List<Meter> meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version);
            meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in meters)
                meter.Dispose();
        }
    }
}
