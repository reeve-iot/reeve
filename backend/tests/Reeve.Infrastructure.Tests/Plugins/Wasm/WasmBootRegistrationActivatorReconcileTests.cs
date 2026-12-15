using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Xunit;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmBootRegistrationActivatorReconcileTests
{
    private const string MissingTypeId = "acme.missed-broadcast";
    private const string PresentTypeId = "acme.already-live";

    private static string CreateWasmInstallRoot(params string[] pluginTypeIds)
    {
        var root = Path.Combine(Path.GetTempPath(), "WasmReconcileTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        foreach (var id in pluginTypeIds)
        {
            var dir = Path.Combine(root, id);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
                {
                  "pluginTypeId": "{{id}}",
                  "version": "1.0.0",
                  "displayName": "Wasm",
                  "loader": "wasm",
                  "minSdkVersion": "1.0.0",
                  "moduleAssetName": "plugin.wasm",
                  "abiVersion": "1.0.0",
                  "permissions": []
                }
                """);
            File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), [0x00, 0x61, 0x73, 0x6D]);
        }
        return root;
    }

    private static string CreateVersionedWasmInstallRoot(string pluginTypeId, params string[] versions)
    {
        var root = Path.Combine(Path.GetTempPath(), "WasmVersionDedup_" + Guid.NewGuid().ToString("N"));
        foreach (var version in versions)
        {
            var dir = Path.Combine(root, pluginTypeId, version);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
                {
                  "pluginTypeId": "{{pluginTypeId}}",
                  "version": "{{version}}",
                  "displayName": "Wasm",
                  "loader": "wasm",
                  "minSdkVersion": "1.0.0",
                  "moduleAssetName": "plugin.wasm",
                  "abiVersion": "1.0.0",
                  "permissions": []
                }
                """);
            File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), [0x00, 0x61, 0x73, 0x6D]);
        }
        return root;
    }

    private static PluginRegistry EmptyPluginRegistry() =>
        new(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new DiscoveryMatcherIndex(new List<DiscoveryMatcher>()));

    private static WorkflowBlockRegistry EmptyBlockRegistry() =>
        new(Array.Empty<IWorkflowBlockFactory>(), Array.Empty<IWorkflowBlockRegistration>(), true);

    private static TriggerPluginRegistry EmptyTriggerRegistry() =>
        new(Array.Empty<ITriggerPluginFactory>(), Array.Empty<ITriggerPluginRegistration>());

    private static WasmBootRegistrationActivator Build(
        IWasmRegistrar registrar,
        PluginRegistry pluginRegistry,
        WorkflowBlockRegistry blockRegistry,
        TriggerPluginRegistry triggerRegistry,
        string root) =>
        new(
            registrar,
            pluginRegistry,
            Options.Create(new PluginsOptions { PluginsDirectory = root }),
            NullLogger<WasmBootRegistrationActivator>.Instance,
            Reeve.Infrastructure.Tests.Plugins.EmptyInstallRecords.Scopes(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

    [Fact]
    public async Task Reconcile_registers_a_type_present_on_disk_but_missing_from_the_live_registry_and_skips_one_already_live()
    {
        var root = CreateWasmInstallRoot(MissingTypeId, PresentTypeId);

        var pluginRegistry = EmptyPluginRegistry();
        pluginRegistry.MarkInstanceless(PresentTypeId);

        var registrar = Substitute.For<IWasmRegistrar>();
        registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var manifest = ci.Arg<InstalledPluginManifest>();
                return Task.FromResult(new WasmRegisterOutcome(true, WasmPluginKind.Block, manifest.PluginTypeId, null));
            });

        var activator = Build(registrar, pluginRegistry, EmptyBlockRegistry(), EmptyTriggerRegistry(), root);

        var healed = await activator.ReconcileMissingAsync(CancellationToken.None);

        healed.Should().Be(1);
        await registrar.Received(1).RegisterOrReplaceAsync(
            Arg.Is<InstalledPluginManifest>(m => m.PluginTypeId == MissingTypeId), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await registrar.DidNotReceive().RegisterOrReplaceAsync(
            Arg.Is<InstalledPluginManifest>(m => m.PluginTypeId == PresentTypeId), Arg.Any<string?>(), Arg.Any<CancellationToken>());

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void Evict_is_the_registrars_eviction()
    {
        var registrar = Substitute.For<IWasmRegistrar>();
        registrar.EvictType(MissingTypeId).Returns(true);
        var activator = Build(registrar, EmptyPluginRegistry(), EmptyBlockRegistry(), EmptyTriggerRegistry(), root: Path.GetTempPath());

        activator.Evict(MissingTypeId).Should().BeTrue();
        registrar.Received(1).EvictType(MissingTypeId);
    }

    [Fact]
    public async Task Boot_registers_only_the_highest_installed_version_when_a_type_has_multiple_version_dirs()
    {
        var root = CreateVersionedWasmInstallRoot("acme.upgraded", "2.2.0", "2.10.0");

        var registered = new List<InstalledPluginManifest>();
        var registrar = Substitute.For<IWasmRegistrar>();
        registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var manifest = ci.Arg<InstalledPluginManifest>();
                registered.Add(manifest);
                return Task.FromResult(new WasmRegisterOutcome(true, WasmPluginKind.Block, manifest.PluginTypeId, null));
            });

        var activator = Build(registrar, EmptyPluginRegistry(), EmptyBlockRegistry(), EmptyTriggerRegistry(), root);

        await activator.ActivateAsync(CancellationToken.None);

        registered.Should().ContainSingle()
            .Which.Should().Match<InstalledPluginManifest>(
                m => m.PluginTypeId == "acme.upgraded" && m.Version == "2.10.0");

        Directory.Delete(root, recursive: true);
    }

    private static WasmBootRegistrationActivator BuildPinned(IWasmRegistrar registrar, string root, string pluginTypeId, string pinnedVersion) =>
        new(
            registrar,
            EmptyPluginRegistry(),
            Options.Create(new PluginsOptions { PluginsDirectory = root }),
            NullLogger<WasmBootRegistrationActivator>.Instance,
            Reeve.Infrastructure.Tests.Plugins.EmptyInstallRecords.Scopes(pluginTypeId, pinnedVersion, Guid.NewGuid()),
            runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

    [Fact]
    public async Task Boot_waits_for_a_pinned_version_that_is_not_on_disk_and_registers_nothing_from_a_guess()
    {
        var root = CreateWasmInstallRoot(MissingTypeId);
        var registrar = Substitute.For<IWasmRegistrar>();
        var activator = BuildPinned(registrar, root, MissingTypeId, "9.9.9");

        var scan = await activator.ActivateAsync(CancellationToken.None);

        scan.UnmetPins.Should().ContainKey(MissingTypeId).WhoseValue.Should().Be("9.9.9");
        await registrar.DidNotReceiveWithAnyArgs().RegisterOrReplaceAsync(default!, default, default);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task Reconcile_does_not_register_a_type_whose_pinned_version_is_not_on_disk()
    {
        var root = CreateWasmInstallRoot(MissingTypeId);
        var registrar = Substitute.For<IWasmRegistrar>();
        var activator = BuildPinned(registrar, root, MissingTypeId, "9.9.9");

        var healed = await activator.ReconcileMissingAsync(CancellationToken.None);

        healed.Should().Be(0);
        await registrar.DidNotReceiveWithAnyArgs().RegisterOrReplaceAsync(default!, default, default);

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task A_pinned_version_that_is_on_disk_is_registered_with_its_pin()
    {
        var root = CreateWasmInstallRoot(MissingTypeId);
        var registrar = Substitute.For<IWasmRegistrar>();
        registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult(new WasmRegisterOutcome(true, WasmPluginKind.Block, ci.Arg<InstalledPluginManifest>().PluginTypeId, null)));
        var activator = BuildPinned(registrar, root, MissingTypeId, "1.0.0");

        var healed = await activator.ReconcileMissingAsync(CancellationToken.None);

        healed.Should().Be(1);
        await registrar.Received(1).RegisterOrReplaceAsync(
            Arg.Is<InstalledPluginManifest>(m => m.PluginTypeId == MissingTypeId), "1.0.0", Arg.Any<CancellationToken>());

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task A_registrar_that_throws_for_one_type_does_not_stop_the_others_from_registering()
    {
        const string Broken = "acme.a-broken";
        var root = CreateWasmInstallRoot(Broken, MissingTypeId);
        var registrar = Substitute.For<IWasmRegistrar>();
        registrar.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(ci => ci.Arg<InstalledPluginManifest>().PluginTypeId == Broken
                ? Task.FromException<WasmRegisterOutcome>(new InvalidOperationException("boom"))
                : Task.FromResult(new WasmRegisterOutcome(true, WasmPluginKind.Block, MissingTypeId, null)));
        var activator = Build(registrar, EmptyPluginRegistry(), EmptyBlockRegistry(), EmptyTriggerRegistry(), root);

        var healed = await activator.ReconcileMissingAsync(CancellationToken.None);

        healed.Should().Be(1);
        await registrar.Received(1).RegisterOrReplaceAsync(
            Arg.Is<InstalledPluginManifest>(m => m.PluginTypeId == Broken), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await registrar.Received(1).RegisterOrReplaceAsync(
            Arg.Is<InstalledPluginManifest>(m => m.PluginTypeId == MissingTypeId), Arg.Any<string?>(), Arg.Any<CancellationToken>());

        Directory.Delete(root, recursive: true);
    }
}
