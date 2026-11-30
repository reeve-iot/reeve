using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Cameras.Motion;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Tests.Cluster;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class CameraStateUpsertTests
{
    public CameraStateUpsertTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static readonly DateTimeOffset At = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static string Typed(DateTimeOffset observed, double? pan = null, double? tilt = null, int? zoom = null, string? preset = null, bool? moving = null) =>
        JsonSerializer.Serialize(
            new CameraDevice(Guid.NewGuid(), "cam", "Camera", Online: true, LastUpdateUtc: observed, Pan: pan, Tilt: tilt, Zoom: zoom, PtzPreset: preset, PtzMoving: moving),
            typeof(CameraDevice), Web);

    private static async Task<(ReeveDbContext Db, Guid SourceId, Guid DeviceId)> CameraAsync()
    {
        var db = await TestDbContextFactory.CreateAsync();
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, "cam", "Camera", DeviceTypes.Camera, null, DeviceAvailability.Online, At, instanceId);
        db.SaveChanges();
        return (db, device.Sources.Single().Id, deviceId);
    }

    private static async Task<CameraStateUpsertResult?> UpsertAsync(ReeveDbContext db, Guid sourceId, Guid deviceId, string? typedJson, DateTimeOffset? observed)
    {
        var rows = await db.Database.SqlQueryRaw<CameraStateUpsertResult>(
            InfrastructureDeviceEventSink.CurrentStateUpsertCameraSql,
            new Npgsql.NpgsqlParameter("device_source_id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = sourceId },
            new Npgsql.NpgsqlParameter("logical_device_id", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = deviceId },
            new Npgsql.NpgsqlParameter("raw_payload_json", NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = DBNull.Value },
            new Npgsql.NpgsqlParameter("typed_state_json", NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = (object?)typedJson ?? DBNull.Value },
            new Npgsql.NpgsqlParameter("captured_at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = At },
            new Npgsql.NpgsqlParameter("source_observed_at", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = (object?)observed ?? DBNull.Value }).ToListAsync();
        return rows.SingleOrDefault();
    }

    [Fact]
    public async Task The_first_write_replaces_nothing()
    {
        var (db, source, device) = await CameraAsync();
        await using var _ = db;

        var result = await UpsertAsync(db, source, device, Typed(At, pan: 10, tilt: 5, zoom: 20, preset: "home", moving: false), At);

        result.Should().NotBeNull();
        result!.StateVersion.Should().Be(1);
        result.Replaced.Should().Be(new CameraPtzMembers(null, null, null, null, null));
        result.OldHadState.Should().BeFalse("there was no row to replace");
    }

    [Fact]
    public async Task A_later_write_returns_every_ptz_member_of_the_row_it_replaced()
    {
        var (db, source, device) = await CameraAsync();
        await using var _ = db;
        await UpsertAsync(db, source, device, Typed(At, pan: 10.25, tilt: -5.5, zoom: 20, preset: "home", moving: true), At);

        var result = await UpsertAsync(db, source, device, Typed(At.AddSeconds(1), pan: 99, tilt: 99, zoom: 99, preset: "door", moving: false), At.AddSeconds(1));

        result!.StateVersion.Should().Be(2);
        result.Replaced.Should().Be(new CameraPtzMembers(10.25, -5.5, 20, "home", true));
        result.OldHadState.Should().BeTrue();
    }

    [Fact]
    public async Task A_member_the_replaced_row_did_not_carry_comes_back_absent()
    {
        var (db, source, device) = await CameraAsync();
        await using var _ = db;
        await UpsertAsync(db, source, device, Typed(At, pan: 10), At);

        var result = await UpsertAsync(db, source, device, Typed(At.AddSeconds(1), pan: 12, zoom: 30), At.AddSeconds(1));

        result!.Replaced.Should().Be(new CameraPtzMembers(10, null, null, null, null));
    }

    [Fact]
    public async Task A_write_the_database_rejects_as_older_returns_no_row()
    {
        var (db, source, device) = await CameraAsync();
        await using var _ = db;
        await UpsertAsync(db, source, device, Typed(At.AddSeconds(10), pan: 10), At.AddSeconds(10));

        var result = await UpsertAsync(db, source, device, Typed(At.AddSeconds(5), pan: 50), At.AddSeconds(5));

        result.Should().BeNull("the stored state is newer, so nothing was replaced");
    }

    [Fact]
    public async Task A_stored_member_of_another_json_type_reads_as_absent_instead_of_failing_the_write()
    {
        var (db, source, device) = await CameraAsync();
        await using var _ = db;
        await UpsertAsync(db, source, device, """{"pan":"left","tilt":5,"zoom":true,"ptzPreset":3,"ptzMoving":"yes"}""", At);

        var result = await UpsertAsync(db, source, device, Typed(At.AddSeconds(1), pan: 1), At.AddSeconds(1));

        result!.Replaced.Should().Be(new CameraPtzMembers(null, 5, null, null, null));
    }

    [Fact]
    public async Task A_replaced_row_without_typed_state_replaces_nothing()
    {
        var (db, source, device) = await CameraAsync();
        await using var _ = db;
        await UpsertAsync(db, source, device, typedJson: null, At);

        var result = await UpsertAsync(db, source, device, Typed(At.AddSeconds(1), pan: 1), At.AddSeconds(1));

        result!.StateVersion.Should().Be(2);
        result.Replaced.Should().Be(new CameraPtzMembers(null, null, null, null, null));
        result.OldHadState.Should().BeFalse("the replaced row stored no typed state");
    }
}

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkCameraPtzTests
{
    public InfrastructureDeviceEventSinkCameraPtzTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static readonly DateTimeOffset At = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);
    private const string Cam = "cam-ptz";

    [Fact]
    public async Task A_pan_of_five_degrees_opens_the_window_at_the_observed_time()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(pan: 10, observed: At);

        await h.ReportAsync(pan: 15, observed: At.AddSeconds(2));

        h.Signals.Should().Equal((h.CamId, At.AddSeconds(2)));
    }

    [Fact]
    public async Task A_jitter_of_a_third_of_a_degree_opens_nothing()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(pan: 10, observed: At);

        await h.ReportAsync(pan: 10.3, observed: At.AddSeconds(2));
        await h.ReportAsync(pan: 10.0, observed: At.AddSeconds(4));

        h.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_first_report_opens_nothing_whatever_the_position()
    {
        await using var h = await Harness.CreateAsync();

        await h.ReportAsync(pan: 170, observed: At);

        h.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_move_the_database_rejects_as_older_opens_nothing()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(pan: 10, observed: At.AddSeconds(10));

        await h.ReportAsync(pan: 90, observed: At.AddSeconds(5));

        h.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_that_declares_ptz_moving_signals_when_the_flag_changes_and_not_when_it_repeats()
    {
        await using var h = await Harness.CreateAsync(declaresPtzMoving: true);
        await h.ReportAsync(moving: false, observed: At);

        await h.ReportAsync(moving: true, observed: At.AddSeconds(1));
        await h.ReportAsync(moving: true, observed: At.AddSeconds(2));
        await h.ReportAsync(moving: true, observed: At.AddSeconds(3));

        h.Signals.Should().Equal((h.CamId, At.AddSeconds(1)));
    }

    [Fact]
    public async Task A_source_that_declares_ptz_moving_ignores_position_and_signals_when_the_flag_falls()
    {
        await using var h = await Harness.CreateAsync(declaresPtzMoving: true);
        await h.ReportAsync(pan: 10, moving: false, observed: At);
        await h.ReportAsync(pan: 90, moving: false, observed: At.AddSeconds(1));
        await h.ReportAsync(pan: 90, moving: true, observed: At.AddSeconds(2));

        await h.ReportAsync(pan: 20, moving: true, observed: At.AddSeconds(3));
        await h.ReportAsync(pan: 20, moving: false, observed: At.AddSeconds(4));

        h.Signals.Should().Equal((h.CamId, At.AddSeconds(2)), (h.CamId, At.AddSeconds(4)));
    }

    [Fact]
    public async Task A_first_report_of_a_declaring_source_that_is_already_moving_signals()
    {
        await using var h = await Harness.CreateAsync(declaresPtzMoving: true);

        await h.ReportAsync(pan: 10, moving: true, observed: At);

        h.Signals.Should().Equal((h.CamId, At));
    }

    [Fact]
    public async Task A_source_that_does_not_declare_ptz_moving_ignores_the_flag_even_when_it_reports_it()
    {
        await using var h = await Harness.CreateAsync(declaresPtzMoving: false);
        await h.ReportAsync(pan: 10, moving: false, observed: At);

        await h.ReportAsync(pan: 10, moving: true, observed: At.AddSeconds(1));

        h.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_declaring_source_is_judged_by_its_descriptor_not_by_the_update_carrying_the_flag()
    {
        await using var h = await Harness.CreateAsync(declaresPtzMoving: true);
        await h.ReportAsync(pan: 10, observed: At);

        await h.ReportAsync(pan: 90, observed: At.AddSeconds(1));

        h.Signals.Should().BeEmpty("it declares the flag, so only the flag speaks for it");
    }

    [Fact]
    public async Task A_preset_change_signals()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(preset: "home", observed: At);

        await h.ReportAsync(preset: "door", observed: At.AddSeconds(1));

        h.Signals.Should().Equal((h.CamId, At.AddSeconds(1)));
    }

    [Fact]
    public async Task A_preset_recalled_after_a_stored_state_without_one_signals()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(pan: 10, observed: At);

        await h.ReportAsync(pan: 10, preset: "home", observed: At.AddSeconds(1));

        h.Signals.Should().Equal((h.CamId, At.AddSeconds(1)));
    }

    [Fact]
    public async Task A_preset_on_the_first_stored_state_signals_nothing()
    {
        await using var h = await Harness.CreateAsync();

        await h.ReportAsync(preset: "home", observed: At);

        h.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_pan_that_jitters_across_the_wrap_point_opens_nothing()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(pan: 359.9, observed: At);

        await h.ReportAsync(pan: 0.1, observed: At.AddSeconds(1));
        await h.ReportAsync(pan: 359.9, observed: At.AddSeconds(2));

        h.Signals.Should().BeEmpty();
    }

    [Fact]
    public async Task A_moving_update_never_dates_the_window_later_than_now()
    {
        await using var h = await Harness.CreateAsync();
        await h.ReportAsync(pan: 10, observed: At);

        await h.ReportAsync(pan: 20, observed: At.AddMinutes(5));

        h.Signals.Should().ContainSingle().Which.Should().Be((h.CamId, At.AddMinutes(5)), "the sink hands the observed time over; the window itself caps it at now");
    }

    [Fact]
    public async Task A_window_that_cannot_be_written_does_not_lose_the_state_update()
    {
        await using var h = await Harness.CreateAsync(windowFails: true);
        await h.ReportAsync(pan: 10, observed: At);

        await h.ReportAsync(pan: 20, observed: At.AddSeconds(1));
        await h.ReportAsync(pan: 30, observed: At.AddSeconds(2));

        h.Signals.Should().HaveCount(2, "each accepted move still tried to signal");
        (await h.StoredPanAsync()).Should().Be(30);
    }

    [Fact]
    public async Task A_device_that_is_not_a_camera_uses_the_plain_path_and_signals_nothing()
    {
        await using var h = await Harness.CreateAsync(deviceType: DeviceTypes.Light);

        await h.ReportAsync(pan: 10, observed: At);
        await h.ReportAsync(pan: 90, observed: At.AddSeconds(1));

        h.Signals.Should().BeEmpty();
    }

    private sealed class RecordingWindow(bool fails) : ICameraPtzQuietWindow
    {
        public ConcurrentQueue<(Guid Camera, DateTimeOffset At)> Signals { get; } = new();

        public Task SignalAsync(Guid cameraId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("A state update carries the instant of the move.");

        public Task SignalAsync(Guid cameraId, DateTimeOffset signalAt, CancellationToken cancellationToken)
        {
            Signals.Enqueue((cameraId, signalAt));
            return fails ? Task.FromException(new InvalidOperationException("redis is down")) : Task.CompletedTask;
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly RecordingWindow window;
        private ReeveDbContext db = null!;
        private ServiceProvider provider = null!;

        private Harness(bool windowFails) => window = new RecordingWindow(windowFails);

        public TestClock Clock { get; } = new(At);

        public Guid CamId { get; private set; }

        public InfrastructureDeviceEventSink Sink { get; private set; } = null!;

        public IReadOnlyList<(Guid Camera, DateTimeOffset At)> Signals => [.. window.Signals];

        public static async Task<Harness> CreateAsync(bool declaresPtzMoving = false, bool windowFails = false, string deviceType = DeviceTypes.Camera)
        {
            var harness = new Harness(windowFails);
            await harness.InitialiseAsync(declaresPtzMoving, deviceType);
            return harness;
        }

        private async Task InitialiseAsync(bool declaresPtzMoving, string deviceType)
        {
            db = await TestDbContextFactory.CreateAsync();
            var connectionString = db.Database.GetConnectionString()!;
            var instanceId = Guid.NewGuid();
            db.SeedPluginInstance(instanceId);
            CamId = Guid.NewGuid();
            var device = LogicalDeviceTestBuilder.AddLogicalDevice(db, CamId, Cam, "Camera", deviceType, null, DeviceAvailability.Online, At, instanceId);
            db.SaveChanges();

            var declared = new List<CapabilityAvailability>
            {
                new("camera.pan", CapabilityKind.Number, Controllable: true, Label: "Pan"),
            };
            if (declaresPtzMoving)
            {
                declared.Add(new CapabilityAvailability("camera.ptzMoving", CapabilityKind.Toggle, Controllable: false, Label: "Moving"));
            }

            db.DeviceCurrentStates.Add(new DeviceCurrentState(
                device.Sources.Single().Id, rawPayloadJson: null, At, At,
                capabilityDescriptorJson: JsonSerializer.SerializeToDocument(
                    new CapabilityAvailabilityDescriptor(Reeve.Contracts.Devices.Canonical.DeviceType.Camera, declared), CapabilityDescriptorSerialization.Options)));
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
            services.AddSingleton<IDeviceHistorySweepSignal>(new DeviceHistorySweepSignal(TimeProvider.System, new FakeClusterBus()));
            services.AddSingleton(Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());
            services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
            services.AddSingleton(Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
            services.AddSingleton<ICameraPtzQuietWindow>(window);
            TelemetryRedisTestSupport.RegisterStore(services, Clock);
            provider = services.BuildServiceProvider();

            Sink = new InfrastructureDeviceEventSink(
                instanceId,
                provider.GetRequiredService<IServiceScopeFactory>(),
                provider.GetRequiredService<DeviceIngestViewCache>(),
                new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
                new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
                new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
                Clock,
                Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
        }

        public async Task ReportAsync(DateTimeOffset observed, double? pan = null, string? preset = null, bool? moving = null)
        {
            var state = new CameraDevice(Guid.NewGuid(), Cam, "Camera", Online: true, LastUpdateUtc: observed, Pan: pan, PtzPreset: preset, PtzMoving: moving);
            await Sink.DeviceStateChangedAsync(Cam, state, rawVendorPayload: null, CancellationToken.None);
            await Sink.WaitForSinkFlushAsync();
        }

        public async Task<double?> StoredPanAsync()
        {
            await using var other = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(db.Database.GetConnectionString()!).Options);
            var json = await other.Database.SqlQueryRaw<string>(
                "SELECT typed_state_json::text AS \"Value\" FROM core.device_current_states").ToListAsync();
            return json.Select(j => JsonDocument.Parse(j).RootElement)
                .Where(e => e.TryGetProperty("pan", out _))
                .Select(e => (double?)e.GetProperty("pan").GetDouble())
                .SingleOrDefault();
        }

        public async ValueTask DisposeAsync()
        {
            if (Sink is not null) await Sink.DisposeAsync();
            if (provider is not null) await provider.DisposeAsync();
            if (db is not null) await db.DisposeAsync();
        }
    }
}
