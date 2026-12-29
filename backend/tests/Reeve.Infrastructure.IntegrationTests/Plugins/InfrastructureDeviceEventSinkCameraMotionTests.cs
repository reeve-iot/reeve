using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.PluginAbstractions;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using ContractDeviceCapabilityDto = Reeve.Contracts.Devices.DeviceCapabilityDto;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkCameraMotionTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
    private const string Cam = "cam-1";
    private const string Barrier = "cam-barrier";
    private const string CamAlias = "zigbee2mqtt/cam-1";

    [Fact]
    public async Task An_accepted_motion_update_beats_once_now_with_its_observed_time_and_then_every_repeat()
    {
        await using var h = await Harness.CreateAsync();

        await h.ReportAsync(Cam, motion: true, observed: At.AddSeconds(-1));

        h.BeatsFor(h.CamId).Should().ContainSingle().Which.Should().Be(new Beat(h.CamId, DeviceTypes.Camera, At.AddSeconds(-1)));

        h.ClearBeats();
        await h.TickAsync(h.CamId, h.BarrierId);
        await h.TickAsync(h.CamId, h.BarrierId);

        h.BeatsFor(h.CamId).Select(b => b.At).Should().Equal(
            At + CameraMotionReporting.RepeatEvery, At + CameraMotionReporting.RepeatEvery * 2);
    }

    [Fact]
    public async Task A_second_true_update_keeps_one_repeater_that_ticks_once_per_repeat()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: true, observed: At);
        await h.ReportAsync(Cam, motion: true, observed: At.AddSeconds(1));
        h.ClearBeats();

        await h.TickAsync(h.CamId, h.BarrierId);
        await h.TickAsync(h.CamId, h.BarrierId);

        h.BeatsFor(h.CamId).Should().HaveCount(2, "one tick per elapsed repeat, from one repeater");
    }

    [Fact]
    public async Task A_stale_reordered_update_starts_nothing()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: false, observed: At.AddSeconds(10));

        await h.ReportAsync(Cam, motion: true, observed: At.AddSeconds(5));
        await h.SettleAsync();

        h.BeatsFor(h.CamId).Should().BeEmpty("the database kept the newer state, which says no motion");
    }

    [Fact]
    public async Task A_stale_reordered_update_stops_nothing()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: true, observed: At.AddSeconds(10));
        h.ClearBeats();

        await h.ReportAsync(Cam, motion: false, observed: At.AddSeconds(5));
        await h.TickAsync(h.CamId, h.BarrierId);
        await h.TickAsync(h.CamId, h.BarrierId);

        h.BeatsFor(h.CamId).Should().HaveCount(2, "the older false was rejected, so the stored state is still true");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public async Task An_accepted_update_without_motion_stops_the_repeater(bool? motion)
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: true, observed: At);
        h.ClearBeats();

        await h.ReportAsync(Cam, motion, observed: At.AddSeconds(1));
        await h.SettleAsync();

        h.BeatsFor(h.CamId).Should().BeEmpty();
        h.LookupsOf(Cam).Should().Be(0, "a stopped repeater does not tick");
    }

    [Fact]
    public async Task A_source_reported_offline_stops_and_coming_back_online_does_not_restart_it()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: true, observed: At);
        h.ClearBeats();

        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: false, CancellationToken.None);
        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: true, CancellationToken.None);
        await h.SettleAsync();

        h.BeatsFor(h.CamId).Should().BeEmpty("only a new accepted true update restarts the repeater");
        h.LookupsOf(Cam).Should().Be(0);

        await h.ReportAsync(Cam, motion: true, observed: At.AddSeconds(5));
        h.BeatsFor(h.CamId).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_end_reported_to_another_replica_ends_the_repeater_at_the_next_tick(bool offline)
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: true, observed: At);
        h.ClearBeats();

        if (offline)
        {
            await h.MarkOfflineBehindTheSinksBackAsync();
        }
        else
        {
            await h.ReportOnAnotherSinkAsync(Cam, motion: false, observed: At.AddSeconds(1));
        }

        await h.SettleAsync();

        h.BeatsFor(h.CamId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_removed_device_stops_its_repeater()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: true, observed: At);
        h.ClearBeats();

        await h.Sink.DeviceRemovedAsync(Cam, CancellationToken.None);
        await h.SettleAsync();

        h.BeatsFor(h.CamId).Should().BeEmpty();
        h.LookupsOf(Cam).Should().Be(0, "a stopped repeater does not tick");
    }

    [Fact]
    public async Task An_update_captured_before_the_offline_report_starts_nothing_and_leaves_the_source_offline()
    {
        await using var h = await Harness.CreateAsync();
        var backlog = new TaskCompletionSource();
        h.Sink.BeforeProcessBatchAsync = _ => backlog.Task;
        await h.QueueMotionAsync(Cam, observed: At);

        h.Clock.UtcNow = At.AddSeconds(1);
        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: false, CancellationToken.None);
        h.ClearBeats();
        backlog.SetResult();
        await h.Sink.WaitForSinkFlushAsync();
        await h.SettleAsync();

        h.BeatsFor(h.CamId).Should().BeEmpty();
        h.LookupsOf(Cam).Should().Be(0, "no repeater was started for the older update");
        (await h.StoredHealthAsync(Cam)).Should().Be(Reeve.Domain.Entities.SourceHealth.Offline);

        h.Clock.UtcNow = At.AddSeconds(2);
        await h.ReportAsync(Cam, motion: true, observed: At.AddSeconds(2));

        h.BeatsFor(h.CamId).Should().ContainSingle("an update captured after the offline report restarts normally");
        (await h.StoredHealthAsync(Cam)).Should().Be(Reeve.Domain.Entities.SourceHealth.Online);
    }

    [Fact]
    public async Task An_update_skipped_because_the_source_moved_stops_the_repeater_even_if_it_says_motion()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: true, observed: At);
        await h.MoveSourceToTargetBehindTheSinksBackAsync();
        h.ClearBeats();

        await h.ReportAsync(Cam, motion: true, observed: At.AddSeconds(1));
        await h.SettleAsync();

        h.BeatsFor(h.CamId).Should().BeEmpty("the skipped update sent nothing");
        h.BeatsFor(h.TargetId).Should().BeEmpty("and the repeater is gone, so it does not follow the source either");
        h.LookupsOf(Cam).Should().Be(0);
    }

    [Fact]
    public async Task A_source_moved_to_another_device_beats_onto_the_new_device_from_the_next_tick()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: true, observed: At);
        await h.MoveSourceToTargetAsync();
        h.ClearBeats();

        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        var beat = await h.NextBeatAsync(h.TargetId);

        beat.Should().Be(new Beat(h.TargetId, DeviceTypes.Camera, At + CameraMotionReporting.RepeatEvery));
        h.BeatsFor(h.CamId).Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_that_is_gone_from_the_database_ends_its_repeater_at_the_next_tick()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: true, observed: At);
        await h.DeleteCamDeviceAsync();
        h.ClearBeats();

        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.NextLookupAsync(Cam);
        await h.SettleAsync();

        h.BeatsFor(h.CamId).Should().BeEmpty();
        h.LookupsOf(Cam).Should().Be(1, "the first tick found nothing and ended the repeater");
    }

    [Fact]
    public async Task Disposing_the_sink_ends_every_repeater()
    {
        await using var h = await Harness.CreateAsync(barrierOnSecondSink: true);
        await h.ReportAsync(Cam, motion: true, observed: At);
        h.ClearBeats();

        await h.Sink.DisposeAsync();
        await h.SettleAsync();

        h.BeatsFor(h.CamId).Should().BeEmpty();
        h.LookupsOf(Cam).Should().Be(0, "no tick runs after the sink is disposed");
    }

    [Fact]
    public async Task A_move_reported_together_with_motion_opens_the_window_before_the_first_heartbeat()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: null, observed: At, pan: 10);
        h.Journal.Clear();

        await h.ReportAsync(Cam, motion: true, observed: At.AddSeconds(2), pan: 40);

        h.Journal.Should().Equal($"window {At.AddSeconds(2):o}", $"beat {At.AddSeconds(2):o}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_update_in_flight_cannot_restart_the_repeater_after_the_source_went_offline_or_was_removed(bool removed)
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: null, observed: At, pan: 10);
        var held = h.HoldNextWindowSignal();
        var update = h.ReportAsync(Cam, motion: true, observed: At.AddSeconds(1), pan: 40);
        await held.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        h.ClearBeats();

        var stop = removed
            ? h.Sink.DeviceRemovedAsync(Cam, CancellationToken.None)
            : h.Sink.DeviceAvailabilityChangedAsync(Cam, online: false, CancellationToken.None);
        held.Release.SetResult();
        await Task.WhenAll(update, stop);
        await h.SettleAsync();

        h.LookupsOf(Cam).Should().Be(0, "the stop came after the update and ended the repeater it started");
        h.BeatsFor(h.CamId).Should().NotBeEmpty("the update's own first heartbeat went out before the stop");
    }

    [Fact]
    public async Task A_source_reported_under_its_alias_keeps_repeating_while_its_state_says_motion()
    {
        await using var h = await Harness.CreateAsync();
        await h.DiscoverCamWithAliasAsync();

        await h.ReportAsync(CamAlias, motion: true, observed: At);
        h.ClearBeats();
        for (var i = 0; i < 4; i++) await h.TickAsync(h.CamId, h.BarrierId);

        h.BeatsFor(h.CamId).Should().HaveCount(4, "the repeater looks the stored source up by its canonical id, not by the alias the plugin reported");
    }

    [Theory]
    [InlineData(Cam, false)]
    [InlineData(CamAlias, false)]
    [InlineData(Cam, true)]
    [InlineData(CamAlias, true)]
    public async Task An_aliased_source_going_offline_or_being_removed_stops_its_repeater_under_either_id(string stopWith, bool removed)
    {
        await using var h = await Harness.CreateAsync();
        await h.DiscoverCamWithAliasAsync();
        await h.ReportAsync(CamAlias, motion: true, observed: At);
        h.ClearBeats();
        await h.TickAsync(h.CamId, h.BarrierId);
        h.BeatsFor(h.CamId).Should().NotBeEmpty("the repeater was running before the stop");
        h.ClearBeats();

        if (removed) await h.Sink.DeviceRemovedAsync(stopWith, CancellationToken.None);
        else await h.Sink.DeviceAvailabilityChangedAsync(stopWith, online: false, CancellationToken.None);
        await h.SettleAsync();

        h.BeatsFor(h.CamId).Should().BeEmpty();
        h.LookupsOf(Cam).Should().Be(0, "a stopped repeater does not tick");
    }

    [Fact]
    public async Task An_update_dropped_because_the_device_vanished_mid_batch_stops_the_repeater()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(Cam, motion: true, observed: At);
        await h.MarkOfflineBehindTheSinksBackAsync();
        h.BeforeHealthWrite = h.DeleteCamDeviceAsync;
        h.ClearBeats();

        await h.ReportAsync(Cam, motion: true, observed: At.AddSeconds(1));
        await h.SettleAsync();

        h.LookupsOf(Cam).Should().Be(0, "the dropped update ended the repeater, so no tick looked the source up");
        h.BeatsFor(h.CamId).Should().BeEmpty();
    }

    [Theory]
    [InlineData("matter")]
    [InlineData("frigate")]
    [InlineData(null)]
    public async Task The_plugin_that_ingested_the_update_makes_no_difference(string? pluginTypeId)
    {
        await using var h = await Harness.CreateAsync(pluginTypeId: pluginTypeId);

        await h.ReportAsync(Cam, motion: true, observed: At);

        h.BeatsFor(h.CamId).Should().ContainSingle();
    }

    [Fact]
    public async Task A_camera_state_on_a_device_that_is_not_a_camera_starts_nothing()
    {
        await using var h = await Harness.CreateAsync(deviceType: "Light");

        await h.ReportAsync(Cam, motion: true, observed: At);
        h.ClearBeats();
        await h.SettleAsync();

        h.BeatsFor(h.CamId).Should().BeEmpty();
        h.LookupsOf(Cam).Should().Be(0);
    }

    private sealed record Beat(Guid DeviceId, string? DeviceType, DateTimeOffset? At);

    private sealed class HeldSignal
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class JournalWindow(ConcurrentQueue<string> journal) : ICameraPtzQuietWindow
    {
        private HeldSignal? _held;

        public void HoldNext(HeldSignal held) => _held = held;

        public Task SignalAsync(Guid cameraId, CancellationToken cancellationToken) => throw new InvalidOperationException("A state update carries the instant of the move.");

        public async Task SignalAsync(Guid cameraId, DateTimeOffset signalAt, CancellationToken cancellationToken)
        {
            journal.Enqueue($"window {signalAt:o}");
            if (Interlocked.Exchange(ref _held, null) is { } held)
            {
                held.Entered.SetResult();
                await held.Release.Task;
            }
        }
    }

    private sealed class RecordingGate(ConcurrentQueue<string> journal) : ICameraMotionGate
    {
        private readonly ConcurrentQueue<Beat> _beats = new();

        public SemaphoreSlim Arrived { get; } = new(0);

        public IReadOnlyList<Beat> Beats => [.. _beats];

        public Task OnHeartbeatAsync(Guid logicalDeviceId, string? deviceType, DateTimeOffset? observedAtUtc, CancellationToken cancellationToken)
        {
            _beats.Enqueue(new Beat(logicalDeviceId, deviceType, observedAtUtc));
            journal.Enqueue($"beat {observedAtUtc:o}");
            Arrived.Release();
            return Task.CompletedTask;
        }
    }

    private sealed class CountingRuntime(
        IPluginDeviceRuntimeService inner, ConcurrentDictionary<string, int> lookups, ConcurrentQueue<string> lookedUp, SemaphoreSlim lookupArrived,
        Func<Func<Task>?> beforeHealthWrite) : IPluginDeviceRuntimeService
    {
        public Task NotifyRehomedAsync(
            Guid oldDeviceId, Guid targetDeviceId, DeviceAvailability? oldPreviousAvailability = null,
            DeviceAvailability? targetPreviousAvailability = null, Action<Func<CancellationToken, Task>>? deferPush = null,
            CancellationToken cancellationToken = default) =>
            inner.NotifyRehomedAsync(oldDeviceId, targetDeviceId, oldPreviousAvailability, targetPreviousAvailability, deferPush, cancellationToken);

        public Task<PluginDeviceRuntimeResolution> SyncDiscoveredDeviceAsync(
            PluginDeviceRuntimeDiscoveryRequest request, IReadOnlyCollection<ContractDeviceCapabilityDto> capabilities, ContractSourceHealth health,
            Action<Func<CancellationToken, Task>>? deferPush = null, CancellationToken cancellationToken = default) =>
            inner.SyncDiscoveredDeviceAsync(request, capabilities, health, deferPush, cancellationToken);

        public Task<PluginDeviceRuntimeResolution?> FindByExternalIdAsync(Guid pluginInstanceId, string externalId, CancellationToken cancellationToken = default)
        {
            lookups.AddOrUpdate(externalId, 1, (_, count) => count + 1);
            lookedUp.Enqueue(externalId);
            lookupArrived.Release();
            return inner.FindByExternalIdAsync(pluginInstanceId, externalId, cancellationToken);
        }

        public async Task RecordSourceHealthAsync(
            Guid logicalDeviceId, Guid sourceId, ContractSourceHealth health, DateTimeOffset? timestamp = null, Action<Func<CancellationToken, Task>>? deferPush = null,
            CancellationToken cancellationToken = default)
        {
            if (beforeHealthWrite() is { } hook)
            {
                await hook();
                return;
            }

            await inner.RecordSourceHealthAsync(logicalDeviceId, sourceId, health, timestamp, deferPush, cancellationToken);
        }

        public Task<int> ReassertSourceHealthAsync(
            Guid logicalDeviceId, Guid sourceId, ContractSourceHealth health, CancellationToken cancellationToken = default) =>
            inner.ReassertSourceHealthAsync(logicalDeviceId, sourceId, health, cancellationToken);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly RecordingGate gate;
        private readonly JournalWindow window;
        private readonly ConcurrentDictionary<string, int> lookups = new();
        private readonly ConcurrentQueue<string> lookedUp = new();
        private readonly SemaphoreSlim lookupArrived = new(0);
        private Func<Task>? beforeHealthWrite;
        private Guid instanceId;
        private InfrastructureDeviceEventSink? barrierSink;
        private ReeveDbContext db = null!;
        private ServiceProvider provider = null!;
        private string connectionString = null!;
        private int read;
        private int consumed;

        private Harness()
        {
            gate = new RecordingGate(Journal);
            window = new JournalWindow(Journal);
        }

        public ConcurrentQueue<string> Journal { get; } = new();

        public Func<Task>? BeforeHealthWrite
        {
            set => beforeHealthWrite = value;
        }

        public TestClock Clock { get; } = new(At);

        public FakeTimeProvider Time { get; } = new(At);

        public Guid CamId { get; private set; }

        public Guid BarrierId { get; private set; }

        public Guid TargetId { get; private set; }

        public InfrastructureDeviceEventSink Sink { get; private set; } = null!;

        public static async Task<Harness> CreateAsync(string deviceType = DeviceTypes.Camera, string? pluginTypeId = null, bool barrierOnSecondSink = false)
        {
            var harness = new Harness();
            await harness.InitialiseAsync(deviceType, pluginTypeId, barrierOnSecondSink);
            return harness;
        }

        public HeldSignal HoldNextWindowSignal()
        {
            var held = new HeldSignal();
            window.HoldNext(held);
            return held;
        }

        private async Task InitialiseAsync(string deviceType, string? pluginTypeId, bool barrierOnSecondSink)
        {
            db = await TestDbContextFactory.CreateAsync();
            connectionString = db.Database.GetConnectionString()!;
            instanceId = Guid.NewGuid();
            db.SeedPluginInstance(instanceId);
            CamId = Guid.NewGuid();
            BarrierId = Guid.NewGuid();
            TargetId = Guid.NewGuid();
            LogicalDeviceTestBuilder.AddLogicalDevice(db, CamId, Cam, "Camera", deviceType, null, DeviceAvailability.Online, At, instanceId);
            LogicalDeviceTestBuilder.AddLogicalDevice(db, BarrierId, Barrier, "Barrier", DeviceTypes.Camera, null, DeviceAvailability.Online, At, instanceId);
            LogicalDeviceTestBuilder.AddLogicalDevice(db, TargetId, "cam-target", "Target", DeviceTypes.Camera, null, DeviceAvailability.Online, At, instanceId);
            db.SaveChanges();

            var services = new ServiceCollection();
            Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
            services.AddLogging();
            services.AddIngestViewCaching();
            services.AddScoped(sp => new ReeveDbContext(
                new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(sp).WithApplicationServices().Options));
            services.AddSingleton<ISystemClock>(Clock);
            services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
            services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
            services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
            services.AddSingleton(Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());
            services.AddScoped<IPluginDeviceRuntimeService>(sp =>
                new CountingRuntime(ActivatorUtilities.CreateInstance<PluginDeviceRuntimeService>(sp), lookups, lookedUp, lookupArrived, () => Interlocked.Exchange(ref beforeHealthWrite, null)));
            services.AddSingleton(Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
            services.AddSingleton<ICameraMotionGate>(gate);
            services.AddSingleton<ICameraPtzQuietWindow>(window);
            services.AddSingleton<TelemetryLastValues>();
            provider = services.BuildServiceProvider();

            Sink = NewSink(pluginTypeId);
            if (barrierOnSecondSink) barrierSink = NewSink(pluginTypeId);

            await ReportAsync(Barrier, motion: true, observed: At);
            ClearBeats();
        }

        private InfrastructureDeviceEventSink NewSink(string? pluginTypeId) => new(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            Clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>(),
            pluginTypeId,
            timeProvider: Time);

        public Task DiscoverCamWithAliasAsync() => Sink.DeviceDiscoveredAsync(
            new DiscoveredCameraDevice(Cam, "Camera", CamAlias, Motion: new DiscoveredToggleFeature("motion", "Motion", false)), CancellationToken.None);

        public async Task ReportAsync(string source, bool? motion, DateTimeOffset observed, double? pan = null)
        {
            await ReportOnAsync(source == Barrier && barrierSink is not null ? barrierSink : Sink, source, motion, observed, pan);
        }

        public async Task ReportOnAnotherSinkAsync(string source, bool? motion, DateTimeOffset observed)
        {
            await using var other = NewSink(pluginTypeId: null);
            await ReportOnAsync(other, source, motion, observed);
        }

        private static async Task ReportOnAsync(InfrastructureDeviceEventSink sink, string source, bool? motion, DateTimeOffset observed, double? pan = null)
        {
            var state = new CameraDevice(Guid.NewGuid(), source, "Camera", Online: true, LastUpdateUtc: observed, Motion: motion, Pan: pan);
            await sink.DeviceStateChangedAsync(source, state, rawVendorPayload: null, CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
        }

        public Task QueueMotionAsync(string source, DateTimeOffset observed) => Sink.DeviceStateChangedAsync(
            source, new CameraDevice(Guid.NewGuid(), source, "Camera", Online: true, LastUpdateUtc: observed, Motion: true), rawVendorPayload: null, CancellationToken.None);

        public async Task<Reeve.Domain.Entities.SourceHealth> StoredHealthAsync(string source)
        {
            await using var other = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options);
            return await other.DeviceSources.AsNoTracking().Where(s => s.PluginInstanceId == instanceId && s.ExternalId == source).Select(s => s.Health).SingleAsync();
        }

        public async Task MarkOfflineBehindTheSinksBackAsync()
        {
            await using var other = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options);
            var sourceId = await other.DeviceSources.Where(s => s.PluginInstanceId == instanceId && s.ExternalId == Cam).Select(s => s.Id).SingleAsync();
            using var scope = provider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>()
                .RecordSourceHealthAsync(CamId, sourceId, ContractSourceHealth.Offline, At, cancellationToken: CancellationToken.None);
            provider.GetRequiredService<DeviceIngestViewCache>().InvalidateAll();
        }

        public IReadOnlyList<Beat> BeatsFor(Guid deviceId) => [.. gate.Beats.Skip(read).Where(b => b.DeviceId == deviceId)];

        public int LookupsOf(string source) => lookups.GetValueOrDefault(source);

        public void ClearBeats()
        {
            read = consumed = gate.Beats.Count;
            while (gate.Arrived.Wait(0))
            {
            }

            lookups.Clear();
            lookedUp.Clear();
            while (lookupArrived.Wait(0))
            {
            }
        }

        public async Task NextLookupAsync(string source)
        {
            while (true)
            {
                if (!await lookupArrived.WaitAsync(TimeSpan.FromSeconds(10))) throw new TimeoutException("No source lookup arrived.");
                if (lookedUp.TryDequeue(out var externalId) && externalId == source) return;
            }
        }

        public async Task<Beat> NextBeatAsync(Guid deviceId)
        {
            while (true)
            {
                if (!await gate.Arrived.WaitAsync(TimeSpan.FromSeconds(10))) throw new TimeoutException("No heartbeat arrived.");
                var beat = gate.Beats[consumed++];
                if (beat.DeviceId == deviceId) return beat;
            }
        }

        public async Task TickAsync(params Guid[] devices)
        {
            Time.Advance(CameraMotionReporting.RepeatEvery);
            var due = Time.GetUtcNow();
            var pending = devices.ToHashSet();
            while (pending.Count > 0)
            {
                if (!await gate.Arrived.WaitAsync(TimeSpan.FromSeconds(10))) throw new TimeoutException("No heartbeat arrived.");
                var beat = gate.Beats[consumed++];
                if (beat.At == due) pending.Remove(beat.DeviceId);
            }
        }

        public async Task SettleAsync()
        {
            for (var i = 0; i < 2; i++)
            {
                Time.Advance(CameraMotionReporting.RepeatEvery);
                await NextBeatAsync(BarrierId);
            }
        }

        public Task MoveSourceToTargetAsync() =>
            MoveSourceToTargetAsync(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(provider).Options);

        public async Task MoveSourceToTargetBehindTheSinksBackAsync()
        {
            await MoveSourceToTargetAsync(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options);
            await provider.GetRequiredService<ILiveDeviceStates>().ResetAsync([CamId]);
        }

        private async Task MoveSourceToTargetAsync(DbContextOptions<ReeveDbContext> options)
        {
            await using var other = new ReeveDbContext(options);
            var target = await other.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == TargetId);
            var merged = await other.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == CamId);
            foreach (var source in merged.Sources.ToList()) target.AttachSource(source, At.AddMinutes(1));
            other.LogicalDevices.Remove(merged);
            await other.SaveChangesAsync();
        }

        public async Task DeleteCamDeviceAsync()
        {
            await using var other = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(provider).Options);
            var device = await other.LogicalDevices.Include(d => d.Sources).ThenInclude(s => s.CurrentState).SingleAsync(d => d.Id == CamId);
            other.LogicalDevices.Remove(device);
            await other.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (Sink is not null) await Sink.DisposeAsync();
            if (barrierSink is not null) await barrierSink.DisposeAsync();
            if (provider is not null) await provider.DisposeAsync();
            if (db is not null) await db.DisposeAsync();
        }
    }
}
