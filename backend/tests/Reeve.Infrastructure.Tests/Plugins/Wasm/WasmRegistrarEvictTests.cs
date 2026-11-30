using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmRegistrarEvictTests
{
    private const string TypeId = "acme.evicted";

    private readonly IWasmRuntime _runtime = Substitute.For<IWasmRuntime>();
    private readonly Dictionary<IWasmModule, WasmBlockDescriptor[]> _blocksByModule = [];
    private readonly WorkflowBlockRegistry _blocks = new([], []);
    private readonly WasmRegistrar _registrar;

    public WasmRegistrarEvictTests()
    {
        _runtime.DescribeAsync(Arg.Any<IWasmModule>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new WasmPluginDescriptor("1.0.0", _blocksByModule[call.Arg<IWasmModule>()], WasmPluginKind.Block)));
        _registrar = new WasmRegistrar(
            _runtime,
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
                timeProvider: TimeProvider.System,
                bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            _blocks, new TriggerPluginRegistry([], []),
            Substitute.For<IServiceScopeFactory>(), NullLoggerFactory.Instance,
            Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
            NullLogger<WasmRegistrar>.Instance, new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), TestTypeRegistry.Create(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
    }

    [Fact]
    public async Task Evicting_a_type_removes_its_wasm_block_registration()
    {
        await RegisterAsync(TypeId, TypeId);

        _registrar.EvictType(TypeId).Should().BeTrue();

        _blocks.Find(TypeId).Should().BeNull();
    }

    [Theory]
    [InlineData("acme.native-plugin")]
    [InlineData(TypeId)]
    public void Evicting_a_type_leaves_a_native_block_of_the_same_id_untouched(string nativeOwner)
    {
        var nativeBlock = Substitute.For<IWorkflowBlockFactory>();
        nativeBlock.BlockTypeId.Returns(TypeId);
        _blocks.ReplaceOwnedBlocks(nativeOwner, [nativeBlock]);

        _registrar.EvictType(TypeId).Should().BeFalse();

        _blocks.Find(TypeId).Should().BeSameAs(nativeBlock, "native blocks stay until restart, even those of the evicted type");
    }

    [Fact]
    public async Task Evicting_a_type_removes_every_block_id_it_owns_and_forgets_its_index()
    {
        const string extraBlockId = "acme.evicted.second-block";
        await RegisterAsync(TypeId, TypeId, extraBlockId);
        var nativeBlock = Substitute.For<IWorkflowBlockFactory>();
        nativeBlock.BlockTypeId.Returns("builtin.unrelated-block");
        _blocks.ReplaceOwnedBlocks("acme.native-plugin", [nativeBlock]);

        _registrar.EvictType(TypeId).Should().BeTrue();

        _blocks.Find(TypeId).Should().BeNull();
        _blocks.Find(extraBlockId).Should().BeNull();
        _blocks.Find("builtin.unrelated-block").Should().BeSameAs(nativeBlock);
        _registrar.GetRegisteredBlockIds(TypeId).Should().BeNull("a reinstall starts clean");
    }

    [Fact]
    public async Task Evicting_a_type_leaves_a_block_of_its_id_that_another_wasm_plugin_owns()
    {
        const string q = "acme.plugin-q";
        await RegisterAsync(q, TypeId);
        var qBlock = _blocks.Find(TypeId);
        await RegisterAsync(TypeId, "acme.evicted.own-block");

        _registrar.EvictType(TypeId).Should().BeTrue();

        _blocks.Find("acme.evicted.own-block").Should().BeNull();
        _blocks.Find(TypeId).Should().BeSameAs(qBlock, "the block under the evicted type's id belongs to Q");
    }

    private async Task RegisterAsync(string pluginTypeId, params string[] blockIds)
    {
        var module = Substitute.For<IWasmModule>();
        _blocksByModule[module] = blockIds
            .Select(id => new WasmBlockDescriptor(id, id, null, null, [], [], IsIdempotent: true))
            .ToArray();
        _runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        var outcome = await _registrar.RegisterOrReplaceAsync(Manifest(pluginTypeId), "1.0.0", CancellationToken.None);
        outcome.Registered.Should().BeTrue();
    }

    private static InstalledPluginManifest Manifest(string pluginTypeId)
    {
        var dir = Path.Combine(Path.GetTempPath(), "WasmRegistrarEvictTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "Wasm",
              "loader": "wasm",
              "moduleAssetName": "m.wasm",
              "abiVersion": "1.0.0",
              "permissions": [],
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "m.wasm"), [0x00, 0x61, 0x73, 0x6D]);
        return InstalledPluginManifest.TryRead(dir)!;
    }
}
