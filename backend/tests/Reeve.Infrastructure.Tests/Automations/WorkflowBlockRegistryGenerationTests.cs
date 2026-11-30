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
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Model;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowBlockRegistryGenerationTests
{
    private const string LateBlock = "acme.late";
    private const string LatePlugin = "acme.late-plugin";

    private static WorkflowVersion VersionNaming(string blockTypeId) => new(
        Guid.NewGuid(), Guid.NewGuid(), 1,
        $$$"""
        {"nodes":[{"id":"start","blockTypeId":"WorkflowInput","position":{"x":0,"y":0},"configuration":{}},
                  {"id":"n","blockTypeId":"{{{blockTypeId}}}","position":{"x":1,"y":0},"configuration":{}}],
         "edges":[{"id":"e1","sourceNodeId":"start","targetNodeId":"n","mappings":{}}]}
        """,
        null, null, Guid.NewGuid(), DateTimeOffset.UnixEpoch);

    private static WorkflowBlockRegistry Empty() => new([], []);

    private static async Task<CompilationVerdict> CompileAsync(WorkflowCompilationService compiler, WorkflowVersion version) =>
        await compiler.EnsureAsync(version, null, CancellationToken.None);

    [Fact]
    public async Task A_block_registered_after_the_first_compile_is_compiled_against_by_the_same_service()
    {
        var registry = Empty();
        var compiler = TestWorkflowEngine.CompilerOver(registry);
        var version = VersionNaming(LateBlock);

        var before = await CompileAsync(compiler, version);
        before.Diagnostics.Select(d => d.RuleId).Should().Contain(CompilationRules.BlockTypeUnknown);

        registry.ReplaceOwnedBlocks(LatePlugin, [new LateBlockFactory()]);
        var after = await CompileAsync(compiler, version);

        after.Diagnostics.Should().BeEmpty("the block is registered now, and the same version names nothing else");
    }

    [Fact]
    public async Task A_block_removed_after_a_compile_is_refused_by_the_same_service()
    {
        var registry = Empty();
        registry.ReplaceOwnedBlocks(LatePlugin, [new LateBlockFactory()]);
        var compiler = TestWorkflowEngine.CompilerOver(registry);
        var version = VersionNaming(LateBlock);

        (await CompileAsync(compiler, version)).Diagnostics.Should().BeEmpty();

        registry.RemoveOwnedBlocks(LatePlugin, [LateBlock]);
        var after = await CompileAsync(compiler, version);

        after.IsValid.Should().BeFalse("a run of it would fail on a block nothing answers");
        after.Diagnostics.Select(d => d.RuleId).Should().Contain(CompilationRules.BlockTypeUnknown);
    }

    [Fact]
    public async Task A_wasm_block_the_reconcile_registers_is_compiled_against_and_its_eviction_refuses_it_again()
    {
        var root = CreateWasmInstallRoot(LatePlugin);
        try
        {
            var registry = Empty();
            var pluginRegistry = new PluginRegistry(
                new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
                new DiscoveryMatcherIndex(new List<DiscoveryMatcher>()), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
            var triggerRegistry = new TriggerPluginRegistry([], []);
            var options = Options.Create(new PluginsOptions { PluginsDirectory = root });
            var activator = new WasmBootRegistrationActivator(
                Registrar(pluginRegistry, registry, triggerRegistry, options),
                pluginRegistry, options,
                NullLogger<WasmBootRegistrationActivator>.Instance,
            Reeve.Infrastructure.Tests.Plugins.EmptyInstallRecords.Scopes(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
            var compiler = TestWorkflowEngine.CompilerOver(registry);
            var version = VersionNaming(LateBlock);

            (await CompileAsync(compiler, version)).IsValid.Should().BeFalse();

            (await activator.ReconcileMissingAsync(CancellationToken.None)).Should().Be(1);
            (await CompileAsync(compiler, version)).Diagnostics.Should().BeEmpty(
                "the replica that missed the install broadcast has the block now");
            registry.Find(LateBlock)!.Source.Should().Contain(LatePlugin).And.Contain("1.0.0",
                "the block is named by the plugin and version that registered it");

            activator.Evict(LatePlugin).Should().BeTrue();
            var evicted = await CompileAsync(compiler, version);
            evicted.IsValid.Should().BeFalse("the plugin is uninstalled");
            evicted.Diagnostics.Select(d => d.RuleId).Should().Contain(CompilationRules.BlockTypeUnknown);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateWasmInstallRoot(string pluginTypeId)
    {
        var root = Path.Combine(Path.GetTempPath(), "WorkflowBlockRegistryGeneration_" + Guid.NewGuid().ToString("N"));
        var dir = Path.Combine(root, pluginTypeId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "Late",
              "loader": "wasm",
              "moduleAssetName": "plugin.wasm",
              "abiVersion": "1.0.0",
              "permissions": [],
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), [0x00, 0x61, 0x73, 0x6D]);
        return root;
    }

    private sealed class LateBlockFactory(string id = LateBlock) : IWorkflowBlockFactory
    {
        public string BlockTypeId => id;
        public string DisplayName => "Late";
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }

    private sealed class DuplicateSubCanvasNameBlockFactory : IWorkflowBlockFactory
    {
        public string BlockTypeId => "acme.badshape";
        public string DisplayName => "Bad shape";
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IReadOnlyCollection<string> SubCanvasNames => ["branch", "branch"];
        public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasInputs(string subCanvasName) => [];
        public IReadOnlyCollection<BlockPortDefinition> GetSubCanvasOutputs(string subCanvasName) => [];
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("WorkflowInput")]
    [InlineData("workflowinput")]
    [InlineData("WorkflowOutput")]
    [InlineData("WORKFLOWOUTPUT")]
    public async Task A_reserved_id_registered_after_a_compile_is_refused_and_the_next_compile_still_succeeds(
        string reservedId)
    {
        var registry = Empty();
        registry.ReplaceOwnedBlocks(LatePlugin, [new LateBlockFactory()]);
        var compiler = TestWorkflowEngine.CompilerOver(registry);
        var version = VersionNaming(LateBlock);
        (await CompileAsync(compiler, version)).Diagnostics.Should().BeEmpty();
        var generationBefore = ((IWorkflowBlocks)registry).Generation;

        registry.ReplaceOwnedBlocks("acme.other-plugin", [new LateBlockFactory(reservedId)]);

        registry.Find(reservedId).Should().BeNull();
        ((IWorkflowBlocks)registry).Generation.Should().Be(generationBefore);
        (await CompileAsync(compiler, version)).Diagnostics.Should().BeEmpty(
            "the reserved id must never reach the catalogue a later compile reads");
    }

    [Fact]
    public async Task A_block_whose_shape_the_library_refuses_is_refused_and_the_next_compile_still_succeeds()
    {
        var registry = Empty();
        registry.ReplaceOwnedBlocks(LatePlugin, [new LateBlockFactory()]);
        var compiler = TestWorkflowEngine.CompilerOver(registry);
        var version = VersionNaming(LateBlock);
        (await CompileAsync(compiler, version)).Diagnostics.Should().BeEmpty();
        var generationBefore = ((IWorkflowBlocks)registry).Generation;

        registry.ReplaceOwnedBlocks("acme.other-plugin", [new DuplicateSubCanvasNameBlockFactory()]);

        registry.Find("acme.badshape").Should().BeNull();
        ((IWorkflowBlocks)registry).Generation.Should().Be(generationBefore);
        (await CompileAsync(compiler, version)).Diagnostics.Should().BeEmpty(
            "a shape the library cannot describe must not break the catalogue for every other block");
    }

    [Theory]
    [InlineData("WorkflowInput")]
    [InlineData("workflowinput")]
    [InlineData("WorkflowOutput")]
    [InlineData("WORKFLOWOUTPUT")]
    public async Task A_wasm_block_under_a_reserved_id_is_refused_and_the_next_compile_still_succeeds(
        string reservedId)
    {
        var root = CreateWasmInstallRoot(LatePlugin);
        try
        {
            var registry = Empty();
            var pluginRegistry = new PluginRegistry(
                new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
                new DiscoveryMatcherIndex(new List<DiscoveryMatcher>()), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
            var triggerRegistry = new TriggerPluginRegistry([], []);
            var options = Options.Create(new PluginsOptions { PluginsDirectory = root });
            var activator = new WasmBootRegistrationActivator(
                Registrar(pluginRegistry, registry, triggerRegistry, options, reservedId),
                pluginRegistry, options,
                NullLogger<WasmBootRegistrationActivator>.Instance,
            Reeve.Infrastructure.Tests.Plugins.EmptyInstallRecords.Scopes(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
            var compiler = TestWorkflowEngine.CompilerOver(registry);
            var version = VersionNaming(LateBlock);

            (await activator.ReconcileMissingAsync(CancellationToken.None)).Should().Be(1);

            registry.Find(reservedId).Should().BeNull(
                "the compiler runs this id itself; a registered factory under it took every replica's next compile down");
            (await CompileAsync(compiler, version)).Diagnostics.Should().BeEmpty(
                "the valid block still registered, only the reserved one refused");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static WasmRegistrar Registrar(
        PluginRegistry pluginRegistry, WorkflowBlockRegistry registry, TriggerPluginRegistry triggerRegistry,
        IOptions<PluginsOptions> options, string? extraBlockId = null)
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        var blocks = new List<WasmBlockDescriptor> { new(LateBlock, "Late", null, null, [], [], IsIdempotent: true) };
        if (extraBlockId is not null)
            blocks.Add(new WasmBlockDescriptor(extraBlockId, "Extra", null, null, [], [], IsIdempotent: true));

        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", blocks, WasmPluginKind.Block)));

        return new WasmRegistrar(
            runtime, pluginRegistry, registry, triggerRegistry,
            Substitute.For<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            options,
            NullLogger<WasmRegistrar>.Instance,
            new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), TestTypeRegistry.Create(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
    }
}
