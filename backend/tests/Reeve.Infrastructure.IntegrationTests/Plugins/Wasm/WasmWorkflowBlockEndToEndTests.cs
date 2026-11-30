using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Wasm;

public sealed class WasmWorkflowBlockEndToEndTests
{
    private static readonly string FixtureWasmDir = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm"));

    private static WasmRegistrar NewRegistrarWithRealRuntime(
        IWasmRuntime runtime, PluginRegistry pluginRegistry, WorkflowBlockRegistry blockRegistry) =>
        new(
            runtime,
            pluginRegistry,
            blockRegistry,
            new TriggerPluginRegistry(Array.Empty<ITriggerPluginFactory>(), Array.Empty<ITriggerPluginRegistration>()),
            Substitute.For<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Options.Create(new PluginsOptions()),
            NullLogger<WasmRegistrar>.Instance,
            new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), TestTypeRegistry.Create(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

    private static PluginRegistry EmptyPluginRegistry() =>
        new(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new DiscoveryMatcherIndex(new List<DiscoveryMatcher>()),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static WorkflowBlockContext NewContext() => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = Substitute.For<IServiceProvider>(),
    };

    private static string GreetingOf(IReadOnlyDictionary<string, object?> outputs)
    {
        outputs.Should().ContainKey("greeting");
        var value = outputs["greeting"];
        value.Should().BeOfType<JsonElement>();
        return ((JsonElement)value!).GetString()!;
    }

    [Fact]
    public async Task Real_wasm_block_runs_through_the_full_host_chain_on_real_libextism()
    {
        File.Exists(Path.Combine(FixtureWasmDir, "reeve-plugin.json")).Should().BeTrue(
            $"the committed WASM manifest must exist under {FixtureWasmDir}");
        File.Exists(Path.Combine(FixtureWasmDir, "workflow-block-hello.wasm")).Should().BeTrue(
            $"the committed WASM module must exist under {FixtureWasmDir}");

        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new Reeve.Tests.Shared.Fakes.TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var registry = new WorkflowBlockRegistry(
            Array.Empty<IWorkflowBlockFactory>(), Array.Empty<IWorkflowBlockRegistration>());
        var pluginRegistry = EmptyPluginRegistry();
        var registrar = NewRegistrarWithRealRuntime(runtime, pluginRegistry, registry);

        var manifests = InstalledPluginManifest.ScanInstallRoot(FixtureWasmDir);
        manifests.Should().NotBeEmpty("the committed install dir must carry a loader=wasm manifest");

        foreach (var manifest in manifests)
        {
            var outcome = await registrar.RegisterOrReplaceAsync(manifest, null, CancellationToken.None);
            outcome.Registered.Should().BeTrue(
                "the registrar must gate (real describe()) and register the loader=wasm block plugin");
            outcome.Kind.Should().Be(WasmPluginKind.Block);
        }

        pluginRegistry.IsInstanceless(manifests[0].PluginTypeId).Should().BeTrue();

        var factory = registry.Find("hello");
        factory.Should().NotBeNull(
            "the 'hello' block declared inside the real .wasm module must be resolvable through " +
            "the registry once the registrar has registered the WASM plugin");

        var plugin = factory!.Create();
        plugin.Should().BeOfType<WasmWorkflowBlockPlugin>();

        var context = NewContext();
        var outputs = await plugin.ExecuteAsync(
            new Dictionary<string, object?> { ["name"] = "World" },
            context,
            CancellationToken.None);

        GreetingOf(outputs).Should().Be("Hello, World!");

        var outputs2 = await plugin.ExecuteAsync(
            new Dictionary<string, object?> { ["name"] = "Ç;" },
            context,
            CancellationToken.None);

        GreetingOf(outputs2).Should().Be("Hello, Ç;!");
    }
}
