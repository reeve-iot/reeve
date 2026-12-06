using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Adapters.Protocol.Session;
using Reeve.Application.Abstractions;
using Reeve.Application.Telemetry;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using WorkloadInstanceRef = Reeve.PluginAbstractions.WorkloadInstanceRef;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class ObservationHandoverTests : ObservationStoreTestBase, IAsyncLifetime
{
    private const string LocalOpt = "local-opt";
    private const string WorkloadId = "wl-1";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();

    private readonly ConcurrentQueue<string> _events = new();
    private readonly ObservationLocalSessions _localSessions = new(TimeProvider.System);
    private readonly RecordingConsumer _consumer;
    private readonly FakePlugin _plugin;
    private ObservationDispatchGate _gate = null!;
    private LoopReaders _readers = null!;
    private readonly ObservationMeterProbe _probe = new();
    private long _q;

    private IAdapterObservationConsumer? Resolved { get; set; }

    private long ResolvedIncarnation => Resolved is null && ResolvedPlugin is null ? 0 : 1;

    private IAdapterObservationCheckpointSource? ResolvedPlugin { get; set; }

    public ObservationHandoverTests(RedisContainerFixture redis) : base(redis)
    {
        _consumer = new RecordingConsumer(_events);
        _plugin = new FakePlugin(_events);
    }

    public new async ValueTask DisposeAsync()
    {
        _probe.Dispose();
        await base.DisposeAsync();
    }

    [Fact]
    public async Task The_previous_owners_tail_reaches_the_plugin_before_the_new_owners_own_frames()
    {
        using var live = _localSessions.Enter(Instance, B);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 2);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader();
        var handover = Handover(open);

        (await handover.TryBufferAsync(Frame("b1"), NextQ(), () => Record("sink:b1"))).Should().BeTrue();
        var running = handover.RunAsync(CancellationToken.None);
        (await handover.TryBufferAsync(Frame("b2"), NextQ(), () => Record("sink:b2"))).Should().BeTrue();
        await running.WaitAsync(Deadline);

        Events().Should().Equal("gap:ColdStart", "obs:1", "obs:2", "gap:OwnerIncomplete", "sink:b1", "sink:b2");
        (await handover.TryBufferAsync(Frame("b3"), NextQ(), () => Record("sink:b3"))).Should()
            .BeFalse("frames go straight through once the buffer is released");
    }

    [Fact]
    public async Task A_clean_handover_from_a_complete_checkpoint_publishes_a_complete_checkpoint()
    {
        using var live = _localSessions.Enter(Instance, B);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var appended = await Store.AppendAsync(Instance, A, [Data(1), Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 2, appended.Ids[^1].Id, complete: true, "{\"state\":\"a\"}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.CloseAsync(Instance, A, 2);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        open.PriorClosed.Should().BeTrue();
        await using var reader = Reader();
        var handover = Handover(open, Checkpointer());

        (await handover.TryBufferAsync(Frame("b1"), NextQ(), () => Record("sink:b1"))).Should().BeTrue();
        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        handover.OwnerComplete.Should().BeTrue();
        var ended = _probe.Seen(ObservationMetrics.HandoverSeconds).Should().ContainSingle().Subject;
        ended.Tag("outcome").Should().Be(ObservationHandover.CleanOutcome);
        ended.Tag("workload").Should().Be(WorkloadId);
        Events().Should().Equal("restore:{\"state\":\"a\"}", "sink:b1");
        var record = await Store.ReadCheckpointAsync(Instance);
        record!.SessionId.Should().Be(B);
        record.Complete.Should().BeTrue("nothing was missing, so this owner vouches for its own state");
    }

    [Fact]
    public async Task An_owner_vouches_for_nothing_until_its_drain_has_concluded()
    {
        using var live = _localSessions.Enter(Instance, B);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var appended = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 1, appended.Ids[^1].Id, complete: true, "{\"state\":\"a\"}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.CloseAsync(Instance, A, 1);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader();
        var checkpointer = Checkpointer();
        var handover = Handover(open, checkpointer);

        handover.Settled.Should().BeFalse("the drain has not run yet");
        checkpointer.OwnerIncomplete.Should().BeTrue("nothing this owner publishes may claim a view it has not proven");

        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        handover.Settled.Should().BeTrue();
        handover.OwnerComplete.Should().BeTrue();
        checkpointer.OwnerIncomplete.Should().BeFalse("the drain reached this session's open marker with nothing missing");
    }

    [Fact]
    public async Task A_drain_that_proved_itself_leaves_a_mark_made_beside_it_standing_on_the_owner_gauge()
    {
        using var live = _localSessions.Enter(Instance, B);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var appended = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 1, appended.Ids[^1].Id, complete: true, "{\"state\":\"a\"}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.CloseAsync(Instance, A, 1);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader();
        var checkpointer = Checkpointer();
        var handover = Handover(open, checkpointer);

        checkpointer.MarkOwnerIncomplete();

        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        handover.OwnerComplete.Should().BeTrue("the drain reached this session's open marker with nothing missing");
        checkpointer.OwnerIncomplete.Should().BeTrue("what the rebind marked is not something the drain can prove away");
        _probe.Collect();
        _probe.Latest(ObservationMetrics.IncompleteGauge).Should().ContainSingle(
            m => m.Tag("side") == ObservationMetrics.OwnerSide && m.Value == 1,
            "the series the operations guide pages on must not read 0 while this owner vouches for nothing");
    }

    [Fact]
    public async Task A_plugin_replaced_under_a_handover_is_never_told_and_nothing_it_publishes_clears_that()
    {
        using var live = _localSessions.Enter(Instance, B);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: true);
        open.PriorClosed.Should().BeFalse("the session before it was never closed cleanly");
        (await Store.CheckpointAsync(Instance, B, q: 0, open.OpenId, complete: true, "{\"state\":\"b\"}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await using var reader = Reader();
        var checkpointer = Checkpointer();
        var handover = Handover(open, checkpointer);
        Resolved = new RecordingConsumer(_events);
        ResolvedPlugin = new FakePlugin(_events);

        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        handover.OwnerComplete.Should().BeFalse();
        Events().Should().NotContain("gap:OwnerIncomplete", "the object this session was built on is nobody's plugin now");
        checkpointer.OwnerIncomplete.Should().BeTrue();

        await checkpointer.CheckpointNowAsync(CancellationToken.None);

        checkpointer.OwnerIncomplete.Should().BeTrue("a plugin that was never told cannot vouch for what it missed");
        (await Store.ReadCheckpointAsync(Instance))!.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task A_predecessor_that_never_closed_leaves_the_new_owner_incomplete()
    {
        using var live = _localSessions.Enter(Instance, B);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: true);
        open.PriorClosed.Should().BeFalse("the session before it was never closed cleanly");
        (await Store.CheckpointAsync(Instance, B, q: 0, open.OpenId, complete: true, "{\"state\":\"b\"}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await using var reader = Reader();
        var checkpointer = Checkpointer();
        var handover = Handover(open, checkpointer);

        (await handover.TryBufferAsync(Frame("b1"), NextQ(), () => Record("sink:b1"))).Should().BeTrue();
        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        handover.OwnerComplete.Should().BeFalse();
        Events().Should().Equal("restore:{\"state\":\"b\"}", "gap:OwnerIncomplete", "sink:b1");
        (await Store.ReadCheckpointAsync(Instance))!.Complete.Should()
            .BeFalse("the first checkpoint after the report carries the incompleteness");

        await checkpointer.CheckpointNowAsync(CancellationToken.None);

        checkpointer.OwnerIncomplete.Should().BeFalse();
        (await Store.ReadCheckpointAsync(Instance))!.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task A_warm_reader_delivers_the_outgoing_owners_tail_before_the_new_owners_own_frames()
    {
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var first = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 1, first.Ids[^1].Id, complete: true, "{\"state\":\"a\"}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await using var reader = Reader();
        await PollUntilAsync(() => reader.Complete);

        await Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 2);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        var handover = Handover(open);
        using var live = _localSessions.Enter(Instance, B);
        (await handover.TryBufferAsync(Frame("b1"), NextQ(), () => Record("sink:b1"))).Should().BeTrue();
        await PollUntilAsync(() => reader.Position >= open.OpenId);

        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        Events().Should().Equal("restore:{\"state\":\"a\"}", "obs:2", "sink:b1");
        handover.OwnerComplete.Should().BeTrue();
    }

    [Fact]
    public async Task A_reader_this_instance_no_longer_reads_with_leaves_the_owner_incomplete()
    {
        using var live = _localSessions.Enter(Instance, B);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var appended = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 1, appended.Ids[^1].Id, complete: true, "{\"state\":\"a\"}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.CloseAsync(Instance, A, 1);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader();
        await using var rebound = NewReader();
        var handover = Handover(open);
        (await handover.TryBufferAsync(Frame("b1"), NextQ(), () => Record("sink:b1"))).Should().BeTrue();

        _readers.OnPoll = () => _readers.Replacement = rebound;
        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        handover.OwnerComplete.Should().BeFalse("a drain proves nothing on a reader this instance no longer reads with");
        Events().Should().Contain("gap:OwnerIncomplete");
        Events().Should().EndWith(["sink:b1"]);
    }

    [Fact]
    public async Task A_chain_opened_again_while_the_drain_runs_leaves_the_owner_incomplete()
    {
        using var live = _localSessions.Enter(Instance, B);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var appended = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 1, appended.Ids[^1].Id, complete: true, "{\"state\":\"a\"}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.CloseAsync(Instance, A, 1);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader();
        var reopened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handover = Handover(open, reopened: reopened.Task);
        (await handover.TryBufferAsync(Frame("b1"), NextQ(), () => Record("sink:b1"))).Should().BeTrue();

        reopened.SetResult();
        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        handover.OwnerComplete.Should().BeFalse("the drain began at a marker the chain no longer starts from");
        Events().Should().Contain("gap:OwnerIncomplete");
    }

    [Fact]
    public async Task A_drain_that_stops_reaching_redis_releases_the_buffer_and_reports_the_owner_incomplete()
    {
        using var live = _localSessions.Enter(Instance, B);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 1);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader();
        var handover = Handover(open);
        (await handover.TryBufferAsync(Frame("b1"), NextQ(), () => Record("sink:b1"))).Should().BeTrue();

        _readers.FailFromPoll = new InvalidOperationException("the reader can no longer reach Redis");
        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        _readers.Polls.Should().BeGreaterThan(0, "the failure must be one the drain itself ran into");
        handover.OwnerComplete.Should().BeFalse();
        Events().Should().Equal("gap:OwnerIncomplete", "sink:b1");
    }

    [Fact]
    public async Task A_full_buffer_releases_early_and_the_reader_then_only_advances()
    {
        using var live = _localSessions.Enter(Instance, B);
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 1);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader();
        _readers = new LoopReaders(Store, Instance, reader) { Paused = true };
        var handover = Handover(open, bufferBytes: 512);

        (await handover.TryBufferAsync(Frame("b1", payloadChars: 100), NextQ(), () => Record("sink:b1"))).Should().BeTrue();
        (await handover.TryBufferAsync(Frame("b2", payloadChars: 100), NextQ(), () => Record("sink:b2"))).Should().BeFalse();
        await Record("sink:b2");
        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        Events().Should().Equal("gap:OwnerIncomplete", "sink:b1", "sink:b2");

        _readers.Paused = false;
        await Store.AppendAsync(Instance, B, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await PollUntilAsync(() => reader.Position > open.OpenId);

        reader.QueuedCount.Should().Be(0, "an entry read after the drain is neither delivered nor waiting to be");
        Events().Should().Equal("gap:OwnerIncomplete", "sink:b1", "sink:b2");
    }

    [Fact]
    public async Task A_drain_that_runs_out_of_time_releases_what_it_held_and_reports_it()
    {
        using var live = _localSessions.Enter(Instance, B);
        using var older = _localSessions.Enter(Instance, A);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader();
        var handover = Handover(open, drainTimeoutSeconds: 1);

        (await handover.TryBufferAsync(Frame("b1"), NextQ(), () => Record("sink:b1"))).Should().BeTrue();
        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        Events().Should().Equal("gap:OwnerIncomplete", "sink:b1");
        handover.OwnerComplete.Should().BeFalse();
    }

    [Fact]
    public async Task A_call_that_holds_the_instances_gate_keeps_the_new_sessions_first_frame_waiting()
    {
        using var live = _localSessions.Enter(Instance, B);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader();
        var handover = Handover(open);
        await handover.TryBufferAsync(Frame("b1"), NextQ(), async () =>
        {
            using var lease = await _gate.EnterAsync(Instance, ObservationTestTelemetry.Workload, CancellationToken.None);
            await Record("sink:b1");
        });

        var holder = await _gate.EnterAsync(Instance, ObservationTestTelemetry.Workload, CancellationToken.None);
        var running = handover.RunAsync(CancellationToken.None);
        await EventuallyAsync(() => _gate.Waiting > 0, "the handover waiting on the gate");
        Events().Should().BeEmpty("an older loop is still inside the plugin");

        holder.Dispose();
        await running.WaitAsync(Deadline);

        Events().Should().Equal("gap:ColdStart", "gap:OwnerIncomplete", "sink:b1");
    }

    [Fact]
    public async Task A_hole_reported_after_the_handover_hands_back_only_what_the_plugin_never_saw()
    {
        var live = _localSessions.Enter(Instance, B);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        await using var reader = Reader();
        var handover = Handover(open);
        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);
        var before = Events().Count;
        handover.ReportHole(3);
        live.Dispose();
        await Store.AppendAsync(Instance, B, [Data(1), Data(2), Data(3)], assignedQ: 3, shareBytes: 8 * MiB);

        await PollUntilAsync(() => Events().Contains("obs:3"));

        Events().Skip(before).Where(e => e.StartsWith("obs:", StringComparison.Ordinal)).Should()
            .Equal(["obs:3"], "what the plugin applied itself is never handed to it again without a restore");
    }

    [Fact]
    public async Task A_plugin_loaded_after_the_loops_last_refresh_still_takes_over_cleanly()
    {
        var loaded = false;
        await using var loop = Following(() => Volatile.Read(ref loaded));
        await Store.OpenAsync(Instance, A, null, LocalOpt, force: false);
        var first = await Store.AppendAsync(Instance, A, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        (await Store.CheckpointAsync(Instance, A, q: 1, first.Ids[^1].Id, complete: true, "{\"state\":\"a\"}", 8 * MiB))
            .Should().Be(ObservationCheckpointStatus.Accepted);
        await Store.AppendAsync(Instance, A, [Data(2)], assignedQ: 2, shareBytes: 8 * MiB);
        await Store.CloseAsync(Instance, A, 2);
        await loop.Service.StartAsync(CancellationToken.None);
        await EventuallyAsync(() => loop.Service.Rounds > 0, "the loop refreshed before the plugin loaded");
        loop.Service.Find(Instance).Should().BeNull();

        Volatile.Write(ref loaded, true);
        using var live = _localSessions.Enter(Instance, B);
        var open = await Store.OpenAsync(Instance, B, null, LocalOpt, force: false);
        var handover = Handover(open, Checkpointer(), readers: loop.Service);
        (await handover.TryBufferAsync(Frame("b1"), NextQ(), () => Record("sink:b1"))).Should().BeTrue();
        await handover.RunAsync(CancellationToken.None).WaitAsync(Deadline);

        handover.OwnerComplete.Should().BeTrue("the reader the handover asked for restored and replayed the predecessor");
        _probe.Seen(ObservationMetrics.HandoverSeconds).Should().ContainSingle().Which.Tag("outcome")
            .Should().Be(ObservationHandover.CleanOutcome);
        Events().Should().Equal("restore:{\"state\":\"a\"}", "obs:2", "sink:b1");
    }

    private ObservationInstanceReader Reader()
    {
        var reader = NewReader();
        _readers = new LoopReaders(Store, Instance, reader);
        return reader;
    }

    private ObservationInstanceReader NewReader()
    {
        var options = Tuned();
        var gate = Gate();
        var router = Substitute.For<IPluginDataFrameRouter>();
        router.ResolveObservationConsumer(Instance).Returns(_consumer);
        router.ResolvePluginIncarnation(Instance).Returns(
            new Reeve.Infrastructure.Plugins.PluginIncarnation(ObservationTestPlugin.Of(_consumer, _plugin), 0));
        return new ObservationInstanceReader(new WorkloadInstanceRef(Instance, WorkloadId), LocalOpt, Instance, 0, true, router,
            Store, _localSessions, gate, new ObservationPresence(Substitute.For<IWorkloadSessionRegistry>(), TimeProvider.System),
            new ObservationProcessBudget(options.ReaderQueueProcessBytes), options, TimeProvider.System, _probe.Metrics,
            NullLogger.Instance);
    }

    private ObservationDispatchGate Gate() => _gate ??= new ObservationDispatchGate(Options.Create(Tuned()), TimeProvider.System,
        _probe.Metrics, NullLogger<ObservationDispatchGate>.Instance);

    private FollowingLoop Following(Func<bool> loaded)
    {
        var options = new WorkloadObservationReplicationOptions
        {
            Enabled = true,
            TotalBudgetBytes = 64 * MiB,
            PerStreamBudgetBytes = 64 * MiB,
            HandoverGraceMilliseconds = 100,
            PollIntervalMilliseconds = 50,
            InstanceCountCacheSeconds = 3600,
        };
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.ListAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
            [WorkloadInstance.Create(Instance, Instance, "acme.test", WorkloadId, DateTimeOffset.UnixEpoch)]));
        var provider = new ServiceCollection().AddScoped(_ => rows).BuildServiceProvider();
        var router = Substitute.For<IPluginDataFrameRouter>();
        router.IsInstanceLoaded(Instance).Returns(_ => loaded());
        router.ResolveObservationConsumer(Instance).Returns(_ => loaded() ? _consumer : null);
        router.ResolvePluginIncarnation(Instance).Returns(_ => loaded()
            ? new Reeve.Infrastructure.Plugins.PluginIncarnation(ObservationTestPlugin.Of(_consumer, _plugin), 0)
            : null);
        var optIns = Resolver();
        optIns.ResolveAsync(Instance, Arg.Any<CancellationToken>()).Returns(
            new ValueTask<ObservationOptIn>(new ObservationOptIn(new HashSet<string> { "k" }, ObservedTelemetry.State, LocalOpt)));
        var followSet = new ObservationFollowSet(provider.GetRequiredService<IServiceScopeFactory>(), router, optIns, Store,
            _localSessions, Gate(), Substitute.For<IWorkloadSessionRegistry>(), Options.Create(options), TimeProvider.System,
            ObservationTestTelemetry.Metrics(), NullLoggerFactory.Instance);
        var service = new ObservationReaderService(ObservationReplicationTestMode.Create(true, clustered: true), followSet,
            Store, Shares(options), Substitute.For<IClusterBus>(), Options.Create(options), TimeProvider.System,
            ObservationTestTelemetry.Metrics(), NullLogger<ObservationReaderService>.Instance);
        return new FollowingLoop(service, followSet, provider);
    }

    private async Task PollUntilAsync(Func<bool> until)
    {
        for (var round = 0; round < 600 && !until(); round++)
        {
            await _readers.PollAsync(CancellationToken.None);
            if (!until()) await Task.Delay(20);
        }

        until().Should().BeTrue("the reader should have reached what the test waits for");
    }

    private ObservationCheckpointer Checkpointer() =>
        new(new WorkloadInstanceRef(Instance, WorkloadId), B,
            new ObservationCheckpointTarget(new WorkloadInstanceRef(Instance, WorkloadId), Instance, 0, _plugin), Resolver(), () => (0, null), Store, Shares(Tuned()), Gate(),
            Tuned(), TimeProvider.System, _probe.Metrics, NullLogger.Instance);

    private IObservationOptInResolver Resolver()
    {
        var resolver = Substitute.For<IObservationOptInResolver>();
        var instance = new WorkloadInstanceRef(Instance, WorkloadId);
        resolver.ResolveConsumerAsync(Instance, Arg.Any<CancellationToken>()).Returns(
            _ => new ValueTask<ObservationConsumerTarget?>(new ObservationConsumerTarget(instance, Instance, ResolvedIncarnation, Resolved ?? _consumer)));
        resolver.ResolveCheckpointsAsync(Instance, Arg.Any<CancellationToken>()).Returns(
            _ => new ValueTask<ObservationCheckpointTarget?>(new ObservationCheckpointTarget(instance, Instance, ResolvedIncarnation, ResolvedPlugin ?? _plugin)));
        return resolver;
    }

    private ObservationHandover Handover(ObservationOpenResult open, ObservationCheckpointer? checkpointer = null,
        long bufferBytes = 16 * MiB, int drainTimeoutSeconds = 30, Task? reopened = null, IObservationReaders? readers = null)
    {
        var options = Tuned(bufferBytes, drainTimeoutSeconds);
        var signal = new ObservationOpenSignal(Task.FromResult<ObservationOpen?>(new ObservationOpen(open.OpenId, open.PriorClosed)),
            new TaskCompletionSource().Task, reopened ?? new TaskCompletionSource().Task);
        return new ObservationHandover(B, new ObservationConsumerTarget(new WorkloadInstanceRef(Instance, WorkloadId), Instance, 0, _consumer),
            Resolver(), checkpointer, Gate(), _localSessions, readers ?? _readers, signal,
            TimeProvider.System.GetTimestamp(), new ObservationProcessBudget(options.HandoverBufferProcessBytes), options,
            TimeProvider.System, _probe.Metrics, NullLogger.Instance);
    }

    private long NextQ() => Interlocked.Increment(ref _q);

    private static WorkloadObservationReplicationOptions Tuned(long bufferBytes = 16 * MiB, int drainTimeoutSeconds = 30) => new()
    {
        TotalBudgetBytes = 64 * MiB,
        PerStreamBudgetBytes = 64 * MiB,
        HandoverGraceMilliseconds = 100,
        HandoverBufferBytes = bufferBytes,
        HandoverDrainTimeoutSeconds = drainTimeoutSeconds,
    };

    private static ObservationShareProvider Shares(WorkloadObservationReplicationOptions options) =>
        new(_ => Task.FromResult(1L), Options.Create(options), TimeProvider.System, ObservationTestTelemetry.Metrics(), NullLogger<ObservationShareProvider>.Instance);

    private static SessionEnvelope Frame(string messageId, int payloadChars = 4) =>
        new(messageId, SessionFrameType.Data, JsonDocument.Parse($"\"{new string('x', payloadChars)}\"").RootElement,
            SessionDataKinds.State);

    private Task Record(string what)
    {
        _events.Enqueue(what);
        return Task.CompletedTask;
    }

    private IReadOnlyList<string> Events() => _events.ToList();

    private static async Task EventuallyAsync(Func<bool> condition, string what)
    {
        for (var round = 0; round < 1200 && !condition(); round++) await Task.Delay(25);
        condition().Should().BeTrue($"the test needs {what}");
    }

    private sealed class LoopReaders(RedisObservationStore store, Guid instance, ObservationInstanceReader reader)
        : IObservationReaders
    {
        private int _polls;

        public bool Paused { get; set; }

        public ObservationInstanceReader? Replacement { get; set; }

        public Exception? FailFromPoll { get; set; }

        public int Polls => Volatile.Read(ref _polls);

        public Action? OnPoll { get; set; }

        public ObservationInstanceReader? Find(Guid instanceId) =>
            instanceId == instance ? Replacement ?? reader : null;

        public Task RefreshNowAsync(CancellationToken ct) => PollAsync(ct);

        public async Task<bool> PollNowAsync(Guid instanceId, CancellationToken ct)
        {
            await PollAsync(ct).ConfigureAwait(false);
            return !Paused;
        }

        public async Task PollAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _polls);
            OnPoll?.Invoke();
            if (FailFromPoll is { } failure) throw failure;
            if (Paused)
            {
                await Task.Delay(20, ct).ConfigureAwait(false);
                return;
            }

            var batch = await store.ReadCursorsAsync([instance], ct).ConfigureAwait(false);
            var polledAt = TimeProvider.System.GetTimestamp();
            await reader.PollAsync(batch.Cursors[instance], batch.RedisTime, polledAt, 100, ct).ConfigureAwait(false);
        }
    }

    private sealed class FollowingLoop(ObservationReaderService service, ObservationFollowSet followSet,
        ServiceProvider provider) : IAsyncDisposable
    {
        public ObservationReaderService Service => service;

        public async ValueTask DisposeAsync()
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
            await followSet.DisposeAsync();
            await provider.DisposeAsync();
        }
    }

    private sealed class RecordingConsumer(ConcurrentQueue<string> events) : IAdapterObservationConsumer
    {
        public IReadOnlySet<string> ObservedDataKinds => new HashSet<string> { "k" };
        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.State;

        public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
        {
            events.Enqueue($"obs:{observation.Sequence}");
            return ValueTask.CompletedTask;
        }

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
        {
            events.Enqueue($"gap:{gap.Reason}");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakePlugin(ConcurrentQueue<string> events) : IAdapterObservationCheckpointSource
    {
        public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) =>
            ValueTask.FromResult<AdapterObservationCheckpoint?>(new AdapterObservationCheckpoint("{\"state\":\"b\"}", true));

        public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct)
        {
            events.Enqueue($"restore:{checkpointJson}");
            return ValueTask.CompletedTask;
        }
    }
}
