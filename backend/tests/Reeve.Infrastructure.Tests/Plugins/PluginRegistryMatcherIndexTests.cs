using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRegistryMatcherIndexTests
{
    private const string Updated = "acme.dlna";
    private const string Other = "acme.esphome";

    private static PluginRegistry Registry(params MatcherFactory[] booted) =>
        new(
            booted.ToDictionary(f => f.PluginTypeId, f => (IPluginFactory)f, StringComparer.OrdinalIgnoreCase),
            new DiscoveryMatcherIndex([.. booted.SelectMany(f => f.Matchers)]),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static bool Register(PluginRegistry registry, MatcherFactory factory) =>
        registry.TryRegister(factory, PluginFactoryOrigin.HotNativeInstall, "2.0.0", factory.Matchers);

    private static DiscoveredCandidate Candidate(string service) =>
        new("mdns", service, null, new Dictionary<string, object?> { ["service"] = service });

    [Fact]
    public void An_update_matches_with_the_new_matchers_and_no_longer_with_the_old_ones()
    {
        var registry = Registry(new MatcherFactory(Updated, "_old._tcp"), new MatcherFactory(Other, "_other._tcp"));

        Register(registry, new MatcherFactory(Updated, "_new._tcp")).Should().BeTrue();

        registry.MatcherIndex.Match(Candidate("_new._tcp")).Should().Be(Updated);
        registry.MatcherIndex.Match(Candidate("_old._tcp")).Should().BeNull();
        registry.MatcherIndex.Match(Candidate("_other._tcp")).Should().Be(Other);
    }

    [Fact]
    public void An_update_keeps_the_plugins_place_in_the_matching_order()
    {
        var registry = Registry(new MatcherFactory(Updated, "_shared._tcp"), new MatcherFactory(Other, "_shared._tcp"));

        Register(registry, new MatcherFactory(Updated, "_shared._tcp", "_new._tcp"));

        registry.MatcherIndex.Match(Candidate("_shared._tcp")).Should().Be(Updated);
    }

    [Fact]
    public void A_first_install_matches_after_the_plugins_already_indexed()
    {
        var registry = Registry(new MatcherFactory(Other, "_shared._tcp"));

        Register(registry, new MatcherFactory(Updated, "_shared._tcp"));

        registry.MatcherIndex.Match(Candidate("_shared._tcp")).Should().Be(Other);
    }

    [Fact]
    public void An_update_that_drops_its_matchers_leaves_none_of_them()
    {
        var registry = Registry(new MatcherFactory(Updated, "_old._tcp"), new MatcherFactory(Other, "_other._tcp"));

        Register(registry, new MatcherFactory(Updated));

        registry.MatcherIndex.HasMatchersFor(Updated).Should().BeFalse();
        registry.MatcherIndex.Match(Candidate("_other._tcp")).Should().Be(Other);
    }

    [Fact]
    public void A_first_install_adds_its_matchers()
    {
        var registry = Registry(new MatcherFactory(Other, "_other._tcp"));

        Register(registry, new MatcherFactory(Updated, "_new._tcp"));

        registry.MatcherIndex.Match(Candidate("_new._tcp")).Should().Be(Updated);
        registry.MatcherIndex.Match(Candidate("_other._tcp")).Should().Be(Other);
    }

    [Fact]
    public void An_uninstall_drops_the_plugins_matchers_and_keeps_the_others()
    {
        var registry = Registry(new MatcherFactory(Updated, "_old._tcp"), new MatcherFactory(Other, "_other._tcp"));

        registry.Unregister(Updated).Should().BeTrue();

        registry.MatcherIndex.Match(Candidate("_old._tcp")).Should().BeNull();
        registry.MatcherIndex.Match(Candidate("_other._tcp")).Should().Be(Other);
    }

    [Fact]
    public void A_refused_registration_keeps_the_incumbents_matchers()
    {
        var registry = Registry(new MatcherFactory(Updated, "_old._tcp"));
        var wasm = new WasmPluginFactoryProxy(
            Updated, "/tmp/x.wasm", new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink),
            PluginManifestPermissions.Empty, Substitute.For<IWasmRuntime>());

        registry.TryRegister(wasm, PluginFactoryOrigin.HotWasm, "2.0.0", []).Should().BeFalse();

        registry.MatcherIndex.Match(Candidate("_old._tcp")).Should().Be(Updated);
    }

    private sealed class MatcherFactory(string id, params string[] services) : IPluginFactory
    {
        public IReadOnlyList<DiscoveryMatcher> Matchers => DiscoveryMatcher.From(PluginTypeId, DiscoveryMatchers);
        public string PluginTypeId { get; } = id;
        public string DisplayName => PluginTypeId;
        public string Description => string.Empty;
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers =>
            [.. services.Select(service => new PluginDiscoveryMatcher("mdns", new Dictionary<string, string> { ["service"] = service }))];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices) =>
            throw new NotSupportedException();
    }
}
