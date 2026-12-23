using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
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

    private static WorkflowBlockRegistry Empty() => new([], [], true);

    private static async Task<CompilationVerdict> CompileAsync(WorkflowCompilationService compiler, WorkflowVersion version) =>
        await compiler.EnsureAsync(version, null, CancellationToken.None);

    [Fact]
    public async Task A_block_registered_after_the_first_compile_is_compiled_against_by_the_same_service()
    {
        var registry = Empty();
        var compiler = TestWorkflowCompiler.CompilerOver(registry);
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
        var compiler = TestWorkflowCompiler.CompilerOver(registry);
        var version = VersionNaming(LateBlock);

        (await CompileAsync(compiler, version)).Diagnostics.Should().BeEmpty();

        registry.RemoveOwnedBlocks(LatePlugin, [LateBlock]);
        var after = await CompileAsync(compiler, version);

        after.IsValid.Should().BeFalse("a run of it would fail on a block nothing answers");
        after.Diagnostics.Select(d => d.RuleId).Should().Contain(CompilationRules.BlockTypeUnknown);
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
        var compiler = TestWorkflowCompiler.CompilerOver(registry);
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
        var compiler = TestWorkflowCompiler.CompilerOver(registry);
        var version = VersionNaming(LateBlock);
        (await CompileAsync(compiler, version)).Diagnostics.Should().BeEmpty();
        var generationBefore = ((IWorkflowBlocks)registry).Generation;

        registry.ReplaceOwnedBlocks("acme.other-plugin", [new DuplicateSubCanvasNameBlockFactory()]);

        registry.Find("acme.badshape").Should().BeNull();
        ((IWorkflowBlocks)registry).Generation.Should().Be(generationBefore);
        (await CompileAsync(compiler, version)).Diagnostics.Should().BeEmpty(
            "a shape the library cannot describe must not break the catalogue for every other block");
    }
}
