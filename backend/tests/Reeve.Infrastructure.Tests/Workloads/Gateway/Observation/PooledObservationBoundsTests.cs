using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Tests.Plugins.Pools.Leases;
using Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Session;
using Reeve.Tests.Shared;
using StackExchange.Redis;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class PooledObservationBoundsTests
{
    private const string WorkloadId = "wl-1";
    private const string LocalOpt = "local-opt";
    private const string CheckpointText = "{\"state\":1}";

    private static readonly Guid Observed = Guid.NewGuid();
    private static readonly Guid CheckpointSession = Guid.NewGuid();
    private static readonly StreamId ResumeId = new(10, 0);

    private static PoolSessionOptions NoHeartbeats => new() { HeartbeatInterval = TimeSpan.FromDays(1), LivenessTimeout = TimeSpan.FromDays(3) };

    private static string GatePath(ProbeFile probe) => Path.Combine(Path.GetDirectoryName(probe.Path)!, "adapter.gate");

    private static string RestoredLine => $"checkpoint-restored:{WorkloadId}";

    private static string RestoreLine => $"checkpoint-restore:{WorkloadId}:{CheckpointText.Length}";

    private static ObservationCursor CursorAfterTheCheckpoint() =>
        new(CheckpointSession, 1, ResumeId, ResumeId, 1, 1, DateTimeOffset.UnixEpoch, false, null, null, string.Empty, string.Empty, null, string.Empty, 262144, LocalOpt, 0);

    [Fact]
    public async Task A_restore_that_outlasts_the_reader_s_bound_is_an_overrun_and_the_gate_is_released_when_the_backend_stops_waiting()
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("checkpoint", "wait"), ("adapter-gate", GatePath(probe)), ("probe", probe.Path));
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        var options = new WorkloadObservationReplicationOptions();
        await using var harness = new Harness(rig, instance.Plugin, options, restorable: true);
        var armed = rig.Time.CreatedCount(options.HandoverDrainTimeout);

        var preparing = harness.Reader.PrepareAsync(CursorAfterTheCheckpoint(), DateTimeOffset.UnixEpoch, 1, 10, CancellationToken.None).AsTask();
        await probe.WaitForLineAsync(RestoreLine).GuardedAsync("the plugin to start the restore");
        await rig.Time.WaitForTimerAsync(options.HandoverDrainTimeout, armed + 1).GuardedAsync("the reader's bound to be armed");
        rig.Time.Advance(options.HandoverDrainTimeout);
        await preparing.GuardedAsync("the reader to give up its bound");

        harness.Reader.Position.Should().Be(StreamId.Zero, "an overrun restore adopts nothing");
        harness.Reader.CurrentSession.Should().Be(Guid.Empty);
        using var lease = await harness.Gate.EnterAsync(Observed, WorkloadId, CancellationToken.None).AsTask().GuardedAsync("the gate to be released when the backend stops waiting");

        probe.Lines().Should().NotContain(RestoredLine, "the plugin's restore ignores its token and is still running in the pool when the gate is entered");
        harness.Gate.GateTimeouts.Should().Be(0, "the backend's call ended on the reader's cancellation, so the gate never had to abandon its holder");
        rig.Calls.OptionsOf(AdapterTargets.CheckpointRestore).Single().Deadline.Should().BeGreaterThan(options.HandoverDrainTimeout, "the proxy reports no timeout before the reader's bound");
        await File.WriteAllTextAsync(GatePath(probe), "released");
        await probe.WaitForLineAsync(RestoredLine).GuardedAsync("the blocked restore to finish once released");
    }

    [Fact]
    public async Task A_restore_inside_the_bound_never_reports_a_timeout_of_its_own()
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var options = new WorkloadObservationReplicationOptions { HandoverDrainTimeoutSeconds = 45 };
        var instance = rig.NewInstance(PooledTestBudgets.With(options), ("checkpoint", "wait"), ("adapter-gate", GatePath(probe)), ("probe", probe.Path));
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        await using var harness = new Harness(rig, instance.Plugin, options, restorable: true);
        var armed = rig.Time.CreatedCount(options.HandoverDrainTimeout);

        var preparing = harness.Reader.PrepareAsync(CursorAfterTheCheckpoint(), DateTimeOffset.UnixEpoch, 1, 10, CancellationToken.None).AsTask();
        await probe.WaitForLineAsync(RestoreLine).GuardedAsync("the plugin to start the restore");
        await rig.Time.WaitForTimerAsync(options.HandoverDrainTimeout, armed + 1).GuardedAsync("the reader's bound to be armed");
        rig.Time.Advance(options.HandoverDrainTimeout - TimeSpan.FromMilliseconds(1));
        preparing.IsCompleted.Should().BeFalse("the restore is still inside the reader's bound");
        await File.WriteAllTextAsync(GatePath(probe), "released");
        await preparing.GuardedAsync("the restore to complete inside the bound");

        harness.Reader.Position.Should().Be(ResumeId, "the checkpoint was restored, not reported as an overrun");
        harness.Reader.CurrentSession.Should().Be(CheckpointSession);
        harness.Reader.LastQ.Should().Be(1);
    }

    [Fact]
    public async Task An_observe_the_pool_fails_is_recorded_as_a_failed_observer()
    {
        await using var rig = await PooledRig.StartAsync(NoHeartbeats);
        var probe = rig.NewProbe();
        var instance = rig.NewInstance(("probe", probe.Path));
        await instance.Plugin.StartAsync(CancellationToken.None).GuardedAsync("the instance to start");
        var options = new WorkloadObservationReplicationOptions();
        var faulted = new FaultLogger();
        await using var harness = new Harness(rig, instance.Plugin, options, restorable: false, faulted);
        var oversized = new string('"', 200_000);
        var entry = new ObservationStreamEntry(new StreamId(20, 0), ObservationEntryKind.Data, Guid.NewGuid(), 1, "vendor.frame", "msg-1", 1, ObservationDrop.None, oversized, null);
        var cursor = CursorAfterTheCheckpoint() with { LastId = new StreamId(30, 0) };

        await harness.Reader.PrepareAsync(cursor, DateTimeOffset.UnixEpoch, 1, 10, CancellationToken.None).AsTask().GuardedAsync("the first round");
        await harness.Reader.ApplyReadAsync([entry], 10, CancellationToken.None).AsTask().GuardedAsync("the entry to be applied");
        await faulted.Logged.GuardedAsync("the oversized observation to fail");
        await harness.Reader.PrepareAsync(cursor, DateTimeOffset.UnixEpoch, 2, 10, CancellationToken.None).AsTask().GuardedAsync("the second round");

        await probe.WaitForLineAsync("observation:gap:ObserverFailed").GuardedAsync("the plugin to hear the failed observer");
        probe.Lines().Should().NotContain(line => line.StartsWith("observation:observe:", StringComparison.Ordinal));
    }

    private sealed class FaultLogger : ILogger
    {
        private readonly TaskCompletionSource _logged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Logged => _logged.Task;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error && formatter(state, exception).Contains("threw while applying a replicated observation", StringComparison.Ordinal))
                _logged.TrySetResult();
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ObservationMetrics _metrics = ObservationTestTelemetry.Metrics();

        public Harness(PooledRig rig, PooledPlugin plugin, WorkloadObservationReplicationOptions options, bool restorable, ILogger? logger = null)
        {
            Gate = new ObservationDispatchGate(Options.Create(options), rig.Time, _metrics, NullLogger<ObservationDispatchGate>.Instance);
            var router = Substitute.For<IPluginDataFrameRouter>();
            router.ResolvePluginIncarnation(plugin.InstanceId).Returns(new PluginIncarnation(plugin, 1));
            var registry = Substitute.For<IWorkloadSessionRegistry>();
            Reader = new ObservationInstanceReader(
                new WorkloadInstanceRef(Observed, WorkloadId),
                LocalOpt,
                plugin.InstanceId,
                1,
                restorable,
                router,
                new RedisObservationStore(Multiplexer(), _metrics, NullLogger<RedisObservationStore>.Instance),
                new ObservationLocalSessions(rig.Time),
                Gate,
                new ObservationPresence(registry, rig.Time),
                new ObservationProcessBudget(options.ReaderQueueProcessBytes),
                options,
                rig.Time,
                _metrics,
                logger ?? NullLogger.Instance);
        }

        public ObservationInstanceReader Reader { get; }

        public ObservationDispatchGate Gate { get; }

        public ValueTask DisposeAsync() => Reader.DisposeAsync();

        private static IConnectionMultiplexer Multiplexer()
        {
            var database = Substitute.For<IDatabase>();
            database.HashGetAllAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(call =>
                (string)call.Arg<RedisKey>()! == (string)ObservationKeys.Checkpoint(Observed)!
                    ? Task.FromResult<HashEntry[]>(
                    [
                        new("s", CheckpointSession.ToString("N")),
                        new("resumeId", $"{ResumeId.Milliseconds}-{ResumeId.Sequence}"),
                        new("q", 1),
                        new("complete", "1"),
                        new("bytes", CheckpointText.Length),
                        new("at", 1),
                        new("json", CheckpointText),
                    ])
                    : Task.FromResult(Array.Empty<HashEntry>()));
            var multiplexer = Substitute.For<IConnectionMultiplexer>();
            multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
            return multiplexer;
        }
    }
}
