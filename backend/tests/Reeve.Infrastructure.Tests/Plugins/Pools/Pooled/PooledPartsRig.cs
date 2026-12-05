using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;
using Reeve.Tests.Shared;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class FakeAssemblyPaths : IPluginAssemblyPaths
{
    private readonly Dictionary<string, PluginAssemblyPathSelection> selections = new(StringComparer.OrdinalIgnoreCase);

    public void Select(string pluginTypeId, PluginAssemblyPathSelection selection) => selections[pluginTypeId] = selection;

    public PluginAssemblyPathSelection Resolve(string pluginTypeId) =>
        selections.TryGetValue(pluginTypeId, out var selection) ? selection : new PluginAssemblyPathSelection.Missing(false);

    public (string? Pin, bool ReadFailed) ReadPinnedInstalledVersion(string pluginTypeId) => (null, false);
}

internal sealed class RecordingLog<T> : ILogger<T>
{
    private readonly Lock gate = new();
    private readonly List<(LogLevel Level, string Text)> lines = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<LogLevel, TaskCompletionSource> signals = new();

    public Task WhenLoggedAsync(LogLevel level) => SignalFor(level).Task;

    private TaskCompletionSource SignalFor(LogLevel level) =>
        signals.GetOrAdd(level, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    public IReadOnlyList<string> At(LogLevel level)
    {
        lock (gate)
        {
            return [.. lines.Where(line => line.Level == level).Select(line => line.Text)];
        }
    }

    public IReadOnlyList<string> Everything()
    {
        lock (gate)
        {
            return [.. lines.Select(line => line.Text)];
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (gate)
        {
            lines.Add((logLevel, formatter(state, exception)));
        }

        SignalFor(logLevel).TrySetResult();
    }
}

internal sealed class PooledPartsRig : IDisposable
{
    public const string FixtureTypeId = "pool-fixture";
    public const string Version = "2.0.0";

    private static readonly Lazy<PluginPartsDescriptor> FixtureParts = new(() =>
        new PluginTypeDescriber().Describe(new DescribeTypeRequest(PoolFixtureAssemblies.PathOf("PluginForPool"), FixtureTypeId)).Parts);

    private readonly List<string> directories = [];

    public PooledPartsRig()
    {
        Blocks = new WorkflowBlockRegistry([], [], BlockLog);
    }

    public static PluginDeclaration NoParts { get; } = new(PluginDeclarationSchema.Current, null, new PluginPartsDescriptor([], [], []));

    public static string FixturePath { get; } = PoolFixtureAssemblies.PathOf("PluginForPool");

    public static string BlocksOnlyPath { get; } = PoolFixtureAssemblies.PathOf("PluginWithBlocksOnly");

    public FakeAssemblyPaths Paths { get; } = new();

    public ControllableReplicas Replicas { get; } = new();

    public FakeTimeProvider Time { get; } = new();

    public PluginTypeActivationGate Gate { get; } = new();

    public RecordingLog<WorkflowBlockRegistry> BlockLogCapture { get; } = new();

    public RecordingLog<PooledPartsRegistrar> Log { get; } = new();

    public WorkflowBlockRegistry Blocks { get; }

    public TriggerPluginRegistry TriggerTypes { get; } = new([], []);

    public AutomationTriggerReloader Reloader { get; } = new();

    public NativeBootLedger Ledger { get; } = new();

    public PluginRuntimeRecords Records { get; } = TestPluginRuntimeRecords.Create();

    public FakeAlertSubscriberSlots AlertSubscribers { get; } = new();

    public PluginRegistry Plugins { get; } = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]),
        timeProvider: TimeProvider.System,
        bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());

    private ILogger BlockLog => BlockLogCapture;

    public static BlockTypeDescriptor FixtureBlock(string blockTypeId) =>
        FixtureParts.Value.Blocks.Single(block => block.BlockTypeId == blockTypeId);

    public static PluginPartsDescriptor Parts(params BlockTypeDescriptor[] blocks) => new(blocks, [], []);

    public PooledPartsOwner Owner(
        string pluginTypeId = FixtureTypeId, string? path = null, string? version = Version, PluginPartsDescriptor? parts = null)
    {
        var owner = new PooledPartsOwner(
            pluginTypeId, path ?? FixturePath, version, PluginManifestPermissions.Empty,
            new PluginDeclaration(PluginDeclarationSchema.Current, null, parts ?? new PluginPartsDescriptor([], [], [])));
        Paths.Select(pluginTypeId, new PluginAssemblyPathSelection.Resolved(owner.AssemblyPath, version, false));
        return owner;
    }

    public static PooledPartsRegistrar RegistrarOver(
        IPluginAssemblyPaths paths, WorkflowBlockRegistry blocks, NativeBootLedger ledger, PluginRuntimeRecords records, Reeve.Infrastructure.Plugins.Repairs.IAlertSubscriberSlots slots) =>
        new(
            paths, TestTypeRegistry.Create(), blocks, new TriggerPluginRegistry([], []), new AutomationTriggerReloader(), ledger, records,
            new SafeModeState(false, null), InertTriggerServices.Create(), slots, new PluginTypeActivationGate(), NullLogger<PooledPartsRegistrar>.Instance, []);

    public PooledPartsRegistrar Registrar(IReadOnlyList<PooledPartsOwner>? bootOwners = null, bool safeMode = false) =>
        new(
            Paths, TestTypeRegistry.Create(), Blocks, TriggerTypes, Reloader, Ledger, Records,
            new SafeModeState(safeMode, safeMode ? "test" : null), InertTriggerServices.Create(), AlertSubscribers, Gate, Log, bootOwners ?? []);

    public PluginLoader Loader() =>
        new(
            NullLogger<PluginLoader>.Instance,
            EmptyInstallRecords.Scopes(),
            Options.Create(new PluginsOptions()),
            Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<IServiceScopeFactory>()));

    public PooledTypeRelease Release(IPooledScopes scopes, PooledPartsRegistrar registrar, ILogger<PooledTypeRelease> log) =>
        new(scopes, InertTypeVerification.Instance, registrar, TriggerTypes, Reloader, log);

    public NativeRegistrar NativeRegistrar(PooledPartsRegistrar parts, IPooledTypeVerification? verification = null) =>
        new(
            NativeCatalogues.Over(new PluginsOptions()),
            PooledFactories.FactoriesOver(Replicas, new PoolCalls(() => Replicas), new PooledBindings(), Time),
            Plugins, NullLogger<NativeRegistrar>.Instance, new FakeTargetableTypes(), Records, Ledger, Blocks, AlertSubscribers,
            parts, verification ?? InertTypeVerification.Instance);

    public string StageInstall(
        string fixtureName, string entryDll, string pluginTypeId, string version = Version,
        Func<PluginTypeDescriptor, PluginTypeDescriptor>? adjust = null)
    {
#if DEBUG
        const string config = "Debug";
#else
        const string config = "Release";
#endif
        var built = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "Fixtures", fixtureName, "bin", config, TestBuildOutput.FixtureTargetFramework));
        Assert.True(Directory.Exists(built), $"the fixture must be built at {built}");

        var directory = Path.Combine(Path.GetTempPath(), "pooled-parts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        directories.Add(directory);
        foreach (var file in Directory.GetFiles(built))
        {
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)), overwrite: true);
        }

        var manifest = DeclaredManifests.Of(Path.Combine(directory, entryDll), pluginTypeId, version, adjust);
        if (fixtureName == "PluginForPool")
        {
            manifest["permissions"] = new System.Text.Json.Nodes.JsonArray("devices.read", "http.outbound");
            manifest["deviceTypes"] = new System.Text.Json.Nodes.JsonArray("Switch");
            manifest["hosts"] = new System.Text.Json.Nodes.JsonArray("example.org");
        }

        File.WriteAllText(Path.Combine(directory, InstalledPluginManifest.FileName), manifest.ToJsonString());
        return directory;
    }

    public string StageInstallRoot(string fixtureName, string entryDll, string pluginTypeId, string version = Version, Func<PluginTypeDescriptor, PluginTypeDescriptor>? adjust = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "pooled-root-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        directories.Add(root);
        var installed = StageInstall(fixtureName, entryDll, pluginTypeId, version, adjust);
        Directory.Move(installed, Path.Combine(root, pluginTypeId + "-" + version));
        return root;
    }

    public void Dispose()
    {
        Replicas.Dispose();
        foreach (var directory in directories)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
