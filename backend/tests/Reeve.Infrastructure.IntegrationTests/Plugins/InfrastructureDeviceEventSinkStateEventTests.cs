using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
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
using Reeve.PluginAuthoring.Building;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Tests.Cluster;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkStateEventTests
{
    public InfrastructureDeviceEventSinkStateEventTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static readonly DateTimeOffset At = new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);

    private static CapabilityAvailabilityDescriptor LightDescriptor() =>
        CanonicalAvailability.For(CanonicalContracts.DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.brightness", controllable: true)
            .OpenEnum("light.effect", controllable: true, options: null)
            .Build();

    [Fact]
    public async Task A_flip_writes_one_row_with_the_previous_and_new_value()
    {
        await using var h = await Harness.CreateAsync("Light", LightDescriptor());
        await h.ReportLightAsync(isOn: true, At);

        await h.ReportLightAsync(isOn: false, At.AddSeconds(5));

        var row = (await h.RowsAsync()).Should().ContainSingle().Subject;
        row.StateProperty.Should().Be("light.isOn");
        row.PreviousValue.Should().Be("true");
        row.NewValue.Should().Be("false");
        row.EventSource.Should().Be(Harness.PluginTypeId);
        row.LogicalDeviceId.Should().Be(h.DeviceId);
    }

    [Fact]
    public async Task A_repeated_value_writes_nothing()
    {
        await using var h = await Harness.CreateAsync("Light", LightDescriptor());
        await h.ReportLightAsync(isOn: true, At);

        await h.ReportLightAsync(isOn: true, At.AddSeconds(5));
        await h.ReportLightAsync(isOn: true, At.AddSeconds(10));

        (await h.RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_first_state_writes_nothing()
    {
        await using var h = await Harness.CreateAsync("Light", LightDescriptor());

        await h.ReportLightAsync(isOn: true, At, brightness: 37);

        (await h.RowsAsync()).Should().BeEmpty("there is no previous value to change from");
        h.Errors.Should().BeEmpty("a first state must not fail the batch it arrives in");
        (await h.BrightnessReadingsAsync()).Should().Equal(37d);
    }

    [Fact]
    public async Task A_change_of_a_number_alone_writes_nothing()
    {
        await using var h = await Harness.CreateAsync("Light", LightDescriptor());
        await h.ReportLightAsync(isOn: true, At, brightness: 10);

        await h.ReportLightAsync(isOn: true, At.AddSeconds(5), brightness: 90);

        (await h.RowsAsync()).Should().BeEmpty("a Number goes to telemetry, not to state events");
    }

    [Fact]
    public async Task A_reorder_the_database_rejects_as_older_writes_nothing()
    {
        await using var h = await Harness.CreateAsync("Light", LightDescriptor());
        await h.ReportLightAsync(isOn: true, At);
        await h.ReportLightAsync(isOn: false, At.AddSeconds(20));

        await h.ReportLightAsync(isOn: true, At.AddSeconds(5));

        (await h.RowsAsync()).Should().ContainSingle("only the accepted flip is a change");
    }

    [Fact]
    public async Task A_row_is_dated_by_the_device_when_its_time_is_plausible_and_by_the_receive_time_when_it_is_not()
    {
        await using var h = await Harness.CreateAsync("Light", LightDescriptor());
        await h.ReportLightAsync(isOn: true, At);

        await h.ReportLightAsync(isOn: false, At.AddSeconds(30));
        await h.ReportLightAsync(isOn: true, At.AddHours(3));

        (await h.RowsAsync()).Select(r => r.OccurredAtUtc).Should().Equal(At.AddSeconds(30), At);
    }

    [Fact]
    public async Task An_enum_change_writes_its_tokens()
    {
        var descriptor = CanonicalAvailability.For(CanonicalContracts.DeviceType.Climate).Enum("climate.mode", controllable: true, ["heat", "cool"]).Build();
        await using var h = await Harness.CreateAsync("Climate", descriptor);
        await h.ReportClimateAsync("heat", At);

        await h.ReportClimateAsync("cool", At.AddSeconds(5));

        var row = (await h.RowsAsync()).Should().ContainSingle().Subject;
        (row.StateProperty, row.PreviousValue, row.NewValue).Should().Be(("climate.mode", "heat", "cool"));
    }

    [Fact]
    public async Task An_open_enum_change_writes_its_tokens()
    {
        await using var h = await Harness.CreateAsync("Light", LightDescriptor());
        await h.ReportLightAsync(isOn: true, At, effect: "rainbow");

        await h.ReportLightAsync(isOn: true, At.AddSeconds(5), effect: "pulse");

        var row = (await h.RowsAsync()).Should().ContainSingle().Subject;
        (row.StateProperty, row.PreviousValue, row.NewValue).Should().Be(("light.effect", "rainbow", "pulse"));
    }

    [Fact]
    public async Task A_gang_that_flipped_is_written_under_its_gang_key_and_the_others_are_not()
    {
        var descriptor = CanonicalAvailability.For(CanonicalContracts.DeviceType.Outlet)
            .Channels("outlet.channels", controllable: true, [new ChannelDeclaration(0, null, "Left"), new ChannelDeclaration(1, null, "Right")])
            .Build();
        await using var h = await Harness.CreateAsync("Outlet", descriptor);
        await h.ReportOutletAsync(At, left: true, right: false);

        await h.ReportOutletAsync(At.AddSeconds(5), left: true, right: true);

        var row = (await h.RowsAsync()).Should().ContainSingle().Subject;
        (row.StateProperty, row.PreviousValue, row.NewValue).Should().Be(("outlet.channels[1].isOn", "false", "true"));
    }

    [Fact]
    public async Task A_value_the_previous_state_did_not_carry_writes_nothing()
    {
        await using var h = await Harness.CreateAsync("Light", LightDescriptor());
        await h.ReportLightAsync(isOn: true, At, effect: null);

        await h.ReportLightAsync(isOn: true, At.AddSeconds(5), effect: "rainbow");

        (await h.RowsAsync()).Should().BeEmpty("a value that appears is not a change from anything");
    }

    [Fact]
    public async Task A_value_over_the_column_drops_its_own_row_with_a_warning_and_keeps_the_batch()
    {
        await using var h = await Harness.CreateAsync("Light", LightDescriptor());
        await h.ReportLightAsync(isOn: true, At, effect: "a");

        await h.ReportLightAsync(isOn: false, At.AddSeconds(5), effect: new string('x', 600));
        await h.ReportLightAsync(isOn: true, At.AddSeconds(10), effect: new string('x', 600));

        (await h.RowsAsync()).Select(r => r.StateProperty).Should().Equal("light.isOn", "light.isOn");
        h.Warnings.Should().Contain(w => w.Contains("light.effect", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_report_from_a_source_that_is_not_the_active_one_writes_nothing()
    {
        await using var h = await Harness.CreateAsync("Light", LightDescriptor(), secondSource: true);
        await h.ReportLightAsync(isOn: true, At, source: Harness.PrimaryId);
        await h.ReportLightAsync(isOn: true, At, source: Harness.SecondaryId);

        await h.ReportLightAsync(isOn: false, At.AddSeconds(5), source: Harness.SecondaryId);
        (await h.RowsAsync()).Should().BeEmpty("the standby source does not speak for the device");

        await h.ReportLightAsync(isOn: false, At.AddSeconds(10), source: Harness.PrimaryId);
        (await h.RowsAsync()).Should().ContainSingle().Which.NewValue.Should().Be("false");
    }

    [Fact]
    public async Task A_camera_flip_still_signals_the_ptz_window_and_writes_its_row()
    {
        var descriptor = CanonicalAvailability.For(CanonicalContracts.DeviceType.Camera)
            .Number("camera.pan", controllable: true)
            .Toggle("camera.ptzMoving", controllable: false)
            .Build();
        await using var h = await Harness.CreateAsync(DeviceTypes.Camera, descriptor);
        await h.ReportCameraAsync(moving: false, At);

        await h.ReportCameraAsync(moving: true, At.AddSeconds(5));

        h.Signals.Should().Equal((h.DeviceId, At.AddSeconds(5)));
        var row = (await h.RowsAsync()).Should().ContainSingle().Subject;
        (row.StateProperty, row.PreviousValue, row.NewValue).Should().Be(("camera.ptzMoving", "false", "true"));
    }

    [Fact]
    public async Task A_report_that_waits_on_the_rows_lock_diffs_against_the_value_the_holder_committed()
    {
        await using var h = await Harness.CreateAsync("Light", LightDescriptor());
        await h.ReportLightAsync(isOn: true, At);
        var flippedAt = At.AddSeconds(5);

        await using var holder = new NpgsqlConnection(h.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync();
        await using (var update = new NpgsqlCommand(
            "UPDATE core.device_current_states SET typed_state_json = jsonb_set(typed_state_json, '{isOn}', 'false'::jsonb), source_observed_at_utc = @at " +
            "WHERE typed_state_json ? 'isOn' AND device_source_id IN (SELECT \"Id\" FROM core.device_sources WHERE \"LogicalDeviceId\" = @device)",
            holder, transaction))
        {
            update.Parameters.AddWithValue("at", flippedAt);
            update.Parameters.AddWithValue("device", h.DeviceId);
            (await update.ExecuteNonQueryAsync()).Should().Be(1, "the holder must lock the very row the sink upserts");
        }

        var pending = h.ReportLightAsync(isOn: false, At.AddSeconds(5));
        await h.WaitUntilBlockedOnCurrentStatesAsync();
        await transaction.CommitAsync();
        await pending;

        (await h.RowsAsync()).Should().BeEmpty("the waiting upsert replaced the holder's false with false, so nothing changed");
    }

    private sealed class WarningLog : ILogger<InfrastructureDeviceEventSink>
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ConcurrentQueue<string> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Messages.Enqueue(formatter(state, exception));
            }
            else if (logLevel >= LogLevel.Error)
            {
                Errors.Enqueue(formatter(state, exception) + exception);
            }
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        public const string PluginTypeId = "acme.state-events";
        public const string PrimaryId = "dev-primary";
        public const string SecondaryId = "dev-secondary";

        private readonly WarningLog warnings = new();
        private readonly ICameraPtzQuietWindow window = Substitute.For<ICameraPtzQuietWindow>();
        private readonly List<ServiceProvider> providers = [];
        private readonly List<InfrastructureDeviceEventSink> sinks = [];
        private ReeveDbContext db = null!;
        private string primaryExternalId = "dev-1";

        private Harness()
        {
        }

        public TestClock Clock { get; } = new(At);

        public Guid DeviceId { get; private set; }

        public string ConnectionString => db.Database.GetConnectionString()!;

        public IReadOnlyList<string> Warnings => [.. warnings.Messages];

        public IReadOnlyList<string> Errors => [.. warnings.Errors];

        public IReadOnlyList<(Guid Camera, DateTimeOffset At)> Signals => window.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ICameraPtzQuietWindow.SignalAsync) && call.GetArguments().Length == 3)
            .Select(call => ((Guid)call.GetArguments()[0]!, (DateTimeOffset)call.GetArguments()[1]!))
            .ToList();

        public static async Task<Harness> CreateAsync(
            string deviceType, CapabilityAvailabilityDescriptor descriptor, bool secondSource = false, int replicas = 1)
        {
            var harness = new Harness();
            await harness.InitialiseAsync(deviceType, descriptor, secondSource, replicas);
            return harness;
        }

        private async Task InitialiseAsync(string deviceType, CapabilityAvailabilityDescriptor descriptor, bool secondSource, int replicas)
        {
            db = await TestDbContextFactory.CreateAsync();
            var connectionString = db.Database.GetConnectionString()!;
            var instanceId = Guid.NewGuid();
            db.SeedPluginInstance(instanceId);
            DeviceId = Guid.NewGuid();
            primaryExternalId = secondSource ? PrimaryId : "dev-1";
            var device = LogicalDeviceTestBuilder.AddLogicalDevice(
                db, DeviceId, secondSource ? PrimaryId : "dev-1", "Device", deviceType, null, DeviceAvailability.Online, At, instanceId);
            if (secondSource)
            {
                var secondary = new DeviceSource(instanceId, SecondaryId, deviceType, "1.0", At);
                device.AttachSource(secondary, At);
                device.RecordSourceHealth(secondary.Id, SourceHealth.Online, At);
            }

            db.SaveChanges();

            for (var replica = 0; replica < replicas; replica++)
            {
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
                services.AddSingleton(window);
                TelemetryRedisTestSupport.RegisterStore(services, Clock);
                var provider = services.BuildServiceProvider();
                providers.Add(provider);
                sinks.Add(new InfrastructureDeviceEventSink(
                    instanceId,
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    provider.GetRequiredService<DeviceIngestViewCache>(),
                    new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
                    new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
                    new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
                    Clock,
                    warnings,
                    PluginTypeId));
            }

            await DeclareAsync(descriptor);
            if (secondSource)
            {
                await sinks[0].DeviceCapabilitiesChangedAsync(SecondaryId, descriptor, CancellationToken.None);
            }
        }

        public Task DeclareAsync(CapabilityAvailabilityDescriptor descriptor) =>
            sinks[0].DeviceCapabilitiesChangedAsync(PrimaryOrOnly(), descriptor, CancellationToken.None);

        private string PrimaryOrOnly() => primaryExternalId;

        public Task ReportLightAsync(bool isOn, DateTimeOffset observed, int brightness = 50, string? effect = null, string? source = null, int replica = 0) =>
            ReportAsync(source ?? PrimaryOrOnly(), replica, new CanonicalContracts.LightDevice(
                Guid.NewGuid(), source ?? PrimaryOrOnly(), "Lamp", Online: true, LastUpdateUtc: observed, IsOn: isOn, Brightness: brightness, Effect: effect));

        public Task ReportClimateAsync(string mode, DateTimeOffset observed) =>
            ReportAsync(PrimaryOrOnly(), 0, new CanonicalContracts.ClimateDevice(Guid.NewGuid(), PrimaryOrOnly(), "Heater", Online: true, LastUpdateUtc: observed, Mode: mode));

        public Task ReportOutletAsync(DateTimeOffset observed, bool left, bool right) =>
            ReportAsync(PrimaryOrOnly(), 0, new CanonicalContracts.OutletDevice(
                Guid.NewGuid(), PrimaryOrOnly(), "Plug", Online: true, LastUpdateUtc: observed,
                Channels: [new CanonicalContracts.OutletChannel(0, IsOn: left), new CanonicalContracts.OutletChannel(1, IsOn: right)]));

        public Task ReportCameraAsync(bool moving, DateTimeOffset observed) =>
            ReportAsync(PrimaryOrOnly(), 0, new CameraDevice(Guid.NewGuid(), PrimaryOrOnly(), "Camera", Online: true, LastUpdateUtc: observed, PtzMoving: moving));

        private async Task ReportAsync(string source, int replica, CanonicalDevice state)
        {
            Clock.UtcNow = At;
            await sinks[replica].DeviceStateChangedAsync(source, state, rawVendorPayload: null, CancellationToken.None);
            await sinks[replica].WaitForSinkFlushAsync();
        }

        public async Task WaitUntilBlockedOnCurrentStatesAsync()
        {
            await using var probe = new NpgsqlConnection(ConnectionString);
            await probe.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND query ILIKE '%device_current_states%' AND pid <> pg_backend_pid()", probe);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while ((long)(await command.ExecuteScalarAsync())! == 0)
            {
                DateTime.UtcNow.Should().BeBefore(deadline, "the sink's upsert must queue behind the held row lock");
                await Task.Delay(25);
            }
        }

        public async Task<List<double>> BrightnessReadingsAsync()
        {
            db.ChangeTracker.Clear();
            return await db.TelemetrySamples
                .Where(t => t.LogicalDeviceId == DeviceId && t.MetricName == "light.brightness" && t.NumericValue != null)
                .Select(t => t.NumericValue!.Value)
                .ToListAsync();
        }

        public async Task<List<DeviceStateEvent>> RowsAsync()
        {
            db.ChangeTracker.Clear();
            return await db.DeviceStateEvents.AsNoTracking()
                .Where(e => e.LogicalDeviceId == DeviceId)
                .OrderByDescending(e => e.OccurredAtUtc).ThenBy(e => e.StateProperty)
                .ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var sink in sinks) await sink.DisposeAsync();
            foreach (var provider in providers) await provider.DisposeAsync();
            if (db is not null) await db.DisposeAsync();
        }
    }
}
