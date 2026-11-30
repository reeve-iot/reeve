using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Mqtt;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Lifecycle;

public sealed class GrantPassRequestTests
{
    private readonly PendingRunningGrants instances = new();
    private readonly IPluginGrantStore store = Substitute.For<IPluginGrantStore>();
    private readonly FakeClusterBus bus = new();
    private readonly RecordingLogger logger = new();

    private PluginGrantReconciler Create()
    {
        var registry = new PluginRegistry(new Dictionary<string, Reeve.PluginAbstractions.IPluginFactory>(), new DiscoveryMatcherIndex([]), TimeProvider.System,
            new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
        var identity = Substitute.For<IReplicaIdentity>(); identity.ReplicaId.Returns("replica-A");
        var membership = new Reeve.Infrastructure.Cluster.ReplicaProcessIdentity(Substitute.For<Reeve.Infrastructure.Plugins.Mqtt.IReplicaIdentity>());
        var records = new PluginRuntimeRecords(registry, new NativeBootLedger(), new SafeModeState(false, null),
            identity, membership, Substitute.For<ISystemClock>(), Substitute.For<Microsoft.Extensions.Hosting.IHostApplicationLifetime>());
        records.MarkBootFinished();
        return new PluginGrantReconciler(instances, NoTriggers.Instance, NoSubscribers.Instance, logger);
    }

    private RunningPluginGrant Stale(Guid id)
    {
        var requested = new PluginManifestPermissions(["devices.read"], [], [], []);
        return new(id, new PluginGrantSnapshot("type", Guid.NewGuid(), requested,
            PluginEffectiveGrant.AtRequested(requested)));
    }

    [Fact]
    public async Task A_grant_pass_returns_while_the_reload_it_requested_is_running()
    {
        var item = Stale(Guid.NewGuid()); instances.Running.Add(item);
        var pass = await Create().ReconcileAsync(store, default).WaitAsync(TimeSpan.FromSeconds(30));
        pass.Should().Be(1);
        instances.Completions.Should().ContainSingle(completion => !completion.IsCompleted);
    }

    [Fact]
    public async Task A_second_grant_pass_runs_while_the_first_reload_is_running()
    {
        instances.Running.Add(Stale(Guid.NewGuid()));
        var reconciler = Create();
        (await reconciler.ReconcileAsync(store, default).WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(1);
        (await reconciler.ReconcileAsync(store, default).WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(1);
        instances.Completions.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_failed_reload_is_warned_about_when_it_ends()
    {
        instances.Running.Add(Stale(Guid.NewGuid()));
        await Create().ReconcileAsync(store, default).WaitAsync(TimeSpan.FromSeconds(30));
        instances.Exits[0].TrySetResult(new(new CallResult.Failed("load failed", null),
            PluginInstanceManager.AnswerThrow.None, null));
        await logger.Warning.WaitAsync(TimeSpan.FromSeconds(30));
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("Could not reload plugin instance", StringComparison.Ordinal));
    }

    private sealed class PendingRunningGrants : IRunningPluginGrants
    {
        internal readonly List<RunningPluginGrant> Running = [];
        internal readonly List<Task<PluginInstanceManager.LaneAnswer>> Completions = [];
        internal readonly List<TaskCompletionSource<PluginInstanceManager.LaneAnswer>> Exits = [];
        public IReadOnlyList<RunningPluginGrant> RunningGrants() => Running.ToArray();
        public bool TryRequestReloadForGrant(Guid instanceId, PluginEffectiveGrant current,
            out Task<PluginInstanceManager.LaneAnswer> completion)
        {
            var exit = new TaskCompletionSource<PluginInstanceManager.LaneAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            Exits.Add(exit); completion = exit.Task; Completions.Add(completion); return true;
        }
    }

    private sealed class NoTriggers : IArmedTriggerGrants
    {
        internal static readonly NoTriggers Instance = new();
        public IReadOnlyList<ArmedTriggerGrant> ArmedGrants() => [];
        public void RequestRearm(ArmedTriggerGrant seen) { }
    }

    private sealed class NoSubscribers : IAlertSubscriberGrants
    {
        internal static readonly NoSubscribers Instance = new();
        public IReadOnlyList<AlertSubscriberGrant> SubscriberGrants() => [];
        public Task<AlertSubscriberRebuild> RebuildForGrantAsync(AlertSubscriberGrant seen, CancellationToken cancellationToken)
            => Task.FromResult(AlertSubscriberRebuild.AlreadyMoved);
    }

    private sealed class RecordingLogger : ILogger<PluginGrantReconciler>
    {
        private readonly object gate = new();
        private readonly List<(LogLevel Level, Exception? Exception, string Message)> entries = [];
        private readonly TaskCompletionSource warning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Warning => warning.Task;
        internal IReadOnlyList<(LogLevel Level, Exception? Exception, string Message)> Entries { get { lock (gate) return entries.ToArray(); } }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (gate) entries.Add((logLevel, exception, message));
            if (logLevel == LogLevel.Warning && message.Contains("Could not reload plugin instance", StringComparison.Ordinal))
                warning.TrySetResult();
        }
    }
}
