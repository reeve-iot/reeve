using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Infrastructure.Tests.Helpers;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Reconciling;
using Reeve.Tests.Shared;
using Xunit;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkGrainReportTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_device_whose_grain_does_not_answer_comes_again_while_the_rest_of_the_batch_is_published_at_once()
    {
        await using var rig = new Rig();
        var silent = rig.Add("silent");
        var other = rig.Add("other");
        rig.Silence(silent.DeviceId, times: 1);

        await rig.BatchAsync(() => [rig.ReportAsync("silent", "one"), rig.ReportAsync("other", "one")]);
        await rig.Clock.WaitForTimersAsync(1);
        await Spin.UntilAsync(() => rig.Published.Count == 1);

        rig.Published.Select(published => published.DeviceId).Should().Equal(other.DeviceId);
        rig.CallsFor(silent.DeviceId).Should().Be(1);
        rig.Sink.PendingStateUpdateCount.Should().BeGreaterThan(0);

        rig.Clock.Advance(DeviceIngestQueue.FailedPassRetryDelay);
        await rig.DrainAsync();

        rig.CallsFor(silent.DeviceId).Should().Be(2);
        rig.CallsFor(other.DeviceId).Should().Be(1);
        rig.Published.Select(published => published.DeviceId).Should().Equal(other.DeviceId, silent.DeviceId);
        Preset(rig.LiveStates.HeldState(silent.DeviceId, silent.SourceId)!.TypedStateJson).Should().Be("one");
    }

    [Fact]
    public async Task Only_the_report_of_the_active_source_is_sent_as_one()
    {
        await using var rig = new Rig();
        var main = rig.Add("a-main");
        var backup = rig.Add("b-backup", main.DeviceId);
        await rig.SeedRowAsync(main, backup);

        await rig.BatchAsync(() => [rig.ReportAsync("a-main", "one"), rig.ReportAsync("b-backup", "two")]);
        await rig.DrainAsync();

        rig.LiveStates.ReportCalls.SelectMany(call => call.Reports)
            .Where(report => report.SourceId == main.SourceId || report.SourceId == backup.SourceId)
            .ToDictionary(report => report.SourceId, report => report.FromActiveSource)
            .Should().BeEquivalentTo(new Dictionary<Guid, bool> { [main.SourceId] = true, [backup.SourceId] = false });
    }

    [Fact]
    public async Task The_last_state_an_ending_sink_stores_is_announced_too()
    {
        await using var rig = new Rig();
        var lamp = rig.Add("lamp");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sink.EnqueueFeedPublishForTest("busy", async cancellationToken =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(cancellationToken);
        }, 1);
        await entered.Task.WaitAsync(Bound);
        await rig.ReportAsync("lamp", "last");

        var stopped = rig.Sink.DisposeAsync().AsTask();
        await Spin.UntilAsync(() => rig.LiveStates.HeldState(lamp.DeviceId, lamp.SourceId) is not null, Bound);
        release.SetResult();
        await stopped.WaitAsync(Bound);

        rig.Published.Select(published => published.DeviceId).Should().Equal(lamp.DeviceId);
    }

    [Fact]
    public async Task The_pass_after_an_unanswered_device_waits_the_retry_delay()
    {
        await using var rig = new Rig();
        var silent = rig.Add("silent");
        rig.Silence(silent.DeviceId, times: 1);

        await rig.ReportAsync("silent", "one");
        await rig.Clock.WaitForTimersAsync(1);
        rig.Clock.Advance(DeviceIngestQueue.FailedPassRetryDelay - TimeSpan.FromMilliseconds(1));

        rig.CallsFor(silent.DeviceId).Should().Be(1);
        rig.Sink.PendingStateUpdateCount.Should().Be(1);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await rig.DrainAsync();

        rig.CallsFor(silent.DeviceId).Should().Be(2);
    }

    [Fact]
    public async Task A_device_that_stays_unanswered_for_more_passes_than_the_poison_limit_is_not_dropped()
    {
        await using var rig = new Rig();
        var silent = rig.Add("silent");
        const int failures = 8;
        rig.Silence(silent.DeviceId, failures);

        await rig.ReportAsync("silent", "one");
        for (var pass = 1; pass <= failures; pass++)
        {
            await rig.Clock.AdvanceOnceCreatedAsync(pass, DeviceIngestQueue.FailedPassRetryDelay);
        }

        await rig.DrainAsync();

        rig.CallsFor(silent.DeviceId).Should().Be(failures + 1);
        rig.Sink.DroppedUpdateCount.Should().Be(0);
        rig.Published.Should().ContainSingle().Which.DeviceId.Should().Be(silent.DeviceId);
    }

    [Fact]
    public async Task An_unanswered_device_is_not_counted_as_poison_when_its_batch_then_fails()
    {
        await using var rig = new Rig(measuringFails: () => new InvalidOperationException("the readings cannot be processed"));
        var silent = rig.Add("silent");
        rig.Add("measuring", deviceType: "Sensor");
        const int failures = 8;
        const int rejectedPasses = 4;
        rig.Silence(silent.DeviceId, failures);

        Task Measure() => rig.Sink.DeviceStateChangedAsync("measuring", """{"temperature":21}""", CancellationToken.None);

        await rig.BatchAsync(() => [rig.ReportAsync("silent", "one"), Measure()]);
        for (var pass = 1; pass <= failures; pass++)
        {
            await rig.Clock.WaitForTimersAsync(pass);
            if (pass < rejectedPasses)
            {
                await Measure();
            }

            rig.Clock.Advance(DeviceIngestQueue.FailedPassRetryDelay);
        }

        await rig.DrainAsync();

        rig.Sink.DroppedUpdateCount.Should().Be(1);
        rig.CallsFor(silent.DeviceId).Should().Be(failures + 1);
        rig.Published.Should().ContainSingle(published => published.DeviceId == silent.DeviceId);
    }

    [Fact]
    public async Task A_newer_report_of_the_same_source_replaces_the_one_that_waits_for_its_grain()
    {
        await using var rig = new Rig();
        var silent = rig.Add("silent");
        rig.Silence(silent.DeviceId, times: 1);

        await rig.ReportAsync("silent", "one");
        await rig.Clock.WaitForTimersAsync(1);
        await rig.ReportAsync("silent", "two");
        rig.Clock.Advance(DeviceIngestQueue.FailedPassRetryDelay);
        await rig.DrainAsync();

        var calls = rig.LiveStates.ReportCalls;
        calls.Should().HaveCount(2);
        Preset(calls[1].Reports.Should().ContainSingle().Which.TypedStateJson).Should().Be("two");
    }

    [Fact]
    public async Task An_unanswered_device_is_sent_again_when_its_batch_then_fails_at_the_database()
    {
        await using var rig = new Rig(measuringFails: () => new NpgsqlException("The connection is gone."));
        var silent = rig.Add("silent");
        var measuring = rig.Add("measuring", deviceType: "Sensor");
        rig.Silence(silent.DeviceId, times: 1);

        await rig.BatchAsync(() =>
        [
            rig.ReportAsync("silent", "one"),
            rig.Sink.DeviceStateChangedAsync("measuring", """{"temperature":21}""", CancellationToken.None),
        ]);
        await rig.Clock.AdvanceOnceCreatedAsync(1, DeviceIngestQueue.FailedPassRetryDelay);
        await Spin.UntilAsync(() => rig.CallsFor(silent.DeviceId) == 2 && rig.CallsFor(measuring.DeviceId) == 2);

        Preset(rig.LiveStates.HeldState(silent.DeviceId, silent.SourceId)!.TypedStateJson).Should().Be("one");
        rig.Sink.DroppedUpdateCount.Should().Be(0);
    }

    [Fact]
    public async Task States_are_published_while_the_database_does_not_take_their_history()
    {
        var history = Substitute.For<IHistoryStore>();
        history.AppendAsync(Arg.Any<IReadOnlyList<HistoryRow>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new NpgsqlException("The connection is gone.")));
        await using var rig = new Rig(history);
        var camera = rig.Add("camera");
        var measuring = rig.Add("measuring", deviceType: "Sensor");

        await rig.BatchAsync(() =>
        [
            rig.ReportAsync("camera", "one"),
            rig.Sink.DeviceStateChangedAsync("measuring", """{"temperature":21}""", CancellationToken.None),
        ]);
        await rig.DrainAsync();
        var flush = () => rig.Sink.History.FlushAsync(CancellationToken.None);
        await flush.Should().ThrowAsync<NpgsqlException>();

        rig.Published.Should().ContainSingle().Which.DeviceId.Should().Be(camera.DeviceId);
        rig.CallsFor(camera.DeviceId).Should().Be(1);
        rig.CallsFor(measuring.DeviceId).Should().Be(1, "history that waits must not send a state again");
        rig.Sink.DroppedUpdateCount.Should().Be(0);
    }

    [Fact]
    public async Task Two_updates_of_one_source_reach_the_grain_in_order_and_the_second_replaces_the_first()
    {
        await using var rig = new Rig();
        var camera = rig.Add("camera");

        await rig.BatchAsync(() => [rig.ReportAsync("camera", "porch"), rig.ReportAsync("camera", "door")]);
        await rig.DrainAsync();

        var call = rig.LiveStates.ReportCalls.Should().ContainSingle().Which;
        call.LogicalDeviceId.Should().Be(camera.DeviceId);
        call.Reports.Select(report => Preset(report.TypedStateJson)).Should().Equal("porch", "door");
        await rig.Ptz.Received(1).SignalAsync(camera.DeviceId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
        rig.Published.Select(published => published.Version).Should().Equal(1, 2);
    }

    [Fact]
    public async Task Two_sources_of_one_device_go_to_its_grain_in_one_call()
    {
        await using var rig = new Rig();
        var first = rig.Add("first");
        var second = rig.Add("second", deviceId: first.DeviceId);

        await rig.BatchAsync(() => [rig.ReportAsync("first", "one"), rig.ReportAsync("second", "two")]);
        await rig.DrainAsync();

        var call = rig.LiveStates.ReportCalls.Should().ContainSingle().Which;
        call.LogicalDeviceId.Should().Be(first.DeviceId);
        call.Reports.Select(report => report.SourceId).Should().Equal(first.SourceId, second.SourceId);
    }

    [Fact]
    public async Task An_offline_report_waits_until_the_answer_for_the_state_is_collected_so_its_push_is_the_last()
    {
        await using var rig = new Rig();
        var camera = rig.Add("camera");
        var backup = rig.Add("camera-backup", deviceId: camera.DeviceId);
        await rig.SeedRowAsync(camera, backup);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var statePublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.LiveStates.Answering = _ => held.Task;
        rig.BeforeOfflineWrite = statePublished.Task;
        var published = new ConcurrentQueue<(string SourceId, bool Online)>();
        rig.TypedFeed.Subscribe((snapshot, _) =>
        {
            published.Enqueue((snapshot.SourceId, snapshot.Online));
            statePublished.TrySetResult();
            return Task.CompletedTask;
        });

        await rig.ReportAsync("camera", "one");
        await Spin.UntilAsync(() => rig.LiveStates.ReportCalls.Length == 1);
        var offline = rig.Sink.DeviceAvailabilityChangedAsync("camera", online: false, CancellationToken.None);

        offline.IsCompleted.Should().BeFalse();
        rig.HealthWrites.Should().Equal(ContractSourceHealth.Online);
        rig.Sink.OfflineReportCount.Should().Be(0);
        published.Should().BeEmpty();

        held.SetResult();
        await offline.WaitAsync(Bound);
        await rig.DrainAsync();

        rig.HealthWrites.Should().Equal(ContractSourceHealth.Online, ContractSourceHealth.Offline);
        published.Should().Equal(("camera", true), ("camera-backup", true));
    }

    [Fact]
    public async Task A_batch_with_two_sources_on_one_lock_stripe_does_not_lock_itself_out()
    {
        await using var rig = new Rig();
        var stripe = rig.Sink.DeviceLocks.For("source-0");
        var colliding = Enumerable.Range(1, 100_000).Select(index => $"source-{index}")
            .First(candidate => ReferenceEquals(rig.Sink.DeviceLocks.For(candidate), stripe));
        rig.Add("source-0");
        rig.Add(colliding);

        await rig.BatchAsync(() => [rig.ReportAsync("source-0", "one"), rig.ReportAsync(colliding, "two")]);
        await rig.DrainAsync();

        rig.Published.Should().HaveCount(2);
        await rig.Sink.DeviceAvailabilityChangedAsync(colliding, online: false, CancellationToken.None).WaitAsync(Bound);
    }

    [Fact]
    public async Task A_source_that_left_its_device_publishes_nothing_and_its_next_report_goes_to_the_new_device()
    {
        await using var rig = new Rig();
        var source = rig.Add("moving");
        var newDevice = Guid.NewGuid();
        rig.LiveStates.NotMine.Add((source.DeviceId, source.SourceId));
        rig.LiveStates.Answering = _ =>
        {
            rig.Move("moving", newDevice);
            return Task.CompletedTask;
        };

        await rig.ReportAsync("moving", "one");
        await rig.DrainAsync();

        rig.Published.Should().BeEmpty();
        await rig.Notifier.DidNotReceive().NotifyDeviceStateChangedAsync(Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>());
        await rig.Notifier.DidNotReceive().NotifyDeviceSourceStateChangedAsync(Arg.Any<DeviceSourceStateChangedEvent>(), Arg.Any<CancellationToken>());
        var viewLoads = rig.ViewLoads(source.DeviceId);
        rig.LiveStates.Answering = null;

        await rig.ReportAsync("moving", "two");
        await rig.DrainAsync();

        rig.LiveStates.ReportCalls.Select(call => call.LogicalDeviceId).Should().Equal(source.DeviceId, newDevice);
        rig.Published.Should().ContainSingle().Which.DeviceId.Should().Be(newDevice);
        await rig.Runtime.Received(2).FindByExternalIdAsync(Arg.Any<Guid>(), "moving", Arg.Any<CancellationToken>());
        rig.ViewLoads(source.DeviceId).Should().Be(viewLoads);
    }

    [Fact]
    public async Task An_availability_change_whose_grain_does_not_answer_changes_nothing_and_the_repeat_changes_the_health()
    {
        await using var rig = new Rig();
        var camera = rig.Add("camera");
        await rig.SeedRowAsync(camera, rig.Add("camera-backup", deviceId: camera.DeviceId));
        var published = new ConcurrentQueue<(string SourceId, bool Online)>();
        rig.TypedFeed.Subscribe((snapshot, _) =>
        {
            published.Enqueue((snapshot.SourceId, snapshot.Online));
            return Task.CompletedTask;
        });
        rig.LiveStates.Failure = new TimeoutException("no grain answers");

        var act = () => rig.Sink.DeviceAvailabilityChangedAsync("camera", online: false, CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
        await rig.DrainAsync();
        rig.HealthWrites.Should().BeEmpty();
        rig.Sink.OfflineReportCount.Should().Be(0);
        published.Should().BeEmpty();

        rig.LiveStates.Failure = null;
        await act();
        await rig.DrainAsync();

        rig.HealthWrites.Should().Equal(ContractSourceHealth.Offline);
        rig.Sink.OfflineReportCount.Should().Be(1);
        published.Should().Equal(("camera-backup", true));
    }

    [Fact]
    public async Task An_offline_report_whose_grain_does_not_answer_still_stops_the_motion_repeat()
    {
        await using var rig = new Rig();
        var camera = rig.Add("camera");
        var barrier = rig.Add("barrier");
        var beats = new ConcurrentQueue<Guid>();
        rig.Gate.OnHeartbeatAsync(default, default, default, default).ReturnsForAnyArgs(call =>
        {
            beats.Enqueue(call.ArgAt<Guid>(0));
            return Task.CompletedTask;
        });
        int BeatsOf(Guid deviceId) => beats.Count(beat => beat == deviceId);
        await rig.ReportAsync("camera", "porch", motion: true);
        await rig.ReportAsync("barrier", "porch", motion: true);
        await rig.DrainAsync();
        await Spin.UntilAsync(() => BeatsOf(camera.DeviceId) == 1 && BeatsOf(barrier.DeviceId) == 1);
        rig.LiveStates.Failure = new TimeoutException("no grain answers");

        var act = () => rig.Sink.DeviceAvailabilityChangedAsync("camera", online: false, CancellationToken.None);

        await act.Should().ThrowAsync<TimeoutException>();
        rig.LiveStates.Failure = null;
        for (var repeat = 2; repeat <= 3; repeat++)
        {
            rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
            var due = repeat;
            await Spin.UntilAsync(() => BeatsOf(barrier.DeviceId) == due);
        }

        BeatsOf(camera.DeviceId).Should().Be(1);
        rig.HealthWrites.Should().NotContain(ContractSourceHealth.Offline);
        rig.Sink.OfflineReportCount.Should().Be(0);
    }

    [Fact]
    public async Task A_camera_that_moved_signals_the_ptz_window_once_and_a_repeat_of_the_same_position_does_not()
    {
        await using var rig = new Rig();
        var camera = rig.Add("camera");

        await rig.ReportAsync("camera", "porch");
        await rig.DrainAsync();
        await rig.ReportAsync("camera", "door");
        await rig.DrainAsync();
        await rig.ReportAsync("camera", "door");
        await rig.DrainAsync();

        await rig.Ptz.Received(1).SignalAsync(camera.DeviceId, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Motion_repeats_while_the_grain_holds_it_and_ends_when_the_held_state_says_it_stopped()
    {
        await using var rig = new Rig();
        var camera = rig.Add("camera");
        var beats = 0;
        rig.Gate.OnHeartbeatAsync(default, default, default, default).ReturnsForAnyArgs(_ =>
        {
            Interlocked.Increment(ref beats);
            return Task.CompletedTask;
        });

        await rig.ReportAsync("camera", "porch", motion: true);
        await rig.DrainAsync();
        await Spin.UntilAsync(() => Volatile.Read(ref beats) == 1);

        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        await Spin.UntilAsync(() => Volatile.Read(ref beats) == 2);

        var held = rig.LiveStates.HeldState(camera.DeviceId, camera.SourceId)!;
        rig.LiveStates.Hold(camera.DeviceId, held with { TypedStateJson = """{"motion":false}""" });
        var readsBefore = rig.LiveStates.Reads.Count;
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        await Spin.UntilAsync(() => rig.LiveStates.Reads.Count > readsBefore);
        rig.Clock.Advance(CameraMotionReporting.RepeatEvery);
        await rig.Sink.DisposeAsync();

        Volatile.Read(ref beats).Should().Be(2);
    }

    private static string? Preset(string? typedStateJson)
    {
        using var document = System.Text.Json.JsonDocument.Parse(typedStateJson!);
        return document.RootElement.GetProperty("ptzPreset").GetString();
    }

    private sealed record SeededSource(Guid DeviceId, DeviceSource Entity, string ExternalId, string DeviceType)
    {
        public Guid SourceId => Entity.Id;
    }

    private sealed record Publish(Guid DeviceId, long Version);

    private sealed class Rig : IAsyncDisposable
    {
        private readonly ConcurrentDictionary<string, SeededSource> sources = new();
        private readonly ConcurrentDictionary<Guid, int> viewLoads = new();
        private readonly ConcurrentDictionary<Guid, int> silences = new();
        private readonly ConcurrentQueue<Publish> published = new();
        private readonly ConcurrentQueue<ContractSourceHealth> healthWrites = new();
        private readonly ConcurrentDictionary<Guid, bool> seededDevices = new();
        private readonly Guid instanceId = Guid.NewGuid();
        private readonly TestClock systemClock = new(T0);
        private readonly ServiceProvider provider;

        public Rig(IHistoryStore? history = null, Func<Exception>? measuringFails = null)
        {
            var database = Guid.NewGuid().ToString();
            Runtime.FindByExternalIdAsync(instanceId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => sources.TryGetValue(call.ArgAt<string>(1), out var found)
                    ? new PluginDeviceRuntimeResolution(found.DeviceId, found.SourceId, found.ExternalId, false, false)
                    : null);

            var services = new ServiceCollection();
            Reeve.Infrastructure.DependencyInjection.ServiceCollectionExtensions.AddDeviceModelGate(services);
            services.AddGateAnnouncementFakes();
            services.AddSingleton<ILiveDeviceStates>(LiveStates);
            services.AddSingleton<ISystemClock>(systemClock);
            services.AddSingleton<TelemetryLastValues>();
            if (history is not null)
            {
                services.AddSingleton(history);
            }

            services.AddHeldHistory();
            services.AddSingleton<SettableConfigView<UtilityMeterState>>();
            services.AddSingleton<IConfigView<UtilityMeterState>>(sp => sp.GetRequiredService<SettableConfigView<UtilityMeterState>>());
            services.AddTransient(sp => measuringFails is null
                ? ActivatorUtilities.CreateInstance<DeltaUsageMeterIndex>(sp)
                : throw measuringFails());
            services.AddSingleton(Runtime);
            services.AddSingleton(Notifier);
            services.AddSingleton(Gate);
            services.AddSingleton(Ptz);
            services.AddSingleton<IOptions<DeviceIngestOptions>>(Options.Create(new DeviceIngestOptions { BatchWindow = TimeSpan.Zero }));
            services.AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(database)
                .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
            var views = new DeviceIngestViewCache(
                (id, _) =>
                {
                    viewLoads.AddOrUpdate(id, 1, (_, count) => count + 1);
                    return seededDevices.ContainsKey(id) ? StoredViewOf(id) : Task.FromResult(ViewOf(id));
                },
                systemClock, new FakeDeviceView());
            services.AddSingleton(views);
            TypedFeed = new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>());
            services.AddSingleton<IActiveSourceSwitches>(scoped => new ActiveSourceSwitches(
                scoped.GetRequiredService<DeviceIngestViewCache>(), LiveStates, TypedFeed,
                new HelperGraphTestState().Graphs,
                new RecordingHelperRequests(), TestHelperMetrics.Create(), systemClock,
                Options.Create(new AutomationFreshnessOptions()), Options.Create(new TelemetryIngestOptions()),
                NullLogger<ActiveSourceSwitches>.Instance));
            provider = services.BuildServiceProvider();

            Runtime.RecordSourceHealthAsync(
                    Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<ContractSourceHealth>(), Arg.Any<DateTimeOffset?>(),
                    Arg.Any<Action<Func<CancellationToken, Task>>?>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    var health = call.ArgAt<ContractSourceHealth>(2);
                    healthWrites.Enqueue(health);
                    if (health == ContractSourceHealth.Offline && BeforeOfflineWrite is { } allowed)
                    {
                        await allowed.WaitAsync(Bound);
                    }

                    if (!seededDevices.ContainsKey(call.ArgAt<Guid>(0)))
                    {
                        return false;
                    }

                    await using var scope = provider.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
                    var device = await db.LogicalDevices.Include(found => found.Sources)
                        .SingleAsync(found => found.Id == call.ArgAt<Guid>(0));
                    var previousActiveSourceId = device.ActiveSourceId;
                    device.RecordSourceHealth(call.ArgAt<Guid>(1), (SourceHealth)health, T0);
                    await db.SaveChangesAsync();
                    views.Evict([device.Id], []);
                    return ActiveSourceSelection.Switched(previousActiveSourceId, device.ActiveSourceId);
                });

            TypedFeed.SubscribeCanonical((snapshot, _, stamp, _) =>
            {
                published.Enqueue(new Publish(snapshot.LogicalDeviceId, stamp.Version));
                return Task.CompletedTask;
            });
            Sink = new InfrastructureDeviceEventSink(
                instanceId,
                provider.GetRequiredService<IServiceScopeFactory>(),
                views,
                new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
                TypedFeed,
                new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
                systemClock,
                Substitute.For<ILogger<InfrastructureDeviceEventSink>>(),
                timeProvider: Clock);
        }

        public Task? BeforeOfflineWrite { get; set; }

        public TimerCountingTimeProvider Clock { get; } = new(T0);

        public FakeLiveDeviceStates LiveStates { get; } = new();

        public IPluginDeviceRuntimeService Runtime { get; } = Substitute.For<IPluginDeviceRuntimeService>();

        public IDeviceRealtimeNotifier Notifier { get; } = Substitute.For<IDeviceRealtimeNotifier>();

        public ICameraMotionGate Gate { get; } = Substitute.For<ICameraMotionGate>();

        public ICameraPtzQuietWindow Ptz { get; } = Substitute.For<ICameraPtzQuietWindow>();

        public InfrastructureTypedDeviceStateFeed TypedFeed { get; }

        public InfrastructureDeviceEventSink Sink { get; }

        public IReadOnlyList<Publish> Published => [.. published];

        public IReadOnlyList<ContractSourceHealth> HealthWrites => [.. healthWrites];

        public int ViewLoads(Guid deviceId) => viewLoads.GetValueOrDefault(deviceId);

        public int CallsFor(Guid deviceId) => LiveStates.ReportCalls.Count(call => call.LogicalDeviceId == deviceId);

        public SeededSource Add(string externalId, Guid? deviceId = null, string deviceType = DeviceTypes.Camera)
        {
            var source = new SeededSource(
                deviceId ?? Guid.NewGuid(), new DeviceSource(instanceId, externalId, deviceType, null, T0), externalId, deviceType);
            sources[externalId] = source;
            return source;
        }

        public void Move(string externalId, Guid toDevice) => sources[externalId] = sources[externalId] with { DeviceId = toDevice };

        public void Silence(Guid deviceId, int times)
        {
            silences[deviceId] = times;
            LiveStates.Answering = id =>
            {
                if (silences.GetValueOrDefault(id) <= 0) return Task.CompletedTask;
                silences[id]--;
                return Task.FromException(new TimeoutException("the grain does not answer"));
            };
        }

        public async Task SeedRowAsync(SeededSource seeded, SeededSource? backup = null)
        {
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var device = new LogicalDevice(seeded.DeviceId, seeded.DeviceType, seeded.ExternalId, null, seeded.Entity, T0);
            if (backup is not null)
            {
                device.AttachSource(backup.Entity, T0);
            }

            db.LogicalDevices.Add(device);
            foreach (var source in device.Sources)
            {
                device.RecordSourceHealth(source.Id, SourceHealth.Online, T0);
                db.DeviceCurrentStates.Add(new DeviceCurrentState(
                    source.Id, null, T0, T0,
                    System.Text.Json.JsonDocument.Parse(
                        System.Text.Json.JsonSerializer.Serialize(
                            State(source.ExternalId, "seeded", null), System.Text.Json.JsonSerializerOptions.Web))));
            }

            await db.SaveChangesAsync();
            seededDevices[seeded.DeviceId] = true;
            if (backup is not null)
            {
                LiveStates.Hold(seeded.DeviceId, new HeldSourceState(
                    backup.SourceId, null,
                    System.Text.Json.JsonSerializer.Serialize(
                        State(backup.ExternalId, "seeded", null), System.Text.Json.JsonSerializerOptions.Web),
                    T0, null, 0));
            }
        }

        public Task ReportAsync(string externalId, string preset, bool? motion = null) =>
            Sink.DeviceStateChangedAsync(externalId, State(externalId, preset, motion), rawVendorPayload: null, CancellationToken.None);

        public async Task BatchAsync(Func<Task[]> reports)
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Sink.BeforeProcessBatchAsync = async cancellationToken =>
            {
                Sink.BeforeProcessBatchAsync = null;
                entered.SetResult();
                await release.Task.WaitAsync(cancellationToken);
            };
            await Sink.DeviceStateChangedAsync("prime", "{}", CancellationToken.None);
            await entered.Task.WaitAsync(Bound);
            await Task.WhenAll(reports());
            release.SetResult();
        }

        public Task DrainAsync() => Spin.UntilAsync(() => Sink.PendingStateUpdateCount == 0, Bound);

        public async ValueTask DisposeAsync()
        {
            var stopped = Sink.DisposeAsync().AsTask();
            Clock.Advance(InfrastructureDeviceEventSink.EndingBound);
            await stopped;
            await provider.DisposeAsync();
        }

        private CameraDevice State(string externalId, string preset, bool? motion) =>
            new(Guid.NewGuid(), externalId, "Camera", Online: true, LastUpdateUtc: systemClock.UtcNow, Motion: motion, PtzPreset: preset);

        private async Task<DeviceIngestView?> StoredViewOf(Guid deviceId)
        {
            await using var scope = provider.CreateAsyncScope();
            return await DeviceIngestView.LoadAsync(
                scope.ServiceProvider.GetRequiredService<ReeveDbContext>(), deviceId, CancellationToken.None);
        }

        private DeviceIngestView? ViewOf(Guid deviceId)
        {
            var held = sources.Values.Where(source => source.DeviceId == deviceId)
                .OrderBy(source => source.ExternalId, StringComparer.Ordinal)
                .ToList();
            if (held.Count == 0) return null;
            var views = held
                .Select(source => new DeviceSourceFacts(source.SourceId, Guid.NewGuid(), source.ExternalId, source.DeviceType, SourceHealth.Online, 0, null))
                .ToList();
            return new DeviceIngestView
            {
                Id = deviceId,
                DeviceType = held[0].DeviceType,
                RetiredAtUtc = null,
                FreshnessTtlSecondsOverride = null,
                Sources = [.. views],
                ActiveSource = views[0],
                OutboundDescriptor = null,
            };
        }
    }
}
