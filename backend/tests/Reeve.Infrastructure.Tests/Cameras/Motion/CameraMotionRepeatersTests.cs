using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Tests.Cluster;
using Xunit;

namespace Reeve.Infrastructure.Tests.Cameras.Motion;

public sealed class CameraMotionRepeatersTests
{
    private static readonly Guid InstanceId = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly Guid CameraA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid CameraB = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly DateTimeOffset Start = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private sealed record Beat(Guid DeviceId, string? DeviceType, DateTimeOffset? At);

    private sealed class WarningCounter : ILogger
    {
        private int _warnings;

        public int Warnings => Volatile.Read(ref _warnings);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Interlocked.Increment(ref _warnings);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly ConcurrentQueue<Beat> _beats = new();
        private readonly ConcurrentQueue<bool> _gateScopes = new();
        private readonly SemaphoreSlim _attempted = new(0);
        private readonly DeviceIngestViewCache _views;
        private int _lookups;
        private int _viewLoads;

        public FakeTimeProvider Time { get; } = new(Start);

        public AmbientContext Scopes { get; } = new();

        public IReadOnlyList<bool> GateCalledInsideScope => [.. _gateScopes];

        public WarningCounter Log { get; } = new();

        public CameraMotionRepeaters Repeaters { get; }

        public Guid? Current { get; set; } = CameraA;

        public bool StillMoves { get; set; } = true;

        public Reeve.Domain.Entities.SourceHealth Health { get; set; } = Reeve.Domain.Entities.SourceHealth.Online;

        public Exception? LookupFailure { get; set; }

        public Exception? GateFailure { get; set; }

        public Dictionary<Guid, string> DeviceTypes { get; } = new() { [CameraA] = Reeve.Contracts.DeviceTypes.Camera, [CameraB] = Reeve.Contracts.DeviceTypes.Camera };

        public int Lookups => Volatile.Read(ref _lookups);

        public int ViewLoads => Volatile.Read(ref _viewLoads);

        public IReadOnlyList<Beat> Beats => [.. _beats];

        public Harness()
        {
            var runtime = Substitute.For<IPluginDeviceRuntimeService>();
            runtime.FindByExternalIdAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var failure = LookupFailure;
                    Interlocked.Increment(ref _lookups);
                    call.ArgAt<Guid>(0).Should().Be(InstanceId);
                    if (failure is not null) throw failure;
                    return Task.FromResult(Current is { } id
                        ? new PluginDeviceRuntimeResolution(id, SourceRow(call.ArgAt<string>(1)), call.ArgAt<string>(1), false, false)
                        : null);
                });

            var gate = Substitute.For<ICameraMotionGate>();
            gate.OnHeartbeatAsync(Arg.Any<Guid>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var failure = GateFailure;
                    _gateScopes.Enqueue(Scopes.Entered);
                    _attempted.Release();
                    if (failure is not null) throw failure;
                    _beats.Enqueue(new Beat(call.ArgAt<Guid>(0), call.ArgAt<string?>(1), call.ArgAt<DateTimeOffset?>(2)));
                    return Task.CompletedTask;
                });

            var provider = Substitute.For<IServiceProvider>();
            provider.GetService(typeof(IPluginDeviceRuntimeService)).Returns(runtime);
            provider.GetService(typeof(ICameraMotionGate)).Returns(gate);
            var scope = Substitute.For<IServiceScope>();
            scope.ServiceProvider.Returns(provider);
            var scopes = Substitute.For<IServiceScopeFactory>();
            scopes.CreateScope().Returns(scope);

            _views = new DeviceIngestViewCache(
                (id, _) =>
                {
                    Interlocked.Increment(ref _viewLoads);
                    return Task.FromResult(DeviceTypes.TryGetValue(id, out var type)
                        ? new DeviceIngestView
                        {
                            Id = id,
                            DeviceType = type,
                            RetiredAtUtc = null,
                            FreshnessTtlSecondsOverride = null,
                            Sources = Current == id
                                ? [.. new[] { "cam", "cam-1", "cam-2", "cam-3" }.Select(name => new DeviceSourceFacts(SourceRow(name), Guid.NewGuid(), name, type, Health, 0, null))]
                                : [],
                            ActiveSource = null,
                            OutboundActiveDescriptor = null,
                        }
                        : null);
                },
                new TestClock(Start),
                new FakeClusterBus(),
                new DeviceIngestViewPending(),
                new FakeDeviceView());

            Repeaters = new CameraMotionRepeaters(InstanceId, scopes, _views, (_, _, _) => Task.FromResult(StillMoves), Time, Log);
        }

        public static Guid SourceRow(string externalId) =>
            new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(externalId)));

        public void MoveSource(Guid? to)
        {
            Current = to;
            _views.Invalidate([CameraA, CameraB]);
        }

        public void DeleteDevices()
        {
            DeviceTypes.Clear();
            _views.Invalidate([CameraA, CameraB]);
        }

        public async Task WaitForGateCallsAsync(int count = 1)
        {
            for (var i = 0; i < count; i++) await _attempted.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!condition())
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("The condition never held.");
                await Task.Yield();
            }
        }

        public Task StartAsync(string source = "cam", Guid? device = null, DateTimeOffset? observedAt = null) =>
            Repeaters.StartOrKeepAsync(
                source, device ?? CameraA, SourceRow(source), Reeve.Contracts.DeviceTypes.Camera, observedAt ?? Start, CancellationToken.None);

        public ValueTask DisposeAsync() => Repeaters.DisposeAsync();
    }

    [Fact]
    public async Task Starting_sends_one_heartbeat_now_stamped_with_the_updates_observed_time()
    {
        await using var h = new Harness();
        var observed = Start.AddSeconds(-1);

        await h.StartAsync(observedAt: observed);

        h.Beats.Should().ContainSingle().Which.Should().Be(new Beat(CameraA, DeviceTypes.Camera, observed));
        h.Repeaters.RunningCount.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_repeat_ends_when_another_replica_stored_that_the_motion_ended_or_the_source_went_offline(bool offline)
    {
        await using var h = new Harness();
        await h.StartAsync();
        h.StillMoves = offline;
        h.Health = offline ? Reeve.Domain.Entities.SourceHealth.Offline : Reeve.Domain.Entities.SourceHealth.Online;

        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await Harness.WaitUntilAsync(() => h.Repeaters.RunningCount == 0);

        h.Beats.Should().ContainSingle();
    }

    [Fact]
    public async Task A_repeater_started_inside_a_scope_ticks_outside_that_scope()
    {
        await using var h = new Harness();
        using (h.Scopes.Enter())
        {
            await h.StartAsync();
            h.Time.Advance(CameraMotionReporting.RepeatEvery);
            await h.WaitForGateCallsAsync(2);
        }

        h.GateCalledInsideScope.Should().Equal(true, false);
    }

    [Fact]
    public async Task Ticks_onto_a_camera_that_still_holds_the_source_read_the_cached_view_and_stamp_the_tick_time()
    {
        await using var h = new Harness();
        await h.StartAsync();

        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync(2);
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync();

        h.Lookups.Should().Be(0, "the source is looked up only when the device's view no longer lists it");
        h.ViewLoads.Should().Be(1);
        h.Beats.Select(b => b.At).Should().Equal(
            Start,
            Start + CameraMotionReporting.RepeatEvery,
            Start + CameraMotionReporting.RepeatEvery + CameraMotionReporting.RepeatEvery);
    }

    [Fact]
    public async Task A_repeated_true_update_keeps_the_one_repeater_and_does_not_double_the_ticks()
    {
        await using var h = new Harness();
        await h.StartAsync();
        await h.StartAsync(observedAt: Start.AddSeconds(1));

        h.Repeaters.RunningCount.Should().Be(1);
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync(3);
        await h.Repeaters.DisposeAsync();

        h.Beats.Should().HaveCount(3, "two heartbeats on the updates and one tick, never two ticks");
        h.ViewLoads.Should().Be(1);
    }

    [Fact]
    public async Task Each_source_has_its_own_repeater()
    {
        await using var h = new Harness();
        await h.StartAsync("cam-1");
        await h.StartAsync("cam-2");

        h.Repeaters.RunningCount.Should().Be(2);
        await h.Repeaters.StopAsync("cam-1");
        h.Repeaters.RunningCount.Should().Be(1);
    }

    [Fact]
    public async Task A_stopped_repeater_sends_nothing_more_and_stopping_twice_is_harmless()
    {
        await using var h = new Harness();
        await h.StartAsync();
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync(2);

        await h.Repeaters.StopAsync("cam");
        await h.Repeaters.StopAsync("cam");
        h.Time.Advance(CameraMotionReporting.RepeatEvery * 3);

        h.Beats.Should().HaveCount(2);
        h.ViewLoads.Should().Be(1);
        h.Repeaters.RunningCount.Should().Be(0);
    }

    [Fact]
    public async Task A_source_moved_to_another_device_beats_onto_the_new_device_with_its_type()
    {
        await using var h = new Harness();
        await h.StartAsync();

        h.MoveSource(CameraB);
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync(2);
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync();

        h.Beats.Skip(1).Should().Equal(
            new Beat(CameraB, DeviceTypes.Camera, Start + CameraMotionReporting.RepeatEvery),
            new Beat(CameraB, DeviceTypes.Camera, Start + CameraMotionReporting.RepeatEvery + CameraMotionReporting.RepeatEvery));
        h.Lookups.Should().Be(1, "the new device's view lists the source, so the next tick needs no lookup");
    }

    [Fact]
    public async Task A_source_moved_onto_a_device_that_is_not_a_camera_ends_its_repeater_without_a_beat()
    {
        await using var h = new Harness();
        h.DeviceTypes[CameraB] = DeviceTypes.Switch;
        await h.StartAsync();

        h.MoveSource(CameraB);
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await Harness.WaitUntilAsync(() => h.Repeaters.RunningCount == 0);
        h.Time.Advance(CameraMotionReporting.RepeatEvery * 3);

        h.Beats.Should().ContainSingle("only the start's heartbeat");
        h.Lookups.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_that_is_gone_ends_its_repeater(bool deviceDeletedButSourceRowRemains)
    {
        await using var h = new Harness();
        await h.StartAsync();

        if (deviceDeletedButSourceRowRemains) h.DeleteDevices();
        else h.MoveSource(null);
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await Harness.WaitUntilAsync(() => h.Repeaters.RunningCount == 0);
        h.Time.Advance(CameraMotionReporting.RepeatEvery * 3);

        h.Beats.Should().ContainSingle("only the start's heartbeat; the gone source got none");
        h.Lookups.Should().Be(1);
    }

    [Fact]
    public async Task A_failing_lookup_or_gate_costs_one_repeat_and_the_repeater_carries_on()
    {
        await using var h = new Harness();
        await h.StartAsync();

        h.LookupFailure = new InvalidOperationException("database down");
        h.MoveSource(CameraB);
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await Harness.WaitUntilAsync(() => h.Lookups == 1);
        h.LookupFailure = null;
        h.GateFailure = new InvalidOperationException("store down");
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync(2);
        h.GateFailure = null;
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync();

        h.Beats.Should().HaveCount(2, "the start and the third repeat");
        h.Repeaters.RunningCount.Should().Be(1);
    }

    [Fact]
    public async Task A_run_of_failures_logs_once_and_the_next_run_logs_again()
    {
        await using var h = new Harness();
        await h.StartAsync();
        h.GateFailure = new InvalidOperationException("store down");

        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync(2);
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync();
        h.GateFailure = null;
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync();
        h.GateFailure = new InvalidOperationException("store down again");
        h.Time.Advance(CameraMotionReporting.RepeatEvery);
        await h.WaitForGateCallsAsync();
        await h.Repeaters.DisposeAsync();

        h.Log.Warnings.Should().Be(2, "one for each run of failures, not one per repeat");
    }

    [Fact]
    public async Task A_failing_first_heartbeat_does_not_throw_and_the_repeater_still_runs()
    {
        await using var h = new Harness();
        h.GateFailure = new InvalidOperationException("store down");

        var start = () => h.StartAsync();

        await start.Should().NotThrowAsync();
        h.Repeaters.RunningCount.Should().Be(1);
    }

    [Fact]
    public async Task Disposing_ends_every_repeater_and_nothing_starts_afterwards()
    {
        var h = new Harness();
        await h.StartAsync("cam-1");
        await h.StartAsync("cam-2");
        h.Beats.Should().HaveCount(2);

        await h.DisposeAsync();
        h.Time.Advance(CameraMotionReporting.RepeatEvery * 3);
        await h.StartAsync("cam-3");

        h.Beats.Should().HaveCount(2);
        h.Lookups.Should().Be(0);
        h.Repeaters.RunningCount.Should().Be(0);
    }
}
