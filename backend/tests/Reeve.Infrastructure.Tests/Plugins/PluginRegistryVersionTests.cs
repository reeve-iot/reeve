using AwesomeAssertions;
using System.Runtime.Loader;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRegistryVersionTests
{
    private static PluginRegistry EmptyRegistry() =>
        new(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static WasmPluginFactoryProxy WasmProxy(string id) =>
        new(id, "/tmp/x.wasm",
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.NotificationSink, DisplayName: id),
            PluginManifestPermissions.Empty,
            Substitute.For<IWasmRuntime>());

    private sealed class NativeFactory(string id) : IPluginFactory
    {
        public string PluginTypeId { get; } = id;
        public string DisplayName => PluginTypeId;
        public string Description => string.Empty;
        public PluginCategory Category => PluginCategory.Output;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => Array.Empty<PluginConfigField>();
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void A_registered_factory_carries_the_version_it_was_registered_at()
    {
        var registry = EmptyRegistry();

        registry.TryRegister(WasmProxy("acme.sink"), PluginFactoryOrigin.HotWasm, "2.0.0").Should().BeTrue();

        registry.FindRegistered("acme.sink")?.Version.Should().Be("2.0.0");
        registry.FindRegistered("ACME.SINK")?.Version.Should().Be("2.0.0", "type ids compare without case");
    }

    [Fact]
    public void Replacing_a_factory_replaces_its_version()
    {
        var registry = EmptyRegistry();
        registry.TryRegister(WasmProxy("acme.sink"), PluginFactoryOrigin.HotWasm, "1.0.0");

        registry.TryRegister(WasmProxy("acme.sink"), PluginFactoryOrigin.HotWasm, "2.0.0").Should().BeTrue();

        registry.FindRegistered("acme.sink")?.Version.Should().Be("2.0.0");
    }

    [Fact]
    public void A_registration_at_no_version_replaces_a_versioned_one_with_none()
    {
        var registry = EmptyRegistry();
        registry.TryRegister(WasmProxy("acme.sink"), PluginFactoryOrigin.HotWasm, "1.0.0");

        registry.TryRegister(WasmProxy("acme.sink"), PluginFactoryOrigin.HotWasm, null);

        registry.FindRegistered("acme.sink")?.Version.Should().BeNull();
        registry.IsLoaded("acme.sink").Should().BeTrue();
    }

    [Fact]
    public void Marking_a_new_registration_only_version_replaces_the_old_version()
    {
        var registry = EmptyRegistry();
        registry.MarkInstanceless("acme.trigger", "1.0.0");

        registry.MarkInstanceless("acme.trigger", "2.0.0");

        registry.IsInstanceless("acme.trigger", "2.0.0").Should().BeTrue();
        registry.IsInstanceless("acme.trigger", "1.0.0").Should().BeFalse();
    }

    [Fact]
    public void A_mark_at_no_version_answers_a_query_at_no_version_and_no_pinned_one()
    {
        var registry = EmptyRegistry();
        registry.MarkInstanceless("acme.trigger", null);

        registry.IsInstanceless("acme.trigger", null).Should().BeTrue();
        registry.IsInstanceless("acme.trigger", "1.0.0").Should().BeFalse();
    }

    [Fact]
    public void Unregister_removes_the_version_with_the_factory()
    {
        var registry = EmptyRegistry();
        registry.TryRegister(WasmProxy("acme.sink"), PluginFactoryOrigin.HotWasm, "1.0.0");

        registry.Unregister("acme.sink").Should().BeTrue();

        registry.FindRegistered("acme.sink")?.Version.Should().BeNull();
        registry.IsLoaded("acme.sink").Should().BeFalse();
    }

    [Fact]
    public void A_refused_replacement_keeps_the_incumbent_and_its_version()
    {
        var registry = EmptyRegistry();
        var native = new NativeFactory("acme.sink");
        registry.TryRegister(native, PluginFactoryOrigin.HotNativeInstall, "1.0.0");

        registry.TryRegister(WasmProxy("acme.sink"), PluginFactoryOrigin.HotWasm, "2.0.0").Should().BeFalse();

        registry.Find("acme.sink").Should().BeSameAs(native);
        registry.FindRegistered("acme.sink")?.Version.Should().Be("1.0.0");
    }

    [Fact]
    public void A_same_version_reinstall_is_not_kept_when_its_factory_uses_a_different_load_context()
    {
        var bootContext = new AssemblyLoadContext("boot", isCollectible: true);
        var bootContexts = new Dictionary<string, AssemblyLoadContext> { ["acme.sink"] = bootContext };

        PluginRegistry.IsSameBootContext("acme.sink", typeof(NativeFactory).Assembly, bootContexts).Should().BeFalse();
        PluginRegistry.IsSameBootContext("acme.sink", typeof(NativeFactory).Assembly,
            new Dictionary<string, AssemblyLoadContext> { ["acme.sink"] = AssemblyLoadContext.Default }).Should().BeTrue();
        bootContext.Unload();
    }

    [Fact]
    public void The_boot_constructor_takes_versions_from_the_load()
    {
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["acme.a"] = new NativeFactory("acme.a"), ["acme.b"] = new NativeFactory("acme.b") },
            new DiscoveryMatcherIndex([]),
            versions: new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["ACME.A"] = "3.1.0" }, timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

        registry.FindRegistered("acme.a")?.Version.Should().Be("3.1.0");
        registry.FindRegistered("acme.b")?.Version.Should().BeNull("no pin selected it");
        registry.Find("acme.b").Should().NotBeNull();
    }

    [Fact]
    public void Every_change_of_an_entry_is_announced_and_a_refusal_is_not()
    {
        var registry = EmptyRegistry();
        var changed = new List<string>();
        registry.Changed += changed.Add;

        registry.TryRegister(new NativeFactory("acme.sink"), PluginFactoryOrigin.HotNativeInstall, "1.0.0");
        registry.TryRegister(WasmProxy("acme.sink"), PluginFactoryOrigin.HotWasm, "2.0.0");
        registry.Unregister("acme.sink");
        registry.Unregister("acme.sink");

        changed.Should().Equal("acme.sink", "acme.sink");
    }
}
