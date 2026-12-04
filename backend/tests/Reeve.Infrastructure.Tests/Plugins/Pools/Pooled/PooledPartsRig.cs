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
using Reeve.Tests.Shared;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class FakePooledTypes : IPooledPluginTypes
{
    private readonly HashSet<string> listed;
    private readonly SemaphoreSlim called = new(0);
    private readonly Lock gate = new();
    private readonly List<(string TypeId, string AssemblyPath)> partsCalls = [];

    public FakePooledTypes(params string[] listed) => this.listed = new HashSet<string>(listed, StringComparer.OrdinalIgnoreCase);

    public Func<string, string, CancellationToken, Task<PluginPartsDescriptor>> Parts { get; set; } =
        (_, _, _) => Task.FromResult(new PluginPartsDescriptor([], [], []));

    public IReadOnlyList<(string TypeId, string AssemblyPath)> PartsCalls
    {
        get
        {
            lock (gate)
            {
                return partsCalls.ToList();
            }
        }
    }

    public Task WaitForCallAsync(TimeSpan guard) => called.WaitAsync(guard);

    public bool RunsInPool(string pluginTypeId) => listed.Contains(pluginTypeId);

    public Task<IPluginFactory> ResolveAsync(string pluginTypeId, string assemblyPath, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<PluginPartsDescriptor> ResolvePartsAsync(string pluginTypeId, string assemblyPath, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            partsCalls.Add((pluginTypeId, assemblyPath));
        }

        called.Release();
        return Parts(pluginTypeId, assemblyPath, cancellationToken);
    }
}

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

    public PooledPartsRig(params string[] listed)
    {
        Types = new FakePooledTypes(listed);
        Blocks = new WorkflowBlockRegistry([], [], BlockLog);
    }

    public static string FixturePath { get; } = PoolFixtureAssemblies.PathOf("PluginForPool");

    public static string BlocksOnlyPath { get; } = PoolFixtureAssemblies.PathOf("PluginWithBlocksOnly");

    public FakePooledTypes Types { get; }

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

    public PooledPartsOwner Owner(string pluginTypeId = FixtureTypeId, string? path = null, string? version = Version)
    {
        var owner = new PooledPartsOwner(pluginTypeId, path ?? FixturePath, version, PluginManifestPermissions.Empty);
        Paths.Select(pluginTypeId, new PluginAssemblyPathSelection.Resolved(owner.AssemblyPath, version, false));
        return owner;
    }

    public PooledPartsRegistrar Registrar(
        IReadOnlyList<PooledPartsOwner>? bootOwners = null, IPooledPluginTypes? types = null, bool safeMode = false) =>
        new(
            types ?? Types, Paths, TestTypeRegistry.Create(), Blocks, TriggerTypes, Reloader, Ledger, Records, Replicas,
            new SafeModeState(safeMode, safeMode ? "test" : null), Time, Gate, InertTriggerServices.Create(), AlertSubscribers, Log, bootOwners ?? []);

    public PluginLoader Loader(params string[] pooledTypes) =>
        new(
            NullLogger<PluginLoader>.Instance,
            EmptyInstallRecords.Scopes(),
            Options.Create(new PluginsOptions()),
            Options.Create(new PluginOAuthOptions()), TestTypeRegistry.Create(),
            hostRuntime: Reeve.Application.Versioning.HostRuntimeVersion.Current,
            trustedKeysSource: new DatabaseTrustedKeysSource(Substitute.For<IServiceScopeFactory>()),
            pooledTypes: pooledTypes.Length == 0 ? null : new FakePooledTypes(pooledTypes));

    public PooledTypeRelease Release(IPooledPluginTypes types, IPooledScopes scopes, PooledPartsRegistrar registrar, ILogger<PooledTypeRelease> log) =>
        new(types, scopes, registrar, TriggerTypes, Reloader, log);

    public NativeRegistrar NativeRegistrar(PluginLoader loader, PooledPartsRegistrar? parts) =>
        new(loader, Plugins, NullLogger<NativeRegistrar>.Instance, new FakeTargetableTypes(), Records, Ledger, Blocks, AlertSubscribers,
            pooledParts: parts);

    public string StageInstall(string fixtureName, string entryDll, string pluginTypeId, string version = Version)
    {
        var declared = fixtureName == "PluginForPool"
            ? ",\n  \"permissions\": [\"devices.read\", \"http.outbound\"],\n  \"deviceTypes\": [\"Switch\"],\n  \"hosts\": [\"example.org\"]"
            : string.Empty;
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

        File.WriteAllText(Path.Combine(directory, InstalledPluginManifest.FileName), $$"""
            {
              "pluginTypeId": "{{pluginTypeId}}",
              "version": "{{version}}",
              "displayName": "{{pluginTypeId}}",
              "loader": "native",
              "dllAssetName": "{{entryDll}}"{{declared}}
            }
            """);
        return directory;
    }

    public string StageInstallRoot(string fixtureName, string entryDll, string pluginTypeId, string version = Version)
    {
        var root = Path.Combine(Path.GetTempPath(), "pooled-root-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        directories.Add(root);
        var installed = StageInstall(fixtureName, entryDll, pluginTypeId, version);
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
