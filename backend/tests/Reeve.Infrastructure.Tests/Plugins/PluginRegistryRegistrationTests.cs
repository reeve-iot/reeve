using System.Collections.Concurrent;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginRegistryRegistrationTests
{
    private static PluginRegistry EmptyRegistry() =>
        new(new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static WasmPluginFactoryProxy WasmProxy(string id, WasmPluginKind kind = WasmPluginKind.NotificationSink) =>
        new(id, "/tmp/x.wasm",
            new WasmPluginDescriptor("1.0.0", [], kind, DisplayName: id),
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
    public void TryRegister_adds_a_new_factory_and_Find_returns_it()
    {
        var registry = EmptyRegistry();
        var factory = WasmProxy("acme.sink");

        registry.TryRegister(factory, PluginFactoryOrigin.HotWasm, null).Should().BeTrue();

        registry.IsLoaded("acme.sink").Should().BeTrue();
        registry.Find("acme.sink").Should().BeSameAs(factory);
    }

    [Fact]
    public void TryRegister_replaces_an_incumbent_wasm_proxy_with_the_same_id()
    {
        var registry = EmptyRegistry();
        var v1 = WasmProxy("acme.sink");
        var v2 = WasmProxy("acme.sink");
        registry.TryRegister(v1, PluginFactoryOrigin.HotWasm, null).Should().BeTrue();

        registry.TryRegister(v2, PluginFactoryOrigin.HotWasm, null).Should().BeTrue("an UPDATE re-install must replace the prior WASM proxy");

        registry.Find("acme.sink").Should().BeSameAs(v2);
    }

    [Fact]
    public void TryRegister_refuses_to_shadow_a_native_incumbent()
    {
        var registry = EmptyRegistry();
        var native = new NativeFactory("builtin.smtp");
        registry.TryRegister(native, PluginFactoryOrigin.HotNativeInstall, null).Should().BeTrue();

        registry.TryRegister(WasmProxy("builtin.smtp"), PluginFactoryOrigin.HotWasm, null).Should().BeFalse(
            "a WASM proxy must never shadow a native/built-in registration");

        registry.Find("builtin.smtp").Should().BeSameAs(native);
    }

    [Fact]
    public void TryRegister_native_install_replaces_an_incumbent_native_factory_on_update()
    {
        var registry = EmptyRegistry();
        var v1 = new NativeFactory("acme.adapter");
        var v2 = new NativeFactory("acme.adapter");
        registry.TryRegister(v1, PluginFactoryOrigin.HotNativeInstall, null).Should().BeTrue();

        registry.TryRegister(v2, PluginFactoryOrigin.HotNativeInstall, null).Should().BeTrue(
            "a native UPDATE must take over its own type id — the pre-fix guard refused this, which left the " +
            "catalogue serving the OLD factory's metadata and config schema until a restart");

        registry.Find("acme.adapter").Should().BeSameAs(v2);
    }

    [Fact]
    public void TryRegister_native_install_replaces_an_incumbent_wasm_proxy()
    {
        var registry = EmptyRegistry();
        var wasm = WasmProxy("contested.id");
        registry.TryRegister(wasm, PluginFactoryOrigin.HotWasm, null).Should().BeTrue();

        registry.TryRegister(new NativeFactory("contested.id"), PluginFactoryOrigin.HotNativeInstall, null)
            .Should().BeTrue(
                "boot seeds installed native manifests BEFORE the WASM activator runs (which then hits the " +
                "HotWasm rule), so native already wins this collision after any restart — declining here " +
                "would only defer the same outcome");

        registry.Find("contested.id").Should().NotBeSameAs(wasm);
    }

    [Fact]
    public void TryRegister_wasm_still_cannot_shadow_a_native_registration()
    {
        var registry = EmptyRegistry();
        var native = new NativeFactory("trusted.id");
        registry.TryRegister(native, PluginFactoryOrigin.HotNativeInstall, null).Should().BeTrue();

        registry.TryRegister(WasmProxy("trusted.id"), PluginFactoryOrigin.HotWasm, null).Should().BeFalse(
            "sandboxed guest code impersonating a trusted in-process type is a real privilege gain and stays refused");

        registry.Find("trusted.id").Should().BeSameAs(native);
    }

    [Fact]
    public void TryRegister_native_install_adds_a_brand_new_id()
    {
        var registry = EmptyRegistry();
        var factory = new NativeFactory("brand.new");

        registry.TryRegister(factory, PluginFactoryOrigin.HotNativeInstall, null).Should().BeTrue();

        registry.IsLoaded("brand.new").Should().BeTrue();
        registry.GetAll().Should().ContainSingle().Which.Should().BeSameAs(factory);
    }

    [Fact]
    public void TryRegister_refuses_an_origin_with_no_replacement_rule()
    {
        var registry = EmptyRegistry();
        var native = new NativeFactory("held.id");
        registry.TryRegister(native, PluginFactoryOrigin.HotNativeInstall, null).Should().BeTrue();

        registry.TryRegister(new NativeFactory("held.id"), (PluginFactoryOrigin)999, null).Should().BeFalse();

        registry.Find("held.id").Should().BeSameAs(native);
    }

    [Fact]
    public void Unregister_removes_a_registered_factory()
    {
        var registry = EmptyRegistry();
        registry.TryRegister(WasmProxy("acme.sink"), PluginFactoryOrigin.HotWasm, null);

        registry.Unregister("acme.sink").Should().BeTrue();

        registry.IsLoaded("acme.sink").Should().BeFalse();
        registry.Unregister("acme.sink").Should().BeFalse("removing an absent id is a no-op");
    }

    [Fact]
    public void Constructor_seeds_the_instanceless_set_and_IsInstanceless_reads_it()
    {
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(),
            new DiscoveryMatcherIndex([]), instancelessPluginTypeIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "acme.block" }, timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

        registry.IsInstanceless("acme.block").Should().BeTrue();
        registry.IsInstanceless("ACME.BLOCK").Should().BeTrue("ids are compared OrdinalIgnoreCase");
        registry.IsInstanceless("other").Should().BeFalse();
    }

    [Fact]
    public void MarkInstanceless_then_ClearInstanceless_toggles_IsInstanceless()
    {
        var registry = EmptyRegistry();
        registry.IsInstanceless("acme.trigger").Should().BeFalse();

        registry.MarkInstanceless("acme.trigger");
        registry.IsInstanceless("acme.trigger").Should().BeTrue();

        registry.ClearInstanceless("acme.trigger");
        registry.IsInstanceless("acme.trigger").Should().BeFalse();
    }

    [Fact]
    public async Task TryRegister_and_Find_are_safe_under_concurrent_access()
    {
        var registry = EmptyRegistry();
        const int writers = 8;
        const int perWriter = 250;

        var writeTasks = Enumerable.Range(0, writers).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < perWriter; i++)
            {
                registry.TryRegister(WasmProxy($"plugin.{w}.{i}"), PluginFactoryOrigin.HotWasm, null);
            }
        }));

        var readTask = Task.Run(() =>
        {
            for (var i = 0; i < writers * perWriter; i++)
            {
                _ = registry.GetAll().Count;
                _ = registry.Find($"plugin.0.{i % perWriter}");
            }
        });

        await Task.WhenAll(writeTasks.Append(readTask));

        registry.GetAll().Should().HaveCount(writers * perWriter);
        registry.Find("plugin.7.249").Should().NotBeNull();
    }

    [Fact]
    public void Find_and_GetAll_read_the_factories_seeded_through_the_constructor()
    {
        var seed = WasmProxy("seeded.sink");
        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory> { ["seeded.sink"] = seed },
            new DiscoveryMatcherIndex([]),
            instancelessPluginTypeIds: null, timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

        registry.Find("seeded.sink").Should().BeSameAs(seed);
        registry.GetAll().Should().ContainSingle().Which.Should().BeSameAs(seed);
        registry.IsInstanceless("seeded.sink").Should().BeFalse("a null instanceless set means no ids are instanceless");
    }

    [Fact]
    public void Boot_seed_stays_behaviour_identical_after_the_concurrent_backing_swap()
    {
        var sinkA = WasmProxy("seeded.a", WasmPluginKind.NotificationSink);
        var sinkB = WasmProxy("seeded.b", WasmPluginKind.HttpEndpoint);
        var matchers = new DiscoveryMatcherIndex([]);

        var registry = new PluginRegistry(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
            {
                ["seeded.a"] = sinkA,
                ["seeded.b"] = sinkB,
            },
            matchers, instancelessPluginTypeIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "seeded.b" }, timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

        registry.GetAll().Should().HaveCount(2).And.Contain(new IPluginFactory[] { sinkA, sinkB });
        registry.Find("seeded.a").Should().BeSameAs(sinkA);
        registry.Find("SEEDED.B").Should().BeSameAs(sinkB, "ids are matched OrdinalIgnoreCase as at boot");
        registry.IsLoaded("seeded.a").Should().BeTrue();

        registry.IsInstanceless("seeded.b").Should().BeTrue();
        registry.IsInstanceless("seeded.a").Should().BeFalse();

        registry.MatcherIndex.Should().BeSameAs(matchers);
    }
}
