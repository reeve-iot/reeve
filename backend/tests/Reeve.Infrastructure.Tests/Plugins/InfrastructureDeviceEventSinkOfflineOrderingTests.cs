using System.Data;
using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Tests.Cluster;
using Reeve.Tests.Shared;
using Xunit;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class InfrastructureDeviceEventSinkOfflineOrderingTests
{
    private const string Cam = "cam-1";
    private const string CamAlias = "zigbee2mqtt/cam-1";
    private static readonly DateTimeOffset T0 = new(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task An_update_captured_before_the_offline_report_neither_marks_the_source_online_nor_starts_a_heartbeat()
    {
        await using var h = new Harness();
        h.HoldBatches();
        await h.ReportAsync(Cam, motion: true);

        h.Clock.UtcNow = T0.AddSeconds(1);
        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: false, CancellationToken.None);
        await h.ReleaseAsync();

        await h.Runtime.DidNotReceive().RecordSourceHealthAsync(
            h.LogicalDeviceId, h.SourceId, ContractSourceHealth.Online, Arg.Any<DateTimeOffset?>(), Arg.Any<Action<Func<CancellationToken, Task>>?>(), Arg.Any<CancellationToken>());
        h.Heartbeats.Should().Be(0);
        h.StoredHealth.Should().Be(ContractSourceHealth.Offline);
    }

    [Fact]
    public async Task An_update_captured_after_the_offline_report_marks_the_source_online_and_restarts_the_heartbeat()
    {
        await using var h = new Harness();
        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: false, CancellationToken.None);

        h.Clock.UtcNow = T0.AddSeconds(1);
        await h.ReportAsync(Cam, motion: true);
        await h.DrainAsync();

        h.StoredHealth.Should().Be(ContractSourceHealth.Online);
        h.Heartbeats.Should().Be(1);
    }

    [Fact]
    public async Task The_online_report_that_follows_does_not_revive_an_update_captured_before_the_offline_one()
    {
        await using var h = new Harness();
        h.HoldBatches();
        await h.ReportAsync(Cam, motion: true);

        h.Clock.UtcNow = T0.AddSeconds(1);
        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: false, CancellationToken.None);
        h.Clock.UtcNow = T0.AddSeconds(2);
        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: true, CancellationToken.None);
        await h.ReleaseAsync();

        h.Heartbeats.Should().Be(0, "the source went offline after this update was captured, and coming back says nothing about its motion");
    }

    [Fact]
    public async Task An_update_captured_before_an_offline_report_made_under_the_alias_is_ordered_against_it_too()
    {
        await using var h = new Harness();
        h.Sink.CacheLogicalSource(Cam, h.Resolution, CamAlias);
        h.HoldBatches();
        await h.ReportAsync(Cam, motion: true);

        h.Clock.UtcNow = T0.AddSeconds(1);
        await h.Sink.DeviceAvailabilityChangedAsync(CamAlias, online: false, CancellationToken.None);
        await h.ReleaseAsync();

        h.Heartbeats.Should().Be(0);
        h.StoredHealth.Should().Be(ContractSourceHealth.Offline);
    }

    [Fact]
    public async Task An_offline_report_for_one_source_leaves_the_updates_of_another_alone()
    {
        await using var h = new Harness();
        h.HoldBatches();
        await h.ReportAsync(Cam, motion: true);

        h.Clock.UtcNow = T0.AddSeconds(1);
        await h.Sink.DeviceAvailabilityChangedAsync("some-other-source", online: false, CancellationToken.None);
        await h.ReleaseAsync();

        h.Heartbeats.Should().Be(1);
    }

    [Fact]
    public async Task An_update_reported_under_the_alias_is_ordered_against_an_offline_report_made_under_the_stored_id()
    {
        await using var h = new Harness();
        h.Sink.CacheLogicalSource(Cam, h.Resolution, CamAlias);
        h.HoldBatches();
        await h.ReportAsync(CamAlias, motion: true);

        h.Clock.UtcNow = T0.AddSeconds(1);
        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: false, CancellationToken.None);
        await h.ReleaseAsync();

        h.Heartbeats.Should().Be(0);
    }

    [Fact]
    public async Task An_update_captured_at_the_very_instant_of_the_offline_report_is_taken_as_the_newer()
    {
        await using var h = new Harness();
        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: false, CancellationToken.None);

        await h.ReportAsync(Cam, motion: true);
        await h.DrainAsync();

        h.StoredHealth.Should().Be(ContractSourceHealth.Online);
        h.Heartbeats.Should().Be(1);
    }

    [Fact]
    public async Task A_late_arriving_older_offline_report_does_not_move_the_offline_instant_back()
    {
        await using var h = new Harness();
        h.HoldBatches();
        h.Clock.UtcNow = T0.AddSeconds(3);
        await h.ReportAsync(Cam, motion: true);

        h.Clock.UtcNow = T0.AddSeconds(5);
        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: false, CancellationToken.None);
        h.Clock.UtcNow = T0.AddSeconds(1);
        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: false, CancellationToken.None);
        await h.ReleaseAsync();

        h.Heartbeats.Should().Be(0, "the later of the two offline reports is the one the update predates");
    }

    [Fact]
    public async Task An_offline_report_for_an_id_the_sink_does_not_own_is_not_remembered()
    {
        await using var h = new Harness();

        await h.Sink.DeviceAvailabilityChangedAsync("ble-aa:bb:cc:dd:ee:01", online: false, CancellationToken.None);
        await h.Sink.DeviceAvailabilityChangedAsync("ble-aa:bb:cc:dd:ee:02", online: false, CancellationToken.None);
        h.Sink.OfflineReportCount.Should().Be(0);

        await h.Sink.DeviceAvailabilityChangedAsync(Cam, online: false, CancellationToken.None);
        h.Sink.OfflineReportCount.Should().Be(1);
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ServiceProvider _provider;
        private readonly ICameraMotionGate _gate = Substitute.For<ICameraMotionGate>();
        private ContractSourceHealth _storedHealth = ContractSourceHealth.Online;
        private DeviceIngestViewCache _views = null!;

        public Harness()
        {
            var instanceId = Guid.NewGuid();
            Clock = new TestClock(T0);
            Runtime = Substitute.For<IPluginDeviceRuntimeService>();
            Runtime.FindByExternalIdAsync(instanceId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => call.ArgAt<string>(1) == Cam ? Resolution : null);
            Runtime.RecordSourceHealthAsync(
                    LogicalDeviceId, SourceId, Arg.Any<ContractSourceHealth>(), Arg.Any<DateTimeOffset?>(), Arg.Any<Action<Func<CancellationToken, Task>>?>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    _storedHealth = call.ArgAt<ContractSourceHealth>(2);
                    _views.Invalidate([LogicalDeviceId]);
                    return Task.CompletedTask;
                });

            var services = new ServiceCollection();
            Reeve.Infrastructure.DependencyInjection.ServiceCollectionExtensions.AddDeviceModelGate(services);
            services.AddGateAnnouncementFakes();
            services.AddSingleton<Reeve.Infrastructure.Devices.Grains.ILiveDeviceStates>(new Reeve.Tests.Shared.FakeLiveDeviceStates());
            services.AddSingleton<ISystemClock>(Clock);
            services.AddSingleton<TelemetryLastValues>();
            services.AddSingleton(Runtime);
            services.AddSingleton(Substitute.For<IDeviceRealtimeNotifier>());
            services.AddSingleton(_gate);
            services.AddSingleton(Substitute.For<ICameraPtzQuietWindow>());
            services.AddDbContext<ReeveDbContext>(options => options
                .UseNpgsql("Host=localhost;Database=unused;Username=unused;Password=unused")
                .AddInterceptors(new ConnectionOpenInterceptor(), new CameraUpsertInterceptor()));
            _views = new DeviceIngestViewCache(
                (_, _) => Task.FromResult<DeviceIngestView?>(CameraView()),
                Clock,
                new FakeClusterBus(),
                new DeviceIngestViewPending(),
                new FakeDeviceView());
            services.AddSingleton(_views);
            _provider = services.BuildServiceProvider();

            Sink = new InfrastructureDeviceEventSink(
                instanceId,
                _provider.GetRequiredService<IServiceScopeFactory>(),
                _views,
                new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
                new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
                new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
                Clock,
                Log,
                timeProvider: new FakeTimeProvider(T0));
        }

        public TestClock Clock { get; }

        public FailureLog Log { get; } = new();

        public IPluginDeviceRuntimeService Runtime { get; }

        public InfrastructureDeviceEventSink Sink { get; }

        public Guid LogicalDeviceId { get; } = Guid.NewGuid();

        public Guid SourceId { get; } = Guid.NewGuid();

        public PluginDeviceRuntimeResolution Resolution => new(LogicalDeviceId, SourceId, Cam, false, false);

        public ContractSourceHealth StoredHealth => _storedHealth;

        public int Heartbeats => _gate.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(ICameraMotionGate.OnHeartbeatAsync));

        public void HoldBatches() => Sink.BeforeProcessBatchAsync = _ => _release.Task;

        public Task ReportAsync(string source, bool motion) => Sink.DeviceStateChangedAsync(
            source, new CameraDevice(Guid.NewGuid(), source, "Camera", Online: true, LastUpdateUtc: Clock.UtcNow, Motion: motion), rawVendorPayload: null, CancellationToken.None);

        public async Task ReleaseAsync()
        {
            _release.TrySetResult();
            await DrainAsync();
        }

        public async Task DrainAsync()
        {
            try { await Spin.UntilAsync(() => Sink.PendingStateUpdateCount == 0, TimeSpan.FromSeconds(30)); }
            catch (TimeoutException) { throw new TimeoutException($"The sink never drained its queue: {Log.Failures}"); }
        }

        public async ValueTask DisposeAsync()
        {
            _release.TrySetResult();
            await Sink.DisposeAsync();
            await _provider.DisposeAsync();
        }

        private DeviceIngestView CameraView()
        {
            var source = new DeviceIngestSource(SourceId, Cam, (Reeve.Domain.Entities.SourceHealth)_storedHealth, 0, null);
            return new DeviceIngestView
            {
                Id = LogicalDeviceId,
                DeviceType = DeviceTypes.Camera,
                FreshnessTtlSecondsOverride = null,
                Sources = [source],
                ActiveSource = source,
                OutboundActiveDescriptor = null,
            };
        }
    }

    private sealed class FailureLog : ILogger<InfrastructureDeviceEventSink>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _failures = new();

        public string Failures => string.Join(" | ", _failures);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) _failures.Enqueue($"{formatter(state, exception)} {exception}");
        }
    }

    private sealed class CameraUpsertInterceptor : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var table = new DataTable();
            if (command.CommandText.Contains("INSERT INTO core.device_current_states", StringComparison.Ordinal))
            {
                table.Columns.Add("StateVersion", typeof(long));
                table.Columns.Add("OldTypedStateJson", typeof(string));
                table.Columns.Add("OldPan", typeof(double));
                table.Columns.Add("OldTilt", typeof(double));
                table.Columns.Add("OldZoom", typeof(double));
                table.Columns.Add("OldPtzPreset", typeof(string));
                table.Columns.Add("OldPtzMoving", typeof(bool));
                table.Columns.Add("OldHadState", typeof(bool));
                table.Rows.Add(1L, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, false);
            }
            else
            {
                table.Columns.Add("empty", typeof(bool));
            }

            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }
    }

    private sealed class ConnectionOpenInterceptor : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }
}
