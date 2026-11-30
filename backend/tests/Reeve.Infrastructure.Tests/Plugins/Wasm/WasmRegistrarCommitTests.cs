using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmRegistrarCommitTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private static string Install(string pluginTypeId)
    {
        var dir = Path.Combine(Path.GetTempPath(), "WasmRegistrarCommitTests_" + Guid.NewGuid().ToString("N"));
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
        return dir;
    }

    private static InstalledPluginManifest Manifest(string pluginTypeId) => InstalledPluginManifest.TryRead(Install(pluginTypeId))!;

    private sealed class Rig
    {
        public IWasmRuntime Runtime { get; } = Substitute.For<IWasmRuntime>();
        public IWasmModule[] Modules { get; }
        public PluginRegistry Plugins { get; } = new(
            new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new DiscoveryMatcherIndex([]),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        public WorkflowBlockRegistry Blocks { get; } = new([], []);
        public TriggerPluginRegistry Triggers { get; } = new([], []);
        public WasmRegistrar Registrar { get; }

        public Rig(WasmPluginKind kind, int modules = 2, string portType = "string")
        {
            Modules = Enumerable.Range(0, modules).Select(_ => Substitute.For<IWasmModule>()).ToArray();
            Runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(Modules[0], Modules.Skip(1).ToArray());
            var ports = portType == "string"
                ? Array.Empty<BlockPortDefinition>()
                : [new BlockPortDefinition("value", "Value", PortValueType.OfDeclaration(portType), IsRequired: true)];
            Runtime.DescribeAsync(Arg.Any<IWasmModule>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(
                new WasmPluginDescriptor("1.0.0",
                    kind == WasmPluginKind.Block
                        ? [new WasmBlockDescriptor("hello", "Hello", null, null, ports, [], IsIdempotent: true)]
                        : [],
                    kind)));
            Registrar = new WasmRegistrar(
                Runtime, Plugins, Blocks, Triggers, Substitute.For<IServiceScopeFactory>(),
                NullLoggerFactory.Instance, Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
                NullLogger<WasmRegistrar>.Instance, new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), TestTypeRegistry.Create(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
        }

        public int EvictCalls => Runtime.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IWasmRuntime.Evict));
    }

    [Fact]
    public async Task A_refused_commit_leaves_the_registries_untouched_and_evicts_the_prepared_module()
    {
        var rig = new Rig(WasmPluginKind.NotificationSink, modules: 1);

        var outcome = await rig.Registrar.RegisterOrReplaceAsync(Manifest("wasm-notify"), "1.0.0", _ => false, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.Result.Should().BeOfType<CallResult.Cancelled>();
        rig.Plugins.Find("wasm-notify").Should().BeNull();
        rig.Plugins.IsInstanceless("wasm-notify").Should().BeFalse();
        rig.Runtime.Received(1).Evict(rig.Modules[0]);
    }

    [Fact]
    public async Task A_refused_block_commit_registers_no_block_and_keeps_the_incumbent_module()
    {
        var rig = new Rig(WasmPluginKind.Block);
        await rig.Registrar.RegisterOrReplaceAsync(Manifest("wasm-hello"), "1.0.0", CancellationToken.None);
        var incumbent = rig.Blocks.Find("hello");

        var outcome = await rig.Registrar.RegisterOrReplaceAsync(Manifest("wasm-hello"), "1.1.0", _ => false, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        rig.Blocks.Find("hello").Should().BeSameAs(incumbent);
        rig.Plugins.IsInstanceless("wasm-hello", "1.0.0").Should().BeTrue();
        rig.Runtime.Received(1).Evict(rig.Modules[1]);
        rig.Runtime.DidNotReceive().Evict(rig.Modules[0]);
    }

    [Fact]
    public async Task A_replaced_block_module_is_evicted_only_after_the_commit_returns()
    {
        var rig = new Rig(WasmPluginKind.Block);
        await rig.Registrar.RegisterOrReplaceAsync(Manifest("wasm-hello"), "1.0.0", CancellationToken.None);
        var evictsDuringCommit = -1;
        var evictsBefore = rig.EvictCalls;

        await rig.Registrar.RegisterOrReplaceAsync(Manifest("wasm-hello"), "1.1.0", write =>
        {
            write();
            evictsDuringCommit = rig.EvictCalls - evictsBefore;
            return true;
        }, CancellationToken.None);

        evictsDuringCommit.Should().Be(0);
        rig.Runtime.Received(1).Evict(rig.Modules[0]);
        rig.Runtime.DidNotReceive().Evict(rig.Modules[1]);
    }

    [Fact]
    public async Task A_block_module_forgotten_between_the_prepare_and_the_commit_is_given_back_once()
    {
        var rig = new Rig(WasmPluginKind.Block);
        await rig.Registrar.RegisterOrReplaceAsync(Manifest("wasm-hello"), "1.0.0", CancellationToken.None);

        await rig.Registrar.RegisterOrReplaceAsync(Manifest("wasm-hello"), "1.1.0", write =>
        {
            rig.Registrar.ForgetRegisteredBlockIds("wasm-hello");
            write();
            return true;
        }, CancellationToken.None);

        rig.Runtime.Received(1).Evict(rig.Modules[0]);
        rig.Runtime.DidNotReceive().Evict(rig.Modules[1]);
    }

    [Fact]
    public async Task A_block_shape_refusal_comes_back_from_the_prepare_and_never_reaches_the_commit()
    {
        var rig = new Rig(WasmPluginKind.Block, modules: 1, portType: "$T");
        var committed = false;

        var outcome = await rig.Registrar.RegisterOrReplaceAsync(Manifest("wasm-generic"), "1.0.0", write =>
        {
            committed = true;
            write();
            return true;
        }, CancellationToken.None);

        committed.Should().BeFalse();
        outcome.Registered.Should().BeFalse();
        outcome.DeclineReason.Should().StartWith("block_declaration_refused");
        rig.Blocks.Find("hello").Should().BeNull();
        rig.Runtime.Received(1).Evict(rig.Modules[0]);
    }

    [Fact]
    public async Task The_commit_delegate_registers_nothing_before_it_runs_the_write()
    {
        var rig = new Rig(WasmPluginKind.NotificationSink, modules: 1);
        bool? visibleBeforeWrite = null;

        var outcome = await rig.Registrar.RegisterOrReplaceAsync(Manifest("wasm-notify"), "1.0.0", write =>
        {
            visibleBeforeWrite = rig.Plugins.Find("wasm-notify") is not null;
            write();
            return true;
        }, CancellationToken.None);

        visibleBeforeWrite.Should().BeFalse();
        outcome.Registered.Should().BeTrue();
        rig.Plugins.Find("wasm-notify").Should().NotBeNull();
    }

    [Fact]
    public async Task Evicting_a_type_waits_for_a_commit_that_is_writing()
    {
        var rig = new Rig(WasmPluginKind.NotificationSink, modules: 1);
        var inWrite = new ManualResetEventSlim();
        var releaseWrite = new ManualResetEventSlim();
        var overlapped = false;
        var writing = 0;
        rig.Plugins.Changed += _ =>
        {
            if (Interlocked.Increment(ref writing) > 1)
            {
                overlapped = true;
                return;
            }

            inWrite.Set();
            releaseWrite.Wait(Bound);
        };
        var register = Task.Run(() => rig.Registrar.RegisterOrReplaceAsync(Manifest("wasm-notify"), "1.0.0", CancellationToken.None));
        inWrite.Wait(Bound).Should().BeTrue();

        var evictor = new Thread(() => rig.Registrar.EvictType("wasm-notify")) { IsBackground = true };
        evictor.Start();
        SpinWait.SpinUntil(() => overlapped || !evictor.IsAlive || evictor.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Bound);

        overlapped.Should().BeFalse("the eviction must wait for the write under way");
        evictor.IsAlive.Should().BeTrue();
        releaseWrite.Set();
        (await register.WaitAsync(Bound)).Registered.Should().BeTrue();
        evictor.Join(Bound).Should().BeTrue();
        rig.Plugins.Find("wasm-notify").Should().BeNull();
    }

    [Fact]
    public async Task Evicting_a_type_removes_its_registrations_and_gives_back_its_block_module()
    {
        var rig = new Rig(WasmPluginKind.Block);
        await rig.Registrar.RegisterOrReplaceAsync(Manifest("wasm-hello"), "1.0.0", CancellationToken.None);

        rig.Registrar.EvictType("wasm-hello").Should().BeTrue();

        rig.Blocks.Find("hello").Should().BeNull();
        rig.Plugins.IsInstanceless("wasm-hello").Should().BeFalse();
        rig.Runtime.Received(1).Evict(rig.Modules[0]);
    }
}
