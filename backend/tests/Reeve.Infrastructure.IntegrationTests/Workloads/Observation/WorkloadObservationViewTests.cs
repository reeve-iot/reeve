using System.Collections.Concurrent;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Observation;

[Collection("RedisIntegration")]
public sealed class WorkloadObservationViewTests(RedisContainerFixture redis) : ObservationStoreTestBase(redis)
{
    private const string ModuleId = "acme.test";
    private const string PluginVersion = "1.0";
    private const string WorkloadId = "wl-1";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly Guid Plugin = Guid.NewGuid();
    private static readonly Guid Session = Guid.NewGuid();

    [Fact]
    public async Task A_catch_up_returns_once_the_reader_holds_what_the_owner_had_assigned()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        await using var writer = await OpenWriterAsync(Session);
        await h.StartAsync();
        writer.Assign("m1", Encoding.UTF8.GetBytes("{\"v\":1}"));
        writer.Assign("m2", Encoding.UTF8.GetBytes("{\"v\":2}"));
        await EventuallyAsync(async () => (await Store.ReadCursorAsync(Instance))?.HighWaterQ == 2,
            "the owner assigned both observations");
        await EventuallyAsync(() => h.Service.Find(Instance)?.Availability == ObservationAvailability.Replicated,
            "the reader followed the owner");

        var caught = await View(h).CatchUpAsync(Instance, Deadline).AsTask().WaitAsync(Deadline);

        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.BehindOwner.Should().NotBeNull("a replicated view always says how far behind the owner it is");
        var applied = h.Service.Find(Instance)!.Applied;
        applied.Session.Should().Be(Session);
        applied.Q.Should().BeGreaterThanOrEqualTo(2, "the barrier only returns once the plugin has applied every q the owner had assigned");
    }

    [Fact]
    public async Task A_reader_that_cannot_reach_the_owners_assigned_q_times_out_with_a_growing_lag()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        await Store.OpenAsync(Instance, Session, null, OptOf(), force: false);
        await Store.AppendAsync(Instance, Session, [Data(1)], assignedQ: 5, shareBytes: 8 * MiB);
        await h.StartAsync();
        await EventuallyAsync(() => h.Service.Find(Instance)?.Availability == ObservationAvailability.Replicated,
            "the reader followed the owner");

        var view = View(h);
        var first = await view.CatchUpAsync(Instance, TimeSpan.FromMilliseconds(200)).AsTask().WaitAsync(Deadline);
        var second = await view.CatchUpAsync(Instance, TimeSpan.FromMilliseconds(200)).AsTask().WaitAsync(Deadline);

        first.Availability.Should().Be(ObservationAvailability.Replicated, "a timed-out barrier reports, it does not throw");
        first.Complete.Should().BeFalse("the wait ended at its timeout without the frames the owner had assigned");
        h.Service.Find(Instance)!.LastQ.Should().Be(1, "the owner never wrote what it had assigned");
        second.BehindOwner.Should().BeGreaterThan(first.BehindOwner!.Value,
            "an owner whose high water stands still falls further behind Redis time");
    }

    [Fact]
    public async Task A_paused_owner_ends_a_catch_up_instead_of_waiting_for_a_high_water_it_will_never_reach()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        await Store.OpenAsync(Instance, Session, null, OptOf(), force: false);
        await Store.AppendAsync(Instance, Session, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        await h.Service.PollRoundAsync(CancellationToken.None);
        await Store.HeartbeatAsync(Instance, Session, assignedQ: 5, paused: "oom", shareBytes: 8 * MiB);

        var caught = await View(h).CatchUpAsync(Instance, TimeSpan.FromMinutes(5)).AsTask().WaitAsync(Deadline);

        caught.OwnerPaused.Should().BeTrue();
        caught.Availability.Should().Be(ObservationAvailability.Replicated);
        caught.BehindOwner.Should().NotBeNull();
        h.Service.Rounds.Should().Be(0, "a paused owner is not worth asking the loop for another round");
    }

    [Fact]
    public async Task A_followed_owner_is_replicated_with_the_lag_its_cursor_shows()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        await Store.OpenAsync(Instance, Session, null, OptOf(), force: false);
        await Store.AppendAsync(Instance, Session, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        await h.Service.PollRoundAsync(CancellationToken.None);

        var freshness = await View(h).GetFreshnessAsync(Instance);

        freshness.Availability.Should().Be(ObservationAvailability.Replicated);
        freshness.BehindOwner.Should().NotBeNull();
        freshness.OwnerPaused.Should().BeFalse();
    }

    [Fact]
    public async Task The_checkpoint_hint_reaches_the_owner_once_inside_the_interval()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        await Store.OpenAsync(Instance, Session, null, OptOf(), force: false);
        var view = View(h);

        await view.RequestCheckpointAsync(Instance);

        var hint = (string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "ckptReq");
        hint.Should().NotBeNull("the plugin asked its owner for a checkpoint");

        await view.RequestCheckpointAsync(Instance);

        ((string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "ckptReq")).Should().Be(hint,
            "a hint inside the interval costs the owner nothing");
    }

    [Fact]
    public async Task An_instance_the_caller_does_not_own_is_unavailable_although_this_replica_follows_it()
    {
        await using var h = Build();
        h.Follow(Instance, WorkloadId);
        await Store.OpenAsync(Instance, Session, null, OptOf(), force: false);
        await Store.AppendAsync(Instance, Session, [Data(1)], assignedQ: 1, shareBytes: 8 * MiB);
        await h.Service.RefreshIfDueAsync(CancellationToken.None);
        await h.Service.PollRoundAsync(CancellationToken.None);

        var stranger = View(h, owns: false);

        (await stranger.GetFreshnessAsync(Instance)).Availability.Should().Be(ObservationAvailability.Unavailable);
        (await stranger.CatchUpAsync(Instance, TimeSpan.FromMinutes(5)).AsTask().WaitAsync(Deadline)).Availability
            .Should().Be(ObservationAvailability.Unavailable);
        await stranger.RequestCheckpointAsync(Instance);

        ((string?)await Db.HashGetAsync(ObservationKeys.Cur(Instance), "ckptReq")).Should().BeNull(
            "a plugin cannot hint for a workload instance that is not its own");
    }

    private WorkloadObservationView View(Harness h, bool owns = true)
    {
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.ListByPluginInstanceAsync(Plugin, Arg.Any<CancellationToken>()).Returns(
            Task.FromResult<IReadOnlyList<WorkloadInstance>>(owns
                ? [WorkloadInstance.Create(Instance, Plugin, ModuleId, WorkloadId, DateTimeOffset.UnixEpoch)]
                : []));
        var sessions = Substitute.For<IWorkloadSessionRegistry>();
        sessions.GetLocalityAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(WorkloadSessionLocality.Remote);
        var mode = ObservationReplicationTestMode.Create(true);
        return new WorkloadObservationView(Plugin, repository, new ObservationViewServices(mode, sessions,
            () => h.Service, Store, new ObservationLocalSessions(TimeProvider.System), TimeProvider.System,
            NullLogger.Instance, _ => false));
    }

    private async Task<WriterHandle> OpenWriterAsync(Guid sessionId)
    {
        var options = Tuned();
        var shares = new ObservationShareProvider(_ => Task.FromResult(1L), Options.Create(options),
            TimeProvider.System, ObservationTestTelemetry.Metrics(), NullLogger<ObservationShareProvider>.Instance);
        var writer = new ObservationSessionWriter(Instance, ObservationTestTelemetry.Workload, sessionId, OptIn(), Store, shares,
            new ObservationWriteQueue(options.WriterQueueBytes, new ObservationProcessBudget(options.WriterQueueProcessBytes)),
            options, _ => Task.FromResult(true), _ => Task.CompletedTask, TimeProvider.System,
            TimeProvider.System.GetTimestamp(), null, NoObservationAppendHints.Instance, ObservationTestTelemetry.Metrics(), NullLogger.Instance);
        var handle = new WriterHandle(writer);
        await writer.WaitForStateAsync(ObservationWriterState.Open, CancellationToken.None).WaitAsync(Deadline);
        return handle;
    }

    private Harness Build()
    {
        var options = Tuned();
        var rows = new Rows();
        var services = new ServiceCollection();
        services.AddScoped(_ => rows.Repository);
        var provider = services.BuildServiceProvider();
        var router = new FakeRouter(new RecordingConsumer());
        var targets = new FakeTargets();
        var mode = ObservationReplicationTestMode.Create(true);
        var optIns = new ObservationOptInResolver(mode, targets, router,
            NullLogger<ObservationOptInResolver>.Instance);
        var followSet = new ObservationFollowSet(provider.GetRequiredService<IServiceScopeFactory>(), router, optIns,
            Store, new ObservationLocalSessions(TimeProvider.System),
            new ObservationDispatchGate(Options.Create(options), TimeProvider.System, ObservationTestTelemetry.Metrics(), NullLogger<ObservationDispatchGate>.Instance),
            Substitute.For<IWorkloadSessionRegistry>(), Options.Create(options), TimeProvider.System, ObservationTestTelemetry.Metrics(), NullLoggerFactory.Instance);
        var shares = new ObservationShareProvider(_ => Task.FromResult(1L), Options.Create(options),
            TimeProvider.System, ObservationTestTelemetry.Metrics(),
            NullLogger<ObservationShareProvider>.Instance);
        var service = new ObservationReaderService(mode, followSet, Store, shares, Substitute.For<IClusterBus>(),
            Options.Create(options), TimeProvider.System, ObservationTestTelemetry.Metrics(),
            NullLogger<ObservationReaderService>.Instance);
        return new Harness(service, followSet, provider, rows, targets);
    }

    private static WorkloadObservationReplicationOptions Tuned() => new()
    {
        PollIntervalMilliseconds = 50,
        TotalBudgetBytes = 64 * MiB,
        PerStreamBudgetBytes = 64 * MiB,
        BatchIntervalMilliseconds = 5,
        HeartbeatIntervalMilliseconds = 100,
        OpenRetryMilliseconds = 20,
        HandoverGraceMilliseconds = 300,
        InstanceCountCacheSeconds = 3600,
    };

    private static ObservationOptIn OptIn() =>
        ObservationOptIn.From(new HashSet<string> { "k" }, ObservedTelemetry.None, ModuleId, PluginVersion);

    private static string OptOf() => OptIn().Opt;

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string what)
    {
        using var deadline = new CancellationTokenSource(Deadline);
        while (!await condition())
        {
            if (deadline.IsCancellationRequested) throw new TimeoutException($"Timed out waiting until {what}.");
            await Task.Delay(20);
        }
    }

    private static Task EventuallyAsync(Func<bool> condition, string what) =>
        EventuallyAsync(() => Task.FromResult(condition()), what);

    private sealed class Harness(
        ObservationReaderService service,
        ObservationFollowSet followSet,
        ServiceProvider provider,
        Rows rows,
        FakeTargets targets) : IAsyncDisposable
    {
        private bool _started;

        public ObservationReaderService Service => service;

        public void Follow(Guid instanceId, string workloadId)
        {
            rows.Add(instanceId, workloadId);
            targets.Map[instanceId] = workloadId;
        }

        public async Task StartAsync()
        {
            _started = true;
            await service.StartAsync(CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            if (_started) await service.StopAsync(CancellationToken.None);
            service.Dispose();
            await followSet.DisposeAsync();
            await provider.DisposeAsync();
        }
    }

    private sealed class WriterHandle : IAsyncDisposable
    {
        private readonly ObservationSessionWriter _writer;
        private readonly CancellationTokenSource _stopping = new();
        private long _received = 1_726_531_200_000;

        public WriterHandle(ObservationSessionWriter writer)
        {
            _writer = writer;
            _ = writer.RunAsync(_stopping.Token);
        }

        public void Assign(string messageId, byte[] payload) =>
            _writer.Completed(_writer.Assign("k", messageId, Interlocked.Increment(ref _received), payload));

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            await _writer.DisposeAsync();
            _stopping.Dispose();
        }
    }

    private sealed class Rows
    {
        private readonly List<WorkloadInstance> _rows = [];

        public Rows()
        {
            Repository = Substitute.For<IWorkloadInstanceRepository>();
            Repository.ListAllAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            {
                lock (_rows) return Task.FromResult<IReadOnlyList<WorkloadInstance>>([.. _rows]);
            });
        }

        public IWorkloadInstanceRepository Repository { get; }

        public void Add(Guid instanceId, string workloadId)
        {
            lock (_rows) _rows.Add(WorkloadInstance.Create(instanceId, Plugin, ModuleId, workloadId, DateTimeOffset.UnixEpoch));
        }
    }

    private sealed class FakeTargets : IWorkloadDeviceIngestionResolver
    {
        public long LifecycleGenerationOf(Guid moduleInstanceId) => 0;

        private readonly IDeviceEventSink _sink = Substitute.For<IDeviceEventSink>();

        public Dictionary<Guid, string> Map { get; } = [];

        public ValueTask<IDeviceEventSink?> ResolveAsync(Guid workloadInstanceId, CancellationToken cancellationToken = default) =>
            new(Map.ContainsKey(workloadInstanceId) ? _sink : null);

        public ValueTask<WorkloadIngestionTarget?> ResolveTargetAsync(Guid workloadInstanceId,
            CancellationToken cancellationToken = default) =>
            new(Map.TryGetValue(workloadInstanceId, out var workloadId)
                ? new WorkloadIngestionTarget(_sink, Plugin, ModuleId, workloadId)
                : null);
    }

    private sealed class FakeRouter(IAdapterObservationConsumer consumer) : IPluginDataFrameRouter
    {
        public IAdapterTelemetryIngestor? ResolveIngestor(Guid pluginInstanceId) => null;

        public bool IsInstanceLoaded(Guid pluginInstanceId) => true;

        public IAdapterDataFrameIngestor? ResolveDataFrameIngestor(Guid pluginInstanceId) => null;

        public IAdapterObservationConsumer? ResolveObservationConsumer(Guid pluginInstanceId) => consumer;

        public Reeve.Infrastructure.Plugins.PluginIncarnation? ResolvePluginIncarnation(Guid pluginInstanceId) =>
            new(ObservationTestPlugin.Of(consumer), 1);

        public string? GetPluginVersion(Guid pluginInstanceId) => PluginVersion;
    }

    private sealed class RecordingConsumer : IAdapterObservationConsumer
    {
        private readonly ConcurrentQueue<AdapterObservation> _observations = new();

        public IReadOnlySet<string> ObservedDataKinds => new HashSet<string> { "k" };

        public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.None;

        public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
        {
            _observations.Enqueue(observation);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct) => ValueTask.CompletedTask;
    }
}
