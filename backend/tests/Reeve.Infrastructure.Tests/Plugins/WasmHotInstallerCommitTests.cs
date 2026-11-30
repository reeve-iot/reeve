using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared.Fakes;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class WasmHotInstallerCommitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reeve-hotinstall-commit-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _repo = Guid.NewGuid();
    private readonly IPluginArtifactRePull _rePull = Substitute.For<IPluginArtifactRePull>();
    private readonly IWasmRegistrar _wasm = Substitute.For<IWasmRegistrar>();
    private readonly INativePluginTypeRegistrar _native = Substitute.For<INativePluginTypeRegistrar>();
    private readonly IPluginInstanceManager _instances = Substitute.For<IPluginInstanceManager>();
    private readonly FakeEnabledPluginInstanceIds _enabled = new();
    private readonly Reeve.Infrastructure.Automations.WorkflowBlockRegistry _blocks = new([], []);
    private readonly PluginRuntimeRecords _records = Reeve.Tests.Shared.TestPluginRuntimeRecords.Create();
    private const string Block = "acme.block";

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task A_native_registration_the_commit_refused_reloads_and_starts_no_instance()
    {
        var dir = Stage("""{"pluginTypeId":"acme.native","loader":"native","dllAssetName":"plugin.dll","version":"5.0.0"}""");
        _instances.GetRunningInstanceIds("acme.native").Returns(new[] { Guid.NewGuid() });
        RegistryCommit commit = _ => false;
        _native.RegisterFromDirectoryAsync(dir, "5.0.0", commit, Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(false, "acme.native", "superseded") { Result = new CallResult.Cancelled() });

        var outcome = await Installer().EnsureLocalAndActivateAsync(Event("acme.native"), commit, CancellationToken.None);

        await _instances.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
        await _instances.DidNotReceiveWithAnyArgs().StartInstanceWithResultAsync(default, default);
        outcome.Calls.Should().ContainSingle().Which.Result.Should().BeOfType<CallResult.Cancelled>();
    }

    [Fact]
    public async Task A_native_registration_that_was_declined_reloads_no_instance()
    {
        var dir = Stage("""{"pluginTypeId":"acme.native","loader":"native","dllAssetName":"plugin.dll","version":"5.0.0"}""");
        _instances.GetRunningInstanceIds("acme.native").Returns(new[] { Guid.NewGuid() });
        RegistryCommit commit = write => { write(); return true; };
        _native.RegisterFromDirectoryAsync(dir, "5.0.0", commit, Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(false, "acme.native", "invalid_assembly")
            {
                Result = new CallResult.Failed("invalid_assembly", "5.0.0") { RepeatsOnBoot = true },
            });

        var outcome = await Installer().EnsureLocalAndActivateAsync(Event("acme.native"), commit, CancellationToken.None);

        await _instances.DidNotReceiveWithAnyArgs().ReloadPluginInstanceWithResultAsync(default, default);
        await _instances.DidNotReceiveWithAnyArgs().StartInstanceWithResultAsync(default, default);
        outcome.Calls.Should().ContainSingle().Which.Result.Should().BeOfType<CallResult.Failed>();
    }

    [Fact]
    public async Task A_native_registration_that_committed_reloads_the_running_instances()
    {
        var dir = Stage("""{"pluginTypeId":"acme.native","loader":"native","dllAssetName":"plugin.dll","version":"5.0.0"}""");
        var running = Guid.NewGuid();
        _instances.GetRunningInstanceIds("acme.native").Returns(new[] { running });
        RegistryCommit commit = write => { write(); return true; };
        _native.RegisterFromDirectoryAsync(dir, "5.0.0", commit, Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(true, "acme.native", null) { Result = new CallResult.Ok("5.0.0") });

        await Installer().EnsureLocalAndActivateAsync(Event("acme.native"), commit, CancellationToken.None);

        await _instances.Received(1).ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_peer_activation_swaps_equal_blocks_through_its_commit_after_the_reloads()
    {
        var running = Guid.NewGuid();
        var (booted, incoming) = PrepareNativeSwap(running, TestBlockFactory.Int(Block, "Count"));
        IWorkflowBlockFactory? atReload = null;
        _instances.ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>())
            .Returns(_ => { atReload = _blocks.Find(Block); return new CallResult.Ok("5.0.0"); });
        var writes = 0;
        RegistryCommit commit = write => { writes++; write(); return true; };

        await Installer().EnsureLocalAndActivateAsync(Event("acme.native"), commit, CancellationToken.None);

        atReload.Should().BeSameAs(booted);
        _blocks.Find(Block).Should().BeSameAs(incoming);
        writes.Should().Be(1);
    }

    [Fact]
    public async Task A_direct_broadcast_activation_swaps_equal_blocks_and_records_the_outcome()
    {
        var running = Guid.NewGuid();
        var (_, incoming) = PrepareNativeSwap(running, TestBlockFactory.Int(Block, "Count"));
        _instances.ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok("5.0.0"));

        await Installer().EnsureLocalAndActivateAsync(Event("acme.native"), CancellationToken.None);

        _blocks.Find(Block).Should().BeSameAs(incoming);
        _records.Read("acme.native").Blocks.Should().Be(BlockSwapOutcome.Live("5.0.0"));
    }

    [Fact]
    public async Task A_peer_activation_whose_block_write_is_superseded_leaves_the_blocks()
    {
        var running = Guid.NewGuid();
        var (booted, _) = PrepareNativeSwap(running, TestBlockFactory.Int(Block, "Count"));
        _instances.ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok("5.0.0"));

        await Installer().EnsureLocalAndActivateAsync(Event("acme.native"), _ => false, CancellationToken.None);

        _blocks.Find(Block).Should().BeSameAs(booted);
        _records.Read("acme.native").Blocks.Should().BeNull();
    }

    [Fact]
    public async Task A_failed_reload_leaves_the_blocks_and_reports_the_fallback()
    {
        var running = Guid.NewGuid();
        var (booted, _) = PrepareNativeSwap(running, TestBlockFactory.Int(Block, "Count"));
        _instances.ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>())
            .Returns(new CallResult.Failed("the reload threw", "5.0.0"));

        await Installer().EnsureLocalAndActivateAsync(Event("acme.native"), CancellationToken.None);

        _blocks.Find(Block).Should().BeSameAs(booted);
        _records.Read("acme.native").Blocks!.Swapped.Should().BeFalse();
    }

    [Fact]
    public async Task A_peer_that_cannot_read_its_enabled_instances_leaves_the_blocks()
    {
        var running = Guid.NewGuid();
        var (booted, _) = PrepareNativeSwap(running, TestBlockFactory.Int(Block, "Count"));
        _instances.ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok("5.0.0"));
        _enabled.Fault = () => new InvalidOperationException("the database is down");

        var outcome = await Installer().EnsureLocalAndActivateAsync(Event("acme.native"), CancellationToken.None);

        outcome.Verdict.Should().Be(ActivationVerdict.Failed);
        _blocks.Find(Block).Should().BeSameAs(booted);
        _records.Read("acme.native").Blocks!.Reason.Should().Contain("enabled instances could not be read");
    }

    [Fact]
    public async Task A_changed_shape_leaves_the_blocks_on_the_peer_and_names_the_block()
    {
        var running = Guid.NewGuid();
        var (booted, _) = PrepareNativeSwap(running, TestBlockFactory.String(Block, "Count"));
        _instances.ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>()).Returns(new CallResult.Ok("5.0.0"));

        await Installer().EnsureLocalAndActivateAsync(Event("acme.native"), CancellationToken.None);

        _blocks.Find(Block).Should().BeSameAs(booted);
        _records.Read("acme.native").Blocks!.Reason.Should().Contain(Block);
    }

    [Fact]
    public async Task An_instanceless_peer_activation_whose_blocks_swap_succeeds_at_the_target()
    {
        var dir = Stage("""{"pluginTypeId":"acme.native","loader":"native","dllAssetName":"plugin.dll","version":"5.0.0"}""");
        var incoming = TestBlockFactory.Int(Block, "Count");
        _native.RegisterFromDirectoryAsync(dir, "5.0.0", Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(new NativeRegisterOutcome(false, "acme.native", "no_plugin_factory")
            {
                Instanceless = true,
                Blocks = Swap([incoming]),
            });

        var outcome = await Installer().EnsureLocalAndActivateAsync(Event("acme.native"), CancellationToken.None);

        outcome.Verdict.Should().Be(ActivationVerdict.Succeeded);
        _blocks.Find(Block).Should().BeSameAs(incoming);
    }

    private (IWorkflowBlockFactory Booted, IWorkflowBlockFactory Incoming) PrepareNativeSwap(
        Guid running, IWorkflowBlockFactory incoming)
    {
        var dir = Stage("""{"pluginTypeId":"acme.native","loader":"native","dllAssetName":"plugin.dll","version":"5.0.0"}""");
        var booted = TestBlockFactory.Int(Block, "Count");
        _blocks.ReplaceOwnedBlocks("acme.native", [booted]);
        _instances.GetRunningInstanceIds("acme.native").Returns(new[] { running });
        _native.RegisterFromDirectoryAsync(dir, "5.0.0", Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(_ => new NativeRegisterOutcome(true, "acme.native", null)
            {
                Result = new CallResult.Ok("5.0.0"),
                Blocks = Swap([incoming]),
            });
        return (booted, incoming);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_peer_activation_swaps_the_alert_subscribers_after_the_reloads_through_its_commit(bool current)
    {
        var running = Guid.NewGuid();
        var dir = Stage("""{"pluginTypeId":"acme.native","loader":"native","dllAssetName":"plugin.dll","version":"5.0.0"}""");
        var slots = new FakeAlertSubscriberSlots();
        var load = new PluginLoader.NativeFactoryLoadResult(null, null)
        {
            BootOnlyParts = BootOnlyPartKinds.AlertSubscribers,
            AlertSubscribers = [new PluginAlertSubscriberType(typeof(object), "acme.native", PluginManifestPermissions.Empty)],
        };
        _instances.GetRunningInstanceIds("acme.native").Returns(new[] { running });
        _native.RegisterFromDirectoryAsync(dir, "5.0.0", Arg.Any<RegistryCommit>(), Arg.Any<CancellationToken>())
            .Returns(_ => new NativeRegisterOutcome(true, "acme.native", null)
            {
                Result = new CallResult.Ok("5.0.0"),
                AlertSubscribers = NativeAlertSubscriberSwap.Prepare(
                    "acme.native", "5.0.0", load, slots, new NativeBootLedger(), _records, NullLogger.Instance),
            });
        var swapsAtReload = -1;
        _instances.ReloadPluginInstanceWithResultAsync(running, Arg.Any<CancellationToken>())
            .Returns(_ => { swapsAtReload = slots.Replacements.Count; return new CallResult.Ok("5.0.0"); });
        RegistryCommit commit = write =>
        {
            if (current)
                write();
            return current;
        };

        await Installer().EnsureLocalAndActivateAsync(Event("acme.native"), commit, CancellationToken.None);

        swapsAtReload.Should().Be(0);
        slots.Replacements.Should().ContainSingle();
        _records.Read("acme.native").AlertSubscribers.Should().Be(
            current ? AlertSubscriberSwapOutcome.Live("5.0.0") : null,
            "the generation commit the peer door passes decides whether the swap is current");
    }

    private NativeBlockSwap Swap(IReadOnlyList<IWorkflowBlockFactory> incoming) =>
        new("acme.native", "5.0.0", incoming, BootOnlyPartKinds.WorkflowBlocks, _blocks, new NativeBootLedger(),
            _records, NullLogger.Instance);

    [Fact]
    public async Task A_wasm_registration_the_commit_refused_activates_nothing()
    {
        Stage("""{"pluginTypeId":"acme.wasm","loader":"wasm","moduleAssetName":"m.wasm","abiVersion":"1.0.0","version":"5.0.0"}""");
        RegistryCommit commit = _ => false;
        _wasm.RegisterOrReplaceAsync(Arg.Any<InstalledPluginManifest>(), "5.0.0", commit, Arg.Any<CancellationToken>())
            .Returns(new WasmRegisterOutcome(false, WasmPluginKind.NotificationSink, "acme.wasm", "superseded")
            {
                Result = new CallResult.Cancelled(),
            });

        var outcome = await Installer().EnsureLocalAndActivateAsync(Event("acme.wasm"), commit, CancellationToken.None);

        await _instances.DidNotReceiveWithAnyArgs().StartInstanceWithResultAsync(default, default);
        await _instances.DidNotReceiveWithAnyArgs().StopInstanceWithResultAsync(default, default);
        outcome.Calls.Should().ContainSingle().Which.Result.Should().BeOfType<CallResult.Cancelled>();
    }

    private string Stage(string manifestJson)
    {
        var dir = Path.Combine(_root, _repo.ToString("D"), "5.0.0");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), manifestJson);
        _rePull.EnsureArtifactPresentAsync(_repo, "5.0.0", Arg.Any<CancellationToken>()).Returns(Task.FromResult(dir));
        return dir;
    }

    private PluginInstallEvent Event(string typeId) => new(_repo.ToString("D"), typeId, "5.0.0", string.Empty, "origin");

    private WasmHotInstaller Installer() =>
        new(_wasm, _instances, Substitute.For<IAutomationTriggerReloader>(), _enabled, _rePull, _native,
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
                timeProvider: TimeProvider.System,
                bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            Substitute.For<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            Substitute.For<Reeve.Infrastructure.Workloads.PluginRoll.IPluginRollFenceCheck>(),
            NullLogger<WasmHotInstaller>.Instance, runtimeRecords: _records);
}
