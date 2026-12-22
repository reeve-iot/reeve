using Reeve.PluginPackaging.Loading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Builds;
using Reeve.Infrastructure.Plugins.Pools;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginPackaging.Declarations;
using Reeve.Tests.Shared;
using Reeve.Tests.Shared.Fakes;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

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

internal sealed class PooledPartsRig
{
    public const string FixtureTypeId = "pool-fixture";
    public const string Version = "2.0.0";

    private static readonly Lazy<PluginPartsDescriptor> FixtureParts = new(() =>
        new PluginTypeDescriber().Describe(PoolFixtureAssemblies.PathOf("PluginForPool"), FixtureTypeId).Parts);

    public PooledPartsRig()
    {
        Blocks = new WorkflowBlockRegistry([], [], true, BlockLog);
    }

    public static PluginDeclaration NoParts { get; } = new(PluginDeclarationSchema.Current, null, new PluginPartsDescriptor([], [], []));

    public static string FixturePath { get; } = PoolFixtureAssemblies.PathOf("PluginForPool");

    public static string BlocksOnlyPath { get; } = PoolFixtureAssemblies.PathOf("PluginWithBlocksOnly");

    public FixedPoolAssignments Assignments { get; } = FixedPoolAssignments.Placing(FixedPoolAssignments.FixtureTypeIds);

    public FakeTimeProvider Time { get; } = new();

    public PluginTypeApplyGate Gate { get; } = new();

    public RecordingLog<WorkflowBlockRegistry> BlockLogCapture { get; } = new();

    public RecordingLog<PooledPartsRegistrar> Log { get; } = new();

    public WorkflowBlockRegistry Blocks { get; }

    public PluginRuntimeRecords Records { get; } = TestPluginRuntimeRecords.Create();

    public FakeAlertSubscriberSlots AlertSubscribers { get; } = new();

    public PluginRegistry Plugins { get; } = new(
        new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase), new Reeve.Infrastructure.Discovery.Matchers.DiscoveryMatcherIndex([]));

    private ILogger BlockLog => BlockLogCapture;

    public static BlockTypeDescriptor FixtureBlock(string blockTypeId) =>
        FixtureParts.Value.Blocks.Single(block => block.BlockTypeId == blockTypeId);

    public static PluginPartsDescriptor Parts(params BlockTypeDescriptor[] blocks) => new(blocks, [], []);

    public PooledPartsOwner Owner(
        string pluginTypeId = FixtureTypeId, string? path = null, string? version = Version, PluginPartsDescriptor? parts = null)
    {
        return new PooledPartsOwner(
            pluginTypeId, new PluginBuildRef.InDirectory(path ?? FixturePath), version, PluginManifestPermissions.Empty,
            new PluginDeclaration(PluginDeclarationSchema.Current, null, parts ?? new PluginPartsDescriptor([], [], [])));
    }

    public PooledPartsRegistrar Registrar() =>
        new(
            new PooledPartsDescriber(TestTypeRegistry.Create(), NullLogger.Instance), Blocks, Records,
            Assignments, AlertSubscribers, Gate, Log);

    public PooledTypeRelease Release(IPoolTypeReleases releases, PooledPartsRegistrar registrar, ILogger<PooledTypeRelease> log) =>
        new(releases, InertTypeVerification.Instance, registrar, log);
}
