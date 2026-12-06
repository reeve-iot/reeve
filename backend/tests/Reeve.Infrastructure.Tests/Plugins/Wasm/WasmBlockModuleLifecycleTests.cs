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
using Reeve.Tests.Shared.Fakes;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Wasm;

public sealed class WasmBlockModuleLifecycleTests : IDisposable
{
    private static readonly string FixtureDir = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "wasm"));

    private static readonly string BlockWasm = Path.Combine(FixtureDir, "workflow-block-hello.wasm");

    private readonly string _dir = Directory.CreateTempSubdirectory("reeve-block-lifecycle-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static void RequireReal(string path)
    {
        var real = false;
        try
        {
            using var fs = File.OpenRead(path);
            var header = new byte[4];
            real = fs.Read(header, 0, 4) == 4 && header[0] == 0x00 && header[1] == 0x61 && header[2] == 0x73 && header[3] == 0x6D;
        }
        catch (IOException)
        {
        }

        Assert.True(real, $"{Path.GetFileName(path)} is missing or not a WebAssembly module.");
    }

    private static WasmRegistrar Registrar(IWasmRuntime runtime, WorkflowBlockRegistry blocks, ITargetableTypes? targetable = null) =>
        new(
            runtime,
            new PluginRegistry(
                new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
                new DiscoveryMatcherIndex(new List<DiscoveryMatcher>()), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>()),
            blocks,
            new TriggerPluginRegistry(Array.Empty<ITriggerPluginFactory>(), Array.Empty<ITriggerPluginRegistration>()),
            Substitute.For<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Microsoft.Extensions.Options.Options.Create(new PluginsOptions()),
            NullLogger<WasmRegistrar>.Instance,
            targetable ?? new FakeTargetableTypes(), TestTypeRegistry.Create(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

    private static WorkflowBlockRegistry EmptyBlocks() =>
        new(Array.Empty<IWorkflowBlockFactory>(), Array.Empty<IWorkflowBlockRegistration>());

    private static WorkflowBlockContext Context() => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = Substitute.For<IServiceProvider>(),
    };

    private InstalledPluginManifest InstallRealBlock(int generation)
    {
        File.Copy(Path.Combine(FixtureDir, "reeve-plugin.json"), Path.Combine(_dir, "reeve-plugin.json"), overwrite: true);
        var wasm = Path.Combine(_dir, "workflow-block-hello.wasm");
        File.Copy(BlockWasm, wasm, overwrite: true);
        File.SetLastWriteTimeUtc(wasm, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(generation));
        return InstalledPluginManifest.TryRead(_dir)!;
    }

    private static InstalledPluginManifest FakeInstall(string pluginTypeId)
    {
        var dir = Path.Combine(Path.GetTempPath(), "block_lifecycle_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "reeve-plugin.json"), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "Wasm",
              "loader": "wasm",
              "moduleAssetName": "plugin.wasm",
              "abiVersion": "1.0.0",
              "permissions": [],
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), [0x00, 0x61, 0x73, 0x6D]);
        return InstalledPluginManifest.TryRead(dir)!;
    }

    private static WasmPluginDescriptor BlockDescriptor() =>
        new("0.6.0", [new WasmBlockDescriptor("hello", "Hello", null, null, [], [], IsIdempotent: true)], WasmPluginKind.Block);

    [Fact]
    public async Task A_block_resolved_before_an_update_still_runs_after_it()
    {
        RequireReal(BlockWasm);
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var blocks = EmptyBlocks();
        var registrar = Registrar(runtime, blocks);

        (await registrar.RegisterOrReplaceAsync(InstallRealBlock(1), null, CancellationToken.None)).Registered.Should().BeTrue();
        var resolvedBeforeUpdate = blocks.Find("hello")!.Create();

        (await registrar.RegisterOrReplaceAsync(InstallRealBlock(2), null, CancellationToken.None)).Registered.Should().BeTrue();

        var outputs = await resolvedBeforeUpdate.ExecuteAsync(
            new Dictionary<string, object?> { ["name"] = "World" }, Context(), CancellationToken.None);
        outputs.Should().ContainKey("greeting");
    }

    [Fact]
    public async Task An_unchanged_reregistration_keeps_a_resolved_block_working()
    {
        RequireReal(BlockWasm);
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var blocks = EmptyBlocks();
        var registrar = Registrar(runtime, blocks);

        await registrar.RegisterOrReplaceAsync(InstallRealBlock(1), null, CancellationToken.None);
        var resolved = blocks.Find("hello")!.Create();
        await registrar.RegisterOrReplaceAsync(InstallRealBlock(1), null, CancellationToken.None);

        var outputs = await resolved.ExecuteAsync(
            new Dictionary<string, object?> { ["name"] = "World" }, Context(), CancellationToken.None);
        outputs.Should().ContainKey("greeting");
    }

    [Fact]
    public async Task Updates_leave_one_cached_module_and_uninstall_leaves_none()
    {
        RequireReal(BlockWasm);
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var blocks = EmptyBlocks();
        var registrar = Registrar(runtime, blocks);

        for (var generation = 1; generation <= 4; generation++)
        {
            (await registrar.RegisterOrReplaceAsync(InstallRealBlock(generation), null, CancellationToken.None))
                .Registered.Should().BeTrue();
            runtime.CachedModuleCount.Should().Be(1);
        }

        (await blocks.Find("hello")!.Create().ExecuteAsync(
            new Dictionary<string, object?> { ["name"] = "World" }, Context(), CancellationToken.None))
            .Should().ContainKey("greeting");

        registrar.ForgetRegisteredBlockIds("reeve.example.workflow-block-hello");
        runtime.CachedModuleCount.Should().Be(0);
    }

    [Fact]
    public async Task Two_concurrent_registrations_of_one_unchanged_non_block_file_both_register()
    {
        var runtime = new SharedHandleRuntime(WasmPluginKind.NotificationSink);
        var secondParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondMayEnter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.BeforeDescribeEnters = n =>
        {
            if (n != 1)
                return Task.CompletedTask;
            secondParked.TrySetResult();
            return secondMayEnter.Task;
        };
        var registrar = Registrar(runtime, EmptyBlocks());
        var manifest = FakeInstall("wasm-notify");

        var second = registrar.RegisterOrReplaceAsync(manifest, null, CancellationToken.None);
        await secondParked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var first = await registrar.RegisterOrReplaceAsync(manifest, null, CancellationToken.None);
        secondMayEnter.SetResult();
        var secondOutcome = await second.WaitAsync(TimeSpan.FromSeconds(10));

        runtime.BothLoadsSharedOneHandle.Should().BeTrue("precondition: both gates got the same cached handle");
        first.Registered.Should().BeTrue();
        secondOutcome.Registered.Should().BeTrue(
            $"the file is good and a sibling finishing first must not fail it (declined: {secondOutcome.DeclineReason})");
    }

    [Fact]
    public async Task A_registration_cancelled_after_its_gate_releases_the_module_it_loaded()
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(Arg.Any<IWasmModule>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(BlockDescriptor()));
        using var cts = new CancellationTokenSource();
        var registrar = Registrar(runtime, EmptyBlocks(), FakeTargetableTypes.Cancelling(cts));

        var act = () => registrar.RegisterOrReplaceAsync(FakeInstall("wasm-hello"), null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        runtime.Received(1).Evict(module);
    }

    [Fact]
    public async Task A_cancelled_regate_of_the_live_blocks_unchanged_file_keeps_its_module()
    {
        RequireReal(BlockWasm);
        using var runtime = new ExtismWasmRuntime(NullLoggerFactory.Instance, new TestMeterFactory(), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
        var blocks = EmptyBlocks();
        var registrar = Registrar(runtime, blocks);
        await registrar.RegisterOrReplaceAsync(InstallRealBlock(1), null, CancellationToken.None);
        var resolved = blocks.Find("hello")!.Create();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var act = () => registrar.RegisterOrReplaceAsync(InstallRealBlock(1), null, cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        runtime.CachedModuleCount.Should().Be(1);
        (await resolved.ExecuteAsync(
            new Dictionary<string, object?> { ["name"] = "World" }, Context(), CancellationToken.None))
            .Should().ContainKey("greeting");
    }

    private sealed class SharedHandleRuntime(WasmPluginKind kind) : IWasmRuntime
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, Module> _cache = new(StringComparer.Ordinal);
        private readonly List<IWasmModule> _loads = new();
        private int _describes;

        public Func<int, Task> BeforeDescribeEnters { get; set; } = _ => Task.CompletedTask;

        public bool BothLoadsSharedOneHandle
        {
            get
            {
                lock (_lock)
                    return _loads.Count >= 2 && ReferenceEquals(_loads[0], _loads[1]);
            }
        }

        public IWasmModule LoadModule(string wasmFilePath, WasmModuleOptions options)
        {
            lock (_lock)
            {
                if (!_cache.TryGetValue(wasmFilePath, out var module) || module.Retired)
                    _cache[wasmFilePath] = module = new Module(wasmFilePath);
                module.Owners++;
                _loads.Add(module);
                return module;
            }
        }

        public void Evict(IWasmModule module)
        {
            var handle = (Module)module;
            lock (_lock)
            {
                if (handle.Retired || --handle.Owners > 0)
                    return;
                handle.Retired = true;
                if (_cache.TryGetValue(handle.SourcePath, out var cached) && ReferenceEquals(cached, handle))
                    _cache.Remove(handle.SourcePath);
            }
        }

        public Task<string> CallAsync(IWasmModule module, string exportName, string inputJson, CancellationToken ct) =>
            ((Module)module).Retired
                ? Task.FromException<string>(new ObjectDisposedException(nameof(IWasmModule), "The WASM module was evicted."))
                : Task.FromResult("{}");

        public async Task<WasmPluginDescriptor> DescribeAsync(IWasmModule module, CancellationToken ct)
        {
            await BeforeDescribeEnters(Interlocked.Increment(ref _describes));
            if (((Module)module).Retired)
                throw new ObjectDisposedException(nameof(IWasmModule), "The WASM module was evicted.");
            return new WasmPluginDescriptor("1.0.0", [], kind);
        }

        private sealed class Module(string path) : IWasmModule
        {
            public string SourcePath { get; } = path;

            public int Owners;

            public volatile bool Retired;

            public static void Dispose()
            {
            }
        }
    }
}
