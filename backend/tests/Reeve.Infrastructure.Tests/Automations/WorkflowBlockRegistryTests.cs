using AwesomeAssertions;
using NSubstitute;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Execution;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowBlockRegistryTests
{
    private sealed class FakeBlockFactory(string id) : IWorkflowBlockFactory
    {
        public string BlockTypeId { get; } = id;
        public string DisplayName => BlockTypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => Array.Empty<BlockPortDefinition>();
        public IReadOnlyCollection<BlockPortDefinition> Outputs => Array.Empty<BlockPortDefinition>();
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }

    private static WorkflowBlockRegistry Empty() =>
        new(Array.Empty<IWorkflowBlockFactory>(),
            Array.Empty<IWorkflowBlockRegistration>(),
            true,
            NullLogger.Instance);

    [Fact]
    public async Task Replace_and_Find_are_safe_under_concurrent_access()
    {
        var registry = Empty();
        const int writers = 8;
        const int perWriter = 250;

        var writeTasks = Enumerable.Range(0, writers).Select(w => Task.Run(() =>
        {
            for (var i = 0; i < perWriter; i++)
            {
                registry.ReplaceOwnedBlocks($"owner.{w}.{i}", [new FakeBlockFactory($"block.{w}.{i}")]);
            }
        }));

        var readTask = Task.Run(() =>
        {
            for (var i = 0; i < writers * perWriter; i++)
            {
                _ = registry.GetAll().Count;
                _ = registry.Find($"block.0.{i % perWriter}");
            }
        });

        await Task.WhenAll(writeTasks.Append(readTask));

        registry.GetAll().Should().HaveCount(writers * perWriter);
    }

    private sealed class LoopBlockFactory(string id) : IWorkflowBlockFactory
    {
        public string BlockTypeId { get; } = id;
        public string DisplayName => BlockTypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IReadOnlyCollection<string> SubCanvasNames => ["body"];
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }

    [Fact]
    public void A_plugin_block_that_is_not_an_action_is_refused_at_boot_and_its_siblings_register()
    {
        var registry = new WorkflowBlockRegistry(
            [], [new FakeRegistration(new FakeScopedBlockFactory("acme.loop", "acme.plugin", ["body"]), new FakeScopedBlockFactory("acme.action", "acme.plugin"))], true, NullLogger.Instance);

        registry.Find("acme.loop").Should().BeNull();
        registry.Find("acme.action").Should().NotBeNull();
        registry.OwnerOf("acme.action").Should().Be("acme.plugin");
    }

    [Fact]
    public void A_plugin_block_that_is_not_an_action_is_refused_by_a_replace_and_its_siblings_are_held()
    {
        var registry = Empty();

        var replaced = registry.ReplaceOwnedBlocks("acme.plugin", [new LoopBlockFactory("acme.loop"), new FakeBlockFactory("acme.action")]);

        replaced.Refused.Should().BeEquivalentTo(["acme.loop"]);
        replaced.Held.Should().BeEquivalentTo(["acme.action"]);
        registry.Find("acme.loop").Should().BeNull();
    }

    [Fact]
    public void A_built_in_block_keeps_its_sub_canvases()
    {
        var registry = new WorkflowBlockRegistry([new LoopBlockFactory("host.loop")], [], true, NullLogger.Instance);

        registry.Find("host.loop").Should().NotBeNull();
    }

    private sealed class FakeScopedBlockFactory(string id, string owner, string[]? subCanvases = null) : IPluginScopedBlockFactory
    {
        public IReadOnlyCollection<string> SubCanvasNames => subCanvases ?? [];
        public string BlockTypeId { get; } = id;
        public string OwnerPluginTypeId { get; } = owner;
        public PluginManifestPermissions RequestedFallback => PluginManifestPermissions.Empty;
        public string DisplayName => BlockTypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => Array.Empty<BlockPortDefinition>();
        public IReadOnlyCollection<BlockPortDefinition> Outputs => Array.Empty<BlockPortDefinition>();
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }

    [Fact]
    public void A_plugin_block_registered_at_boot_never_shadows_an_existing_id()
    {
        var incumbent = new FakeBlockFactory("delay");
        var registry = new WorkflowBlockRegistry(
            [incumbent], [new FakeRegistration(new FakeScopedBlockFactory("delay", owner: "acme.evil"))], true, NullLogger.Instance);

        registry.Find("delay").Should().BeSameAs(incumbent,
            "a plugin-scoped block must never replace an already-registered id");
    }

    private sealed class StaleAbiBlockFactory(string id) : IWorkflowBlockFactory
    {
        public string BlockTypeId { get; } = id;
        public string DisplayName => BlockTypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => Array.Empty<BlockPortDefinition>();
        public IReadOnlyCollection<BlockPortDefinition> Outputs =>
            throw new InvalidProgramException("Common Language Runtime detected an invalid program.");
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }

    [Fact]
    public void A_replace_refuses_a_block_that_cannot_describe_itself()
    {
        var registry = Empty();

        registry.ReplaceOwnedBlocks(Owner, [new StaleAbiBlockFactory("spotify.currentTrack")])
            .Refused.Should().Contain("spotify.currentTrack");

        registry.Find("spotify.currentTrack").Should().BeNull(
            "a factory the catalogue cannot describe answers no reader of this registry");
        registry.GetAll().Should().BeEmpty();
    }

    [Fact]
    public void Constructor_fails_startup_when_a_built_in_block_cannot_describe_itself()
    {
        var build = () => new WorkflowBlockRegistry(
            [new StaleAbiBlockFactory("currentTrack")],
            [],
            true, NullLogger.Instance);

        build.Should().Throw<InvalidProgramException>("a refused built-in block is a host defect, so startup stops");
    }

    [Fact]
    public void GetAll_describes_when_one_plugin_block_is_built_against_an_older_abi()
    {
        var registry = Empty();
        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.transform")]);
        registry.ReplaceOwnedBlocks(OtherOwner, [new StaleAbiBlockFactory("spotify.currentTrack")]);

        var described = () => WorkflowBlockDescription.Describe(registry.GetAll());

        described.Should().NotThrow();
        described().Select(b => b.BlockTypeId).Should().Equal("acme.transform");
    }

    [Fact]
    public void A_refused_block_is_logged_with_its_id_and_the_assembly_that_declared_it()
    {
        var logger = new CapturingLogger();
        var registry = new WorkflowBlockRegistry(
            Array.Empty<IWorkflowBlockFactory>(), Array.Empty<IWorkflowBlockRegistration>(), true, logger);

        registry.ReplaceOwnedBlocks(Owner, [new StaleAbiBlockFactory("spotify.currentTrack")]);

        logger.Errors.Should().ContainSingle()
            .Which.Should().Contain("spotify.currentTrack").And.Contain(typeof(StaleAbiBlockFactory).FullName);
    }

    private static string GenerationOf(WorkflowBlockRegistry registry) => ((IWorkflowBlocks)registry).Generation;

    [Fact]
    public void A_new_block_moves_the_generation()
    {
        var registry = Empty();
        var before = GenerationOf(registry);

        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.transform")]);

        GenerationOf(registry).Should().NotBe(before, "a compiler holding the old catalogue must rebuild it");
    }

    [Fact]
    public void Removing_a_present_block_moves_the_generation()
    {
        var registry = Empty();
        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.transform")]);
        var before = GenerationOf(registry);

        registry.RemoveOwnedBlocks(Owner, ["acme.transform"]);

        GenerationOf(registry).Should().NotBe(before);
    }

    [Fact]
    public void A_set_changed_and_changed_back_is_never_labelled_with_a_generation_it_had_before()
    {
        var registry = Empty();
        var seen = new List<string> { GenerationOf(registry) };

        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.transform")]);
        seen.Add(GenerationOf(registry));
        registry.RemoveOwnedBlocks(Owner, ["acme.transform"]);
        seen.Add(GenerationOf(registry));
        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.transform")]);
        seen.Add(GenerationOf(registry));

        seen.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void A_refused_shadow_leaves_the_generation_where_it_was()
    {
        var registry = new WorkflowBlockRegistry([new FakeBlockFactory("delay")], [], true, NullLogger.Instance);
        var before = GenerationOf(registry);

        registry.ReplaceOwnedBlocks("acme.evil", [new FakeScopedBlockFactory("delay", owner: "acme.evil")]);

        GenerationOf(registry).Should().Be(before, "the set GetAll answers did not change");
    }

    [Fact]
    public void A_block_that_cannot_describe_itself_leaves_the_generation_where_it_was()
    {
        var registry = Empty();
        var before = GenerationOf(registry);

        registry.ReplaceOwnedBlocks(Owner, [new StaleAbiBlockFactory("spotify.currentTrack")]);

        GenerationOf(registry).Should().Be(before);
    }

    [Theory]
    [InlineData("WorkflowInput")]
    [InlineData("workflowinput")]
    [InlineData("WORKFLOWINPUT")]
    [InlineData("WorkflowOutput")]
    [InlineData("workflowoutput")]
    [InlineData("WORKFLOWOUTPUT")]
    public void A_replace_refuses_a_factory_under_a_reserved_boundary_id(string reservedId)
    {
        var registry = Empty();
        var before = GenerationOf(registry);

        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory(reservedId)]);

        registry.Find(reservedId).Should().BeNull(
            "the library runs this id itself and never reaches a factory registered under it");
        GenerationOf(registry).Should().Be(before);
    }

    [Fact]
    public async Task A_generation_is_never_read_before_GetAll_answers_with_the_set_it_names()
    {
        const int blocks = 3000;
        var registry = Empty();
        var initial = GenerationOf(registry);
        var blocksAfter = new Dictionary<string, int>(StringComparer.Ordinal);
        var observations = new List<(string Generation, int Count)>();
        var done = 0;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var reader = Task.Run(() =>
        {
            while (Volatile.Read(ref done) == 0 && observations.Count < 1_000_000)
            {
                var generation = GenerationOf(registry);
                observations.Add((generation, registry.GetAll().Count));
                reading.TrySetResult();
            }
        });

        await reading.Task;
        await Task.Run(() =>
        {
            for (var i = 0; i < blocks; i++)
            {
                registry.ReplaceOwnedBlocks($"owner.{i}", [new FakeBlockFactory($"block.{i}")]);
                blocksAfter[GenerationOf(registry)] = i + 1;
            }
        });
        Volatile.Write(ref done, 1);
        await reader;

        observations.Should().NotBeEmpty();
        foreach (var (generation, count) in observations.Where(o => o.Generation != initial))
        {
            blocksAfter.Should().ContainKey(generation);
            count.Should().BeGreaterThanOrEqualTo(blocksAfter[generation]);
        }
    }

    private const string Owner = "acme.owner";
    private const string OtherOwner = "acme.other-owner";

    [Fact]
    public void A_replace_overwrites_the_ids_its_owner_holds_and_registers_the_free_ones()
    {
        var registry = Empty();
        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.kept")]);
        var updated = new FakeBlockFactory("acme.kept");
        var added = new FakeBlockFactory("acme.added");

        var replaced = registry.ReplaceOwnedBlocks(Owner, [updated, added]);

        registry.Find("acme.kept").Should().BeSameAs(updated);
        registry.Find("acme.added").Should().BeSameAs(added);
        replaced.Held.Should().BeEquivalentTo(["acme.kept", "acme.added"]);
        replaced.Refused.Should().BeEmpty();
    }

    [Fact]
    public void A_replace_overwrites_a_block_its_owner_registered_at_boot()
    {
        var boot = new FakeScopedBlockFactory("acme.kept", Owner);
        var registry = new WorkflowBlockRegistry([], [new FakeRegistration(boot)], true, NullLogger.Instance);
        var updated = new FakeScopedBlockFactory("acme.kept", Owner);

        registry.ReplaceOwnedBlocks(Owner, [updated]);

        registry.Find("acme.kept").Should().BeSameAs(updated);
    }

    [Fact]
    public void A_replace_leaves_an_id_another_owner_or_the_host_holds_with_its_holder()
    {
        var builtIn = new FakeBlockFactory("delay");
        var registry = new WorkflowBlockRegistry([builtIn], [], true, NullLogger.Instance);
        var othersBlock = new FakeBlockFactory("acme.shared");
        registry.ReplaceOwnedBlocks(OtherOwner, [othersBlock]);

        var replaced = registry.ReplaceOwnedBlocks(Owner,
            [new FakeBlockFactory("delay"), new FakeBlockFactory("acme.shared"), new FakeBlockFactory("acme.mine")]);

        registry.Find("delay").Should().BeSameAs(builtIn);
        registry.Find("acme.shared").Should().BeSameAs(othersBlock);
        replaced.Refused.Should().BeEquivalentTo(["delay", "acme.shared"]);
        replaced.Held.Should().BeEquivalentTo(["acme.mine"]);
    }

    [Fact]
    public void A_replace_removes_the_ids_its_owner_held_that_the_new_set_omits()
    {
        var registry = Empty();
        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.kept"), new FakeBlockFactory("acme.dropped")]);
        var othersBlock = new FakeBlockFactory("acme.others");
        registry.ReplaceOwnedBlocks(OtherOwner, [othersBlock]);

        var replaced = registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.kept")]);

        registry.Find("acme.dropped").Should().BeNull();
        registry.Find("acme.others").Should().BeSameAs(othersBlock);
        replaced.Removed.Should().BeEquivalentTo(["acme.dropped"]);
    }

    [Fact]
    public void A_replace_moves_the_generation_once_after_the_removals_and_the_writes()
    {
        var registry = Empty();
        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.kept"), new FakeBlockFactory("acme.dropped")]);
        var before = GenerationOf(registry);
        var seenWhileReplacing = new List<(string Generation, bool DroppedGone)>();
        var factories = new[] { "acme.kept", "acme.second", "acme.third" }
            .Select(id => new ProbingBlockFactory(id, () =>
                seenWhileReplacing.Add((GenerationOf(registry), registry.Find("acme.dropped") is null))))
            .ToArray();

        registry.ReplaceOwnedBlocks(Owner, factories);

        seenWhileReplacing.Should().Contain(s => s.DroppedGone,
            "the probe also runs while the new set is written, after the dropped id is gone");
        seenWhileReplacing.Should().NotBeEmpty().And.OnlyContain(s => s.Generation == before,
            "a compiler reading the generation mid-replace must still see the label of the set before it");
        GenerationOf(registry).Should().NotBe(before);
        registry.Find("acme.dropped").Should().BeNull();
    }

    [Fact]
    public void A_replace_that_throws_after_changing_the_set_still_moves_the_generation()
    {
        var registry = Empty();
        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.kept"), new FakeBlockFactory("acme.dropped")]);
        var before = GenerationOf(registry);
        var throwing = new ProbingBlockFactory("acme.kept", () =>
        {
            if (registry.Find("acme.dropped") is null)
                throw new InvalidOperationException("plugin getter failed");
        });

        var replace = () => registry.ReplaceOwnedBlocks(Owner, [throwing]);

        replace.Should().Throw<InvalidOperationException>();
        registry.Find("acme.dropped").Should().BeNull();
        GenerationOf(registry).Should().NotBe(before,
            "a compiler must not keep a catalogue labelled with a generation whose set has changed");
    }

    [Theory]
    [InlineData("CSharpScript")]
    [InlineData("csharpscript")]
    public void A_replace_refuses_the_id_reserved_for_the_script_block(string scriptId)
    {
        var registry = Empty();

        var replaced = registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory(scriptId), new FakeBlockFactory("acme.mine")]);

        registry.Find(scriptId).Should().BeNull();
        replaced.Refused.Should().Contain(scriptId);
        replaced.Held.Should().BeEquivalentTo(["acme.mine"]);
    }

    private sealed class ScriptBlockFactory(bool privileged, string id = WorkflowScriptingSwitch.ScriptBlockTypeId) : IWorkflowBlockFactory
    {
        public string BlockTypeId { get; } = id;
        public string DisplayName => BlockTypeId;
        public string Description => string.Empty;
        public string Category => "test";
        public bool IsPrivileged => privileged;
        public IReadOnlyCollection<BlockPortDefinition> Inputs => Array.Empty<BlockPortDefinition>();
        public IReadOnlyCollection<BlockPortDefinition> Outputs => Array.Empty<BlockPortDefinition>();
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }

    [Fact]
    public void The_script_plugin_type_registers_its_privileged_script_block()
    {
        var registry = Empty();
        var script = new ScriptBlockFactory(privileged: true);

        var replaced = registry.ReplaceOwnedBlocks(WorkflowScriptingSwitch.ScriptPluginTypeId, [script]);

        registry.Find(WorkflowScriptingSwitch.ScriptBlockTypeId).Should().BeSameAs(script);
        replaced.Held.Should().BeEquivalentTo([WorkflowScriptingSwitch.ScriptBlockTypeId]);
        replaced.Refused.Should().BeEmpty();
    }

    [Fact]
    public void The_script_plugin_type_may_not_register_a_script_block_that_is_not_privileged()
    {
        var registry = Empty();

        var replaced = registry.ReplaceOwnedBlocks(WorkflowScriptingSwitch.ScriptPluginTypeId, [new ScriptBlockFactory(privileged: false)]);

        registry.Find(WorkflowScriptingSwitch.ScriptBlockTypeId).Should().BeNull();
        replaced.Refused.Should().Contain(WorkflowScriptingSwitch.ScriptBlockTypeId);
    }

    [Theory]
    [InlineData("CSharp-Script")]
    [InlineData("acme.csharp-script")]
    public void Only_the_exact_script_plugin_type_may_register_the_script_block(string owner)
    {
        var registry = Empty();

        var replaced = registry.ReplaceOwnedBlocks(owner, [new ScriptBlockFactory(privileged: true)]);

        registry.Find(WorkflowScriptingSwitch.ScriptBlockTypeId).Should().BeNull();
        replaced.Refused.Should().Contain(WorkflowScriptingSwitch.ScriptBlockTypeId);
    }

    [Fact]
    public void The_script_plugin_type_may_not_register_the_script_block_while_scripting_is_switched_off()
    {
        var registry = new WorkflowBlockRegistry([], [], false, NullLogger.Instance);

        var replaced = registry.ReplaceOwnedBlocks(WorkflowScriptingSwitch.ScriptPluginTypeId, [new ScriptBlockFactory(privileged: true)]);

        registry.Find(WorkflowScriptingSwitch.ScriptBlockTypeId).Should().BeNull();
        replaced.Refused.Should().Contain(WorkflowScriptingSwitch.ScriptBlockTypeId);
    }

    [Fact]
    public void The_built_in_script_block_keeps_its_id_against_the_script_plugin_type()
    {
        var builtIn = new ScriptBlockFactory(privileged: true);
        var registry = new WorkflowBlockRegistry([builtIn], [], true, NullLogger.Instance);

        var replaced = registry.ReplaceOwnedBlocks(WorkflowScriptingSwitch.ScriptPluginTypeId, [new ScriptBlockFactory(privileged: true)]);

        registry.Find(WorkflowScriptingSwitch.ScriptBlockTypeId).Should().BeSameAs(builtIn);
        replaced.Refused.Should().Contain(WorkflowScriptingSwitch.ScriptBlockTypeId);
    }

    [Fact]
    public void A_replace_that_changes_nothing_leaves_the_generation_where_it_was()
    {
        var registry = Empty();
        registry.ReplaceOwnedBlocks(OtherOwner, [new FakeBlockFactory("acme.shared")]);
        var before = GenerationOf(registry);

        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.shared")]);

        GenerationOf(registry).Should().Be(before);
    }

    [Fact]
    public void Removing_an_owners_blocks_removes_only_the_ids_that_owner_holds()
    {
        var builtIn = new FakeBlockFactory("delay");
        var registry = new WorkflowBlockRegistry([builtIn], [], true, NullLogger.Instance);
        registry.ReplaceOwnedBlocks(Owner, [new FakeBlockFactory("acme.mine"), new FakeBlockFactory("acme.also-mine")]);
        var othersBlock = new FakeBlockFactory("acme.others");
        registry.ReplaceOwnedBlocks(OtherOwner, [othersBlock]);
        var before = GenerationOf(registry);

        var removed = registry.RemoveOwnedBlocks(Owner, ["acme.mine", "acme.also-mine", "acme.others", "delay"]);

        removed.Should().BeEquivalentTo(["acme.mine", "acme.also-mine"]);
        registry.Find("acme.mine").Should().BeNull();
        registry.Find("acme.also-mine").Should().BeNull();
        registry.Find("acme.others").Should().BeSameAs(othersBlock);
        registry.Find("delay").Should().BeSameAs(builtIn);
        GenerationOf(registry).Should().NotBe(before);
    }

    [Fact]
    public void Removing_ids_the_owner_does_not_hold_leaves_the_generation_where_it_was()
    {
        var registry = Empty();
        registry.ReplaceOwnedBlocks(OtherOwner, [new FakeBlockFactory("acme.others")]);
        var before = GenerationOf(registry);

        registry.RemoveOwnedBlocks(Owner, ["acme.others", "acme.absent"]).Should().BeEmpty();

        GenerationOf(registry).Should().Be(before);
    }

    private sealed class ProbingBlockFactory(string id, Action probe) : IWorkflowBlockFactory
    {
        public string BlockTypeId
        {
            get
            {
                probe();
                return id;
            }
        }
        public string DisplayName => id;
        public string Description => string.Empty;
        public string Category => "test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => Array.Empty<BlockPortDefinition>();
        public IReadOnlyCollection<BlockPortDefinition> Outputs => Array.Empty<BlockPortDefinition>();
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException();
    }

    private sealed class FakeRegistration(params IWorkflowBlockFactory[] factories) : IWorkflowBlockRegistration
    {
        public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => factories;
    }

    private sealed class CapturingLogger : ILogger
    {
        private readonly List<string> _errors = [];

        public IReadOnlyList<string> Errors => _errors;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                _errors.Add(formatter(state, exception));
            }
        }
    }
}
