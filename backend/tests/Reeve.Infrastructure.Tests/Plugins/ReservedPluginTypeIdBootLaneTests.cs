using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ReservedPluginTypeIdBootLaneTests : IDisposable
{
    private const string ReservedId = "instances";
    private const string Reason = "reserved_plugin_type_id";

    private readonly List<string> tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in tempDirs)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task Native_registration_from_a_directory_refuses_a_reserved_plugin_type_id()
    {
        var dir = NewTempDir();
        WriteNativeManifest(dir, ReservedId);
        var registry = EmptyPluginRegistry();
        var logger = new RecordingLogger<NativeRegistrar>();

        var outcome = await new NativeRegistrar(Pools.Pooled.NativeCatalogues.Over(new PluginsOptions()), Pools.Pooled.NativeCatalogues.InertFactories(), registry, logger, new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(), bootLedger: new Reeve.Infrastructure.Plugins.Runtime.NativeBootLedger(), blockRegistry: new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], []), alertSubscribers: new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots()).RegisterFromDirectoryAsync(dir, null, CancellationToken.None);

        outcome.Registered.Should().BeFalse();
        outcome.DeclineReason.Should().Be(Reason);
        registry.IsLoaded(ReservedId).Should().BeFalse();
    }

    [Fact]
    public async Task Native_registration_names_the_refused_directory_and_the_reason()
    {
        var dir = NewTempDir();
        WriteNativeManifest(dir, ReservedId);
        var logger = new RecordingLogger<NativeRegistrar>();

        await new NativeRegistrar(Pools.Pooled.NativeCatalogues.Over(new PluginsOptions()), Pools.Pooled.NativeCatalogues.InertFactories(), EmptyPluginRegistry(), logger, new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create(), bootLedger: new Reeve.Infrastructure.Plugins.Runtime.NativeBootLedger(), blockRegistry: new Reeve.Infrastructure.Automations.WorkflowBlockRegistry([], []), alertSubscribers: new Reeve.Tests.Shared.Fakes.FakeAlertSubscriberSlots()).RegisterFromDirectoryAsync(dir, null, CancellationToken.None);

        logger.Errors.Should().Contain(e =>
            e.Contains(dir, StringComparison.Ordinal)
            && e.Contains(ReservedId, StringComparison.Ordinal)
            && e.Contains("api/plugins", StringComparison.Ordinal));
    }

    [Fact]
    public void Native_boot_scan_refuses_a_dropped_factory_declaring_a_reserved_plugin_type_id()
    {
        var dir = StageReservedFixtureAssembly();
        WriteNativeManifest(dir, "reserved-fixture", "Reeve.Plugins.ReservedTypeId.dll");
        var logger = new RecordingLogger<PluginLoader>();

        var (factories, _, _, _, _, _) = NewLoader(logger).Load(dir);

        factories.Keys.Should().NotContain(ReservedId);
        factories.Keys.Should().Contain("reserved-fixture.sibling",
            "only the reserved id is refused; a lane that dropped everything would pass the assertion above");
        logger.Errors.Should().Contain(e =>
            e.Contains(ReservedId, StringComparison.Ordinal)
            && e.Contains("api/plugins", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Wasm_gate_refuses_a_reserved_plugin_type_id()
    {
        var dir = NewTempDir();
        var installDir = WriteWasmInstall(dir, ReservedId);
        var manifest = InstalledPluginManifest.TryRead(installDir)!;

        var result = await WasmManifestGate.EvaluateAsync(
            manifest, Substitute.For<IWasmRuntime>(), requireSignature: false, NullLogger.Instance, default);

        result.Passed.Should().BeFalse();
        result.DeclineReason.Should().Be(Reason);
    }

    [Fact]
    public async Task Wasm_boot_registration_leaves_a_reserved_plugin_type_id_unregistered()
    {
        var root = NewTempDir();
        WriteWasmInstall(root, ReservedId);
        WriteWasmInstall(root, "acme.endpoint");
        var registry = EmptyPluginRegistry();

        await NewWasmActivator(root, registry).ActivateAsync(default);

        registry.IsLoaded(ReservedId).Should().BeFalse();
        registry.IsLoaded("acme.endpoint").Should().BeTrue(
            "the scan still registers everything else it finds under the same root");
    }

    private string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "reeve-reserved-id-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        tempDirs.Add(dir);
        return dir;
    }

    private static PluginLoader NewLoader(ILogger<PluginLoader>? logger = null) =>
        new(logger ?? NullLogger<PluginLoader>.Instance,
            EmptyInstallRecords.Scopes(),
            Options.Create(new PluginsOptions()),
            Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current, trustedKeysSource: new DatabaseTrustedKeysSource(EmptyInstallRecords.Scopes()));

    private static PluginRegistry EmptyPluginRegistry() =>
        new(new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase),
            new DiscoveryMatcherIndex([]),
            timeProvider: TimeProvider.System,
            bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private static void WriteNativeManifest(string directory, string pluginTypeId, string dllAssetName = "Reeve.Plugins.Dropped.dll") =>
        File.WriteAllText(Path.Combine(directory, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "{{pluginTypeId}}",
              "loader": "native",
              "dllAssetName": "{{dllAssetName}}"
            }
            """);

    private static string WriteWasmInstall(string root, string pluginTypeId)
    {
        var dir = Path.Combine(root, pluginTypeId.Replace('/', '_'), "1.0.0");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "1.0.0",
              "displayName": "{{pluginTypeId}}",
              "loader": "wasm",
              "moduleAssetName": "plugin.wasm",
              "abiVersion": "1.0.0",
              "permissions": [],
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000"
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "plugin.wasm"), [0x00, 0x61, 0x73, 0x6D]);
        return dir;
    }

    private static WasmBootRegistrationActivator NewWasmActivator(string root, PluginRegistry registry)
    {
        var runtime = Substitute.For<IWasmRuntime>();
        var module = Substitute.For<IWasmModule>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Any<WasmModuleOptions>()).Returns(module);
        runtime.DescribeAsync(module, Arg.Any<CancellationToken>()).Returns(Task.FromResult(
            new WasmPluginDescriptor("1.0.0", [], WasmPluginKind.HttpEndpoint, RequestedPermissions: [])));

        var blocks = new WorkflowBlockRegistry([], []);
        var triggers = new TriggerPluginRegistry([], []);
        var registrar = new WasmRegistrar(
            runtime, registry, blocks, triggers,
            Substitute.For<IServiceScopeFactory>(),
            NullLoggerFactory.Instance,
            Options.Create(new PluginsOptions { PluginsDirectory = root }),
            NullLogger<WasmRegistrar>.Instance,
            new Reeve.Tests.Shared.Fakes.FakeTargetableTypes(), TestTypeRegistry.Create(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());

        return new WasmBootRegistrationActivator(
            registrar, registry,
            Options.Create(new PluginsOptions { PluginsDirectory = root }),
            NullLogger<WasmBootRegistrationActivator>.Instance,
            Reeve.Infrastructure.Tests.Plugins.EmptyInstallRecords.Scopes(), runtimeRecords: Reeve.Tests.Shared.TestPluginRuntimeRecords.Create());
    }

    private string StageReservedFixtureAssembly()
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var fixturePath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", "PluginWithReservedTypeId", "bin", config, TestBuildOutput.FixtureTargetFramework));
        Directory.Exists(fixturePath).Should().BeTrue($"the fixture must be built at {fixturePath}");

        var dir = NewTempDir();
        foreach (var dll in Directory.GetFiles(fixturePath, "*.dll"))
            File.Copy(dll, Path.Combine(dir, Path.GetFileName(dll)), overwrite: true);

        File.Move(
            Path.Combine(dir, "PluginWithReservedTypeId.dll"),
            Path.Combine(dir, "Reeve.Plugins.ReservedTypeId.dll"),
            overwrite: true);
        return dir;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<(LogLevel Level, string Text)> entries = [];

        public IReadOnlyList<string> Errors
        {
            get { lock (entries) return entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Text).ToList(); }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (entries) entries.Add((logLevel, formatter(state, exception)));
        }
    }
}
