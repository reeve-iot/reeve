using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Repairs;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Reeve.Tests.Shared.Fakes;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class NativeBlockSwapTests : IDisposable
{
    private const string Target = "2.0.0";
    private const string Booted = "1.0.0";
    private const string LazyTypeId = "lazy-dependency";
    private const string LazyBlock = "lazy-dependency-block";
    private const string BlocksOnlyTypeId = "blocks-only";
    private const string ControlFlowTypeId = "control-flow-block";
    private const string ControlFlowLoop = "control-flow.loop";
    private const string ControlFlowCounting = "control-flow.counting";
    private const string Counting = "blocks-only.counting";
    private const string Naming = "blocks-only.naming";

    private readonly List<string> _dirs = [];
    private readonly WorkflowBlockRegistry _blocks = new([], []);
    private readonly NativeBootLedger _ledger = new();
    private readonly PluginRuntimeRecords _records = TestPluginRuntimeRecords.Create();
    private readonly FakeAlertSubscriberSlots _alertSubscribers = new();
    private readonly PluginRegistry _plugins = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    public NativeBlockSwapTests() =>
        _pooled = Pools.Pooled.PooledPartsRig.RegistrarOver(_paths, _blocks, _ledger, _records, _alertSubscribers);

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Equal_shapes_replace_the_registered_blocks_after_the_instance_calls()
    {
        var booted = Boot(LazyTypeId, TestBlockFactory.Int(LazyBlock, "Count"));

        var outcome = await RegisterAsync("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
        outcome.Blocks!.CriterionFailure.Should().BeNull();
        var completed = await outcome.AfterInstanceCallsAsync([Reload(new CallResult.Ok(Target))], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live(Target));
        _blocks.Find(LazyBlock).Should().NotBeSameAs(booted.Single());
        _blocks.OwnerOf(LazyBlock).Should().Be(LazyTypeId);
        _records.Read(LazyTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(Target));
    }

    [Fact]
    public async Task A_block_id_the_new_version_adds_is_registered_with_the_swap()
    {
        Boot(BlocksOnlyTypeId, TestBlockFactory.Int(Counting, "Count"));

        var outcome = await RegisterAsync("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", BlocksOnlyTypeId);
        await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        _blocks.OwnedBy(BlocksOnlyTypeId).Select(f => f.BlockTypeId).Should().BeEquivalentTo([Counting, Naming]);
    }

    [Fact]
    public async Task A_block_that_is_not_an_action_is_refused_alone_and_named_in_the_outcome()
    {
        Boot(ControlFlowTypeId, TestBlockFactory.Int(ControlFlowCounting, "Count"));

        var outcome = await RegisterAsync("PluginWithControlFlowBlock", "PluginWithControlFlowBlock.dll", ControlFlowTypeId);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        _blocks.OwnedBy(ControlFlowTypeId).Select(f => f.BlockTypeId).Should().BeEquivalentTo([ControlFlowCounting]);
        _blocks.Find(ControlFlowLoop).Should().BeNull();
        completed.BlocksOutcome!.Swapped.Should().BeTrue();
        completed.BlocksOutcome.Refused.Should().Equal(ControlFlowLoop);
        completed.BlocksOutcome.Describe().Should().Contain($"`{ControlFlowLoop}`");
    }

    [Theory]
    [MemberData(nameof(InstanceCallsThatStopTheSwap))]
    public async Task An_instance_call_that_did_not_succeed_leaves_the_registered_blocks(CallResult result)
    {
        var booted = Boot(LazyTypeId, TestBlockFactory.Int(LazyBlock, "Count"));

        var outcome = await RegisterAsync("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync([Reload(new CallResult.Ok(Target)), Reload(result)], RegistryCommits.Immediate);

        completed.BlocksOutcome!.Result.Should().Be(PartSwapResult.NotSwapped);
        completed.BlocksOutcome.Describe().Should().StartWith("blocks not swapped:").And.NotContain("restart");
        _blocks.Find(LazyBlock).Should().BeSameAs(booted.Single());
    }

    public static TheoryData<CallResult> InstanceCallsThatStopTheSwap => new()
    {
        new CallResult.Failed("the reload threw", Target),
        new CallResult.Cancelled(),
        new CallResult.Refused(RefusalKind.Stopping),
        new CallResult.Ok(Booted),
    };

    [Fact]
    public async Task An_instance_left_at_another_version_is_named_as_such_and_not_as_a_failure()
    {
        Boot(LazyTypeId, TestBlockFactory.Int(LazyBlock, "Count"));

        var outcome = await RegisterAsync("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync([Start(new CallResult.Ok(Booted))], RegistryCommits.Immediate);

        completed.BlocksOutcome!.Reason.Should().Contain(Booted).And.Contain(Target).And.NotContain("did not succeed");
    }

    [Theory]
    [MemberData(nameof(InstanceCallsThatAllowTheSwap))]
    public async Task Instance_calls_that_ran_no_old_instance_do_not_stop_the_swap(ActivationCall call)
    {
        var booted = Boot(LazyTypeId, TestBlockFactory.Int(LazyBlock, "Count"));

        var outcome = await RegisterAsync("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync([call], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live(Target));
        _blocks.Find(LazyBlock).Should().NotBeSameAs(booted.Single());
    }

    public static TheoryData<ActivationCall> InstanceCallsThatAllowTheSwap => new()
    {
        Reload(new CallResult.SkippedSafeMode()),
        Start(new CallResult.SkippedSafeMode()),
        Start(new CallResult.NotStarted(NotStartedReason.RowDisabled)),
        Start(new CallResult.NotStarted(NotStartedReason.RowGone)),
        Reload(new CallResult.NotStarted(NotStartedReason.RowGone)),
        Reload(new CallResult.Gone()),
        Start(new CallResult.Gone()),
        Start(new CallResult.NotApplicable()),
    };

    [Fact]
    public async Task A_host_failure_of_the_activation_leaves_the_registered_blocks()
    {
        var booted = Boot(LazyTypeId, TestBlockFactory.Int(LazyBlock, "Count"));

        var outcome = await RegisterAsync("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync(
            [outcome.Call], RegistryCommits.Immediate, hostFailure: "the enabled instances could not be read: db down");

        completed.BlocksOutcome!.Result.Should().Be(PartSwapResult.NotSwapped);
        completed.BlocksOutcome.Reason.Should().Contain("enabled instances could not be read");
        _blocks.Find(LazyBlock).Should().BeSameAs(booted.Single());
        _ledger.BootOnlyPartsOf(LazyTypeId)!.TryGetVersion(BootOnlyPartKinds.WorkflowBlocks, out var version).Should().BeTrue();
        version.Should().Be(Booted);
    }

    [Fact]
    public async Task A_registration_call_that_failed_after_the_type_commit_leaves_the_registered_blocks()
    {
        var booted = Boot(LazyTypeId, TestBlockFactory.Int(LazyBlock, "Count"));

        var outcome = await RegisterAsync("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync(
            [outcome.Call, new ActivationCall(CallKind.Registration, new FaultSubject.Registration(LazyTypeId),
                new CallResult.Failed("the audit write threw", null))],
            RegistryCommits.Immediate);

        completed.BlocksOutcome!.Result.Should().Be(PartSwapResult.NotSwapped);
        _blocks.Find(LazyBlock).Should().BeSameAs(booted.Single());
    }

    [Fact]
    public async Task A_swap_records_the_blocks_version_and_keeps_the_boot_context_record()
    {
        var bootContext = new System.Runtime.Loader.AssemblyLoadContext("boot-parts", isCollectible: true);
        try
        {
            _ledger.RecordBootOnlyParts(LazyTypeId, BootOnlyPartKinds.Triggers | BootOnlyPartKinds.WorkflowBlocks, Booted, bootContext);
            Boot(LazyTypeId, TestBlockFactory.Int(LazyBlock, "Count"));

            var outcome = await RegisterAsync("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
            (await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate)).BlocksOutcome!.Swapped.Should().BeTrue();

            _ledger.BootOnlyPartContexts[LazyTypeId].Should().BeSameAs(bootContext);
            _ledger.BootOnlyPartVersions[LazyTypeId].Should().Be(Booted);
            var parts = _ledger.BootOnlyPartsOf(LazyTypeId)!;
            parts.TryGetVersion(BootOnlyPartKinds.WorkflowBlocks, out var blocks).Should().BeTrue();
            blocks.Should().Be(Target);
            parts.TryGetVersion(BootOnlyPartKinds.Triggers, out var triggers).Should().BeTrue();
            triggers.Should().Be(Booted);
            PluginRegistry.IsSameBootContext(LazyTypeId, _plugins.Find(LazyTypeId)!.GetType().Assembly, _ledger.BootOnlyPartContexts)
                .Should().BeFalse("the swapped version's factory is not held by boot parts, so its unload is re-checked");
        }
        finally
        {
            bootContext.Unload();
        }
    }

    [Fact]
    public async Task A_superseded_block_write_leaves_the_blocks_and_records_no_outcome()
    {
        var booted = Boot(LazyTypeId, TestBlockFactory.Int(LazyBlock, "Count"));
        var generation = _blocks.Generation;

        var outcome = await RegisterAsync("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync([], _ => false);

        completed.BlocksOutcome.Should().BeNull();
        _blocks.Find(LazyBlock).Should().BeSameAs(booted.Single());
        _blocks.Generation.Should().Be(generation);
        _records.Read(LazyTypeId).Blocks.Should().BeNull();
        _ledger.BootOnlyPartsOf(LazyTypeId)!.TryGetVersion(BootOnlyPartKinds.WorkflowBlocks, out var version).Should().BeTrue();
        version.Should().Be(Booted);
    }

    [Fact]
    public async Task An_instanceless_update_whose_blocks_swap_counts_as_registered_at_the_target()
    {
        Boot(BlocksOnlyTypeId, TestBlockFactory.Int(Counting, "Count"), TestBlockFactory.String(Naming, "Name"));

        var outcome = await RegisterAsync("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", BlocksOnlyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        ActivationOutcome.Ran(Target, [completed.Call], hostFailure: null, stopping: false).Verdict
            .Should().Be(ActivationVerdict.Succeeded);
        completed.BootOnlyPartsPending.Should().BeFalse();
    }

    [Fact]
    public async Task A_changed_shape_of_a_pooled_owner_swaps_at_once_to_the_declared_shape()
    {
        var booted = Boot(LazyTypeId, TestBlockFactory.String(LazyBlock, "Count"));

        var outcome = await RegisterAsync("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync([Reload(new CallResult.Ok(Target))], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live(Target));
        var registered = _blocks.Find(LazyBlock).Should().BeOfType<Reeve.Infrastructure.Plugins.Pools.Pooled.PooledWorkflowBlockFactory>().Subject;
        registered.Should().NotBeSameAs(booted.Single());
        registered.Inputs.Should().ContainSingle().Which.Type.Should().Be(PortValueType.Int);
        _records.Read(LazyTypeId).Blocks.Should().Be(BlockSwapOutcome.Live(Target));
    }

    [Fact]
    public async Task A_dropped_block_id_is_retired_with_the_swap_of_a_pooled_owner()
    {
        Boot(LazyTypeId, TestBlockFactory.Int(LazyBlock, "Count"), TestBlockFactory.Int("lazy-dependency-retired", "Count"));

        var outcome = await RegisterAsync("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome.Should().Be(BlockSwapOutcome.Live(Target));
        _blocks.OwnedBy(LazyTypeId).Select(factory => factory.BlockTypeId).Should().Equal(LazyBlock);
        _blocks.Find("lazy-dependency-retired").Should().BeNull();
    }

    [Fact]
    public async Task An_instanceless_update_whose_blocks_are_refused_stays_without_a_registration()
    {
        Boot(BlocksOnlyTypeId, TestBlockFactory.Int(Counting, "Count"));
        var directory = Stage("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", BlocksOnlyTypeId);
        _paths.Select(BlocksOnlyTypeId, new PluginAssemblyPathSelection.Resolved(Path.Combine(directory, "Elsewhere.dll"), Target, false));

        var outcome = await Registrar().RegisterFromDirectoryAsync(directory, Target, CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome!.Swapped.Should().BeFalse();
        ActivationOutcome.Ran(Target, [completed.Call], hostFailure: null, stopping: false).Verdict
            .Should().Be(ActivationVerdict.Failed);
        _blocks.OwnedBy(BlocksOnlyTypeId).Should().BeEmpty("a refused selection retires the blocks of the type");
    }

    [Fact]
    public async Task A_failed_activation_of_a_version_without_parts_leaves_the_previous_owner()
    {
        var first = await RegisterAsync("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
        await first.AfterInstanceCallsAsync([], RegistryCommits.Immediate);
        var previous = _pooled.CurrentOf(LazyTypeId);
        previous.Should().NotBeNull();
        var withoutParts = Stage("PluginWithLazyDependency", "PluginWithLazyDependency.dll", LazyTypeId);
        var manifestPath = Path.Combine(withoutParts, InstalledPluginManifest.FileName);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        var parts = manifest["declared"]!["parts"]!.AsObject();
        foreach (var name in parts.Select(part => part.Key).ToList())
            parts[name] = new System.Text.Json.Nodes.JsonArray();
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        var outcome = await Registrar().RegisterFromDirectoryAsync(withoutParts, "3.0.0", CancellationToken.None);
        var completed = await outcome.AfterInstanceCallsAsync([Reload(new CallResult.Failed("the reload threw", "3.0.0"))], RegistryCommits.Immediate);

        completed.BlocksOutcome!.Result.Should().Be(PartSwapResult.NotSwapped);
        _pooled.CurrentOf(LazyTypeId).Should().BeSameAs(previous);
        _blocks.Find(LazyBlock).Should().NotBeNull();
    }

    [Fact]
    public async Task A_first_install_registers_its_blocks_without_a_restart()
    {
        var outcome = await RegisterAsync("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", BlocksOnlyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        _blocks.OwnedBy(BlocksOnlyTypeId).Select(f => f.BlockTypeId).Should().BeEquivalentTo([Counting, Naming]);
        ActivationOutcome.Ran(Target, [completed.Call], hostFailure: null, stopping: false).Verdict
            .Should().Be(ActivationVerdict.Succeeded);
    }

    [Fact]
    public async Task A_swap_of_a_plugin_whose_only_boot_part_is_blocks_needs_no_restart()
    {
        _ledger.RecordBootOnlyParts(BlocksOnlyTypeId, BootOnlyPartKinds.WorkflowBlocks, Booted);
        Boot(BlocksOnlyTypeId, TestBlockFactory.Int(Counting, "Count"), TestBlockFactory.String(Naming, "Name"));

        var outcome = await RegisterAsync("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", BlocksOnlyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BootOnlyPartsPending.Should().BeFalse();
        completed.PendingBootOnlyPartKinds.Should().Be(BootOnlyPartKinds.None);
    }

    [Fact]
    public async Task A_block_another_plugin_owns_stays_with_that_owner_and_the_rest_swap()
    {
        var foreign = TestBlockFactory.String(Naming, "Name");
        _blocks.ReplaceOwnedBlocks("someone-else", [foreign]);

        var outcome = await RegisterAsync("PluginWithBlocksOnly", "PluginWithBlocksOnly.dll", BlocksOnlyTypeId);
        var completed = await outcome.AfterInstanceCallsAsync([], RegistryCommits.Immediate);

        completed.BlocksOutcome!.Swapped.Should().BeTrue();
        completed.BlocksOutcome.Refused.Should().Equal(Naming);
        completed.BlocksOutcome.Describe().Should().Contain($"`{Naming}`").And.Contain("refused");
        _blocks.Find(Naming).Should().BeSameAs(foreign);
        _blocks.OwnerOf(Counting).Should().Be(BlocksOnlyTypeId);
    }

    private IReadOnlyCollection<IWorkflowBlockFactory> Boot(string owner, params IWorkflowBlockFactory[] factories)
    {
        _blocks.ReplaceOwnedBlocks(owner, factories);
        _ledger.RecordPartsLoaded(owner, BootOnlyPartKinds.WorkflowBlocks, Booted);
        return factories;
    }

    private static ActivationCall Reload(CallResult result) =>
        new(CallKind.Reload, new FaultSubject.Instance(Guid.NewGuid()), result);

    private static ActivationCall Start(CallResult result) =>
        new(CallKind.Start, new FaultSubject.Instance(Guid.NewGuid()), result);

    private Task<NativeRegisterOutcome> RegisterAsync(string fixture, string entryDll, string pluginTypeId) =>
        Registrar().RegisterFromDirectoryAsync(Stage(fixture, entryDll, pluginTypeId), Target, CancellationToken.None);

    private NativeRegistrar Registrar() =>
        new(new PluginLoader(
                NullLogger<PluginLoader>.Instance,
                Substitute.For<IServiceScopeFactory>(),
                Options.Create(new PluginsOptions()),
                Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
                hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
                trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<IServiceScopeFactory>())),
            _plugins,
            NullLogger<NativeRegistrar>.Instance, new FakeTargetableTypes(), _records, _ledger, _blocks, _alertSubscribers,
            pooledParts: _pooled);

    private readonly Pools.Pooled.FakeAssemblyPaths _paths = new();
    private readonly Reeve.Infrastructure.Plugins.Pools.Pooled.PooledPartsRegistrar _pooled;

    private string Stage(string fixture, string entryDll, string pluginTypeId)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var built = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixture, "bin", config, TestBuildOutput.FixtureTargetFramework));
        Directory.Exists(built).Should().BeTrue($"the fixture must be built at {built}");

        var dir = Path.Combine(Path.GetTempPath(), "native-block-swap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        foreach (var file in Directory.GetFiles(built))
            File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), overwrite: true);

        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{Target}}",
              "displayName": "{{pluginTypeId}}",
              "loader": "native",
              "dllAssetName": "{{entryDll}}"
            }
            """);
        Reeve.Tests.Shared.DeclaredManifests.Declare(Path.Combine(dir, InstalledPluginManifest.FileName));
        _paths.Select(pluginTypeId, new PluginAssemblyPathSelection.Resolved(Path.GetFullPath(Path.Combine(dir, entryDll)), Target, false));
        return dir;
    }
}

internal sealed class TestBlockFactory(string blockTypeId, BlockPortDefinition input) : IWorkflowBlockFactory
{
    public static TestBlockFactory Int(string blockTypeId, string port) =>
        new(blockTypeId, new BlockPortDefinition(port, port, PortValueType.Int, false));

    public static TestBlockFactory String(string blockTypeId, string port) =>
        new(blockTypeId, new BlockPortDefinition(port, port, PortValueType.String, false));

    public string BlockTypeId => blockTypeId;
    public string DisplayName => blockTypeId;
    public string Description => "Test block";
    public string Category => "Test";
    public IReadOnlyCollection<BlockPortDefinition> Inputs => [input];
    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
    public IWorkflowBlockPlugin Create() => throw new NotSupportedException("Test block only.");
}
