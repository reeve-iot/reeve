using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkPerSourceStateTests
{
    public InfrastructureDeviceEventSinkPerSourceStateTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    [Fact]
    public async Task TwoSources_persist_distinct_rows_and_CurrentState_follows_the_active_source()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 8, 0, 0, TimeSpan.Zero));
        var provider = CreateProvider(db, clock);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var (deviceId, _, _) = SeedTwoSourceDevice(db, instanceId, "Switch", "src-primary", "src-secondary", clock.UtcNow);

        await using var sink = CreateSink(provider, instanceId, clock);

        await sink.DeviceStateChangedAsync("src-primary", """{"state":"ON"}""", CancellationToken.None);
        await sink.DeviceStateChangedAsync("src-secondary", """{"state":"OFF"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        db.ChangeTracker.Clear();
        var device = await LoadDeviceWithSourcesAsync(db, deviceId);
        var primary = device.Sources.Single(s => s.ExternalId == "src-primary");
        var secondary = device.Sources.Single(s => s.ExternalId == "src-secondary");

        primary.CurrentState.Should().NotBeNull("the primary source must persist its own state row");
        secondary.CurrentState.Should().NotBeNull("the secondary source must persist its own state row — not be overwritten by the primary");
        primary.CurrentState!.RawPayloadJson!.RootElement.GetProperty("state").GetString().Should().Be("ON");
        secondary.CurrentState!.RawPayloadJson!.RootElement.GetProperty("state").GetString().Should().Be("OFF");
        (await db.DeviceCurrentStates.CountAsync()).Should().Be(2, "two sources keep two distinct state rows");

        device.ActiveSourceId.Should().Be(primary.Id);
        device.CurrentState.Should().NotBeNull();
        device.CurrentState!.RawPayloadJson!.RootElement.GetProperty("state").GetString().Should().Be("ON");

        var runtimeService = provider.GetRequiredService<IServiceScopeFactory>();
        using (var scope = runtimeService.CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();
            await rt.RecordSourceHealthAsync(deviceId, primary.Id, Reeve.Contracts.Devices.SourceHealth.Offline, clock.UtcNow.AddMinutes(1));
        }

        db.ChangeTracker.Clear();
        var afterFailover = await LoadDeviceWithSourcesAsync(db, deviceId);
        var primaryAfter = afterFailover.Sources.Single(s => s.ExternalId == "src-primary");
        var secondaryAfter = afterFailover.Sources.Single(s => s.ExternalId == "src-secondary");

        afterFailover.ActiveSourceId.Should().Be(secondaryAfter.Id, "the offline primary must yield the active role to the secondary");
        afterFailover.CurrentState!.RawPayloadJson!.RootElement.GetProperty("state").GetString().Should().Be("OFF",
            "after failover the active source is the secondary, so CurrentState surfaces ITS state");
        primaryAfter.CurrentState!.RawPayloadJson!.RootElement.GetProperty("state").GetString().Should().Be("ON",
            "the primary's row must be RETAINED through the failover — never overwritten by the other source");
        (await db.DeviceCurrentStates.CountAsync()).Should().Be(2, "failover does not delete or collapse the retained rows");
    }

    [Fact]
    public async Task TwoSources_reporting_the_same_metric_value_both_produce_telemetry_samples()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 9, 0, 0, TimeSpan.Zero));
        var provider = CreateProvider(db, clock);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var (deviceId, _, _) = SeedTwoSourceDevice(db, instanceId, "Sensor", "sensor-a", "sensor-b", clock.UtcNow);

        await using var sink = CreateSink(provider, instanceId, clock);

        await sink.DeviceStateChangedAsync("sensor-a", """{"temperature":21.5}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        await sink.DeviceStateChangedAsync("sensor-b", """{"temperature":21.5}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var temperatureSamples = await db.TelemetrySamples
            .Where(s => s.LogicalDeviceId == deviceId && s.MetricName == "temperature")
            .ToListAsync();

        temperatureSamples.Should().HaveCount(2,
            "two sources reporting the same metric value must each produce a sample — the per-source dedup key " +
            "(DeviceSourceId, Metric) prevents one source from suppressing the other");
        temperatureSamples.Should().NotBeEmpty().And.OnlyContain(s => s.NumericValue == 21.5);
    }

    [Fact]
    public async Task SingleSource_telemetry_dedup_still_suppresses_repeated_identical_values()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 10, 0, 0, TimeSpan.Zero));
        var provider = CreateProvider(db, clock);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "single-sensor", "Single Sensor", "Sensor", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock);

        await sink.DeviceStateChangedAsync("single-sensor", """{"temperature":18.0}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        await sink.DeviceStateChangedAsync("single-sensor", """{"temperature":18.0}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var temperatureSamples = await db.TelemetrySamples
            .Where(s => s.LogicalDeviceId == deviceId && s.MetricName == "temperature")
            .ToListAsync();

        temperatureSamples.Should().ContainSingle(
            "a single source re-reporting the same value at a later time is still deduped — only the first sample " +
            "is written (single-source dedup behaviour is unchanged by the per-source key move)");
    }

    [Fact]
    public async Task A_report_from_the_inactive_source_reaches_no_typed_state_subscriber()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 11, 0, 0, TimeSpan.Zero));
        var provider = CreateProvider(db, clock);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var (deviceId, _, secondarySourceId) = SeedTwoSourceDevice(db, instanceId, "Light", "light-primary", "light-secondary", clock.UtcNow);

        var typedFeed = new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>());
        var plain = new ConcurrentQueue<Guid>();
        var canonicalBrightness = new ConcurrentQueue<double?>();
        typedFeed.Subscribe((s, _) =>
        {
            plain.Enqueue(s.LogicalDeviceId);
            return Task.CompletedTask;
        });
        typedFeed.SubscribeCanonical((s, map, _, _) =>
        {
            canonicalBrightness.Enqueue(map["light.brightness"]?.Number);
            return Task.CompletedTask;
        });

        await using var sink = CreateSink(provider, instanceId, clock, typedFeed);
        var descriptor = CanonicalAvailability.For(CanonicalContracts.DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.brightness", controllable: true)
            .Build();
        await sink.DeviceCapabilitiesChangedAsync("light-primary", descriptor, CancellationToken.None);
        await sink.DeviceCapabilitiesChangedAsync("light-secondary", descriptor, CancellationToken.None);

        await sink.DeviceStateChangedAsync("light-primary", Light("light-primary", brightness: 10, clock.UtcNow), "{}", CancellationToken.None);
        await sink.DeviceStateChangedAsync("light-secondary", Light("light-secondary", brightness: 90, clock.UtcNow), "{}", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        db.ChangeTracker.Clear();
        var stored = await LoadDeviceWithSourcesAsync(db, deviceId);
        stored.Sources.Single(source => source.Id == secondarySourceId).CurrentState.Should().NotBeNull(
            "the inactive source's report was ingested and stored as that source's own state");
        plain.Should().ContainSingle("only the active source speaks for the device on the typed-state feed");
        canonicalBrightness.Should().Equal([10d], "the inactive source's values are not the device's state");
    }

    [Fact]
    public async Task A_report_from_the_inactive_source_wakes_no_property_wait_and_one_from_the_active_source_does()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 3, 12, 0, 0, TimeSpan.Zero));
        var provider = CreateProvider(db, clock);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var (deviceId, _, _) = SeedTwoSourceDevice(db, instanceId, "Light", "light-primary", "light-secondary", clock.UtcNow);

        var parked = new WorkflowParkedWait(Guid.NewGuid(), Guid.NewGuid(), WorkflowSuspensionKind.Predicate,
            new HashSet<string>(StringComparer.Ordinal)
            {
                WorkflowDependencyKeys.PredicatePrefix + deviceId.ToString("D"),
                WorkflowDependencyKeys.PredicatePrefix + deviceId.ToString("D") + "/light.brightness"
            },
            clock.UtcNow);
        var wakeSource = new ReeveWorkflowWakeSource(new ParkedOnKeys(parked), NullLogger<ReeveWorkflowWakeSource>.Instance);
        var wakes = new ConcurrentQueue<WorkflowSuspensionWake>();
        using var subscription = wakeSource.Subscribe((wake, _) =>
        {
            wakes.Enqueue(wake);
            return Task.CompletedTask;
        });
        var typedFeed = new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>());
        var predicateFeed = new ReeveWorkflowPredicateWakeFeed(
            typedFeed, wakeSource, Reeve.Tests.Shared.TestTriggerSync.EveryDeviceVisible, NullLogger<ReeveWorkflowPredicateWakeFeed>.Instance);
        await predicateFeed.StartAsync(CancellationToken.None);

        await using var sink = CreateSink(provider, instanceId, clock, typedFeed);
        var descriptor = CanonicalAvailability.For(CanonicalContracts.DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.brightness", controllable: true)
            .Build();
        await sink.DeviceCapabilitiesChangedAsync("light-primary", descriptor, CancellationToken.None);
        await sink.DeviceCapabilitiesChangedAsync("light-secondary", descriptor, CancellationToken.None);

        await sink.DeviceStateChangedAsync("light-secondary", Light("light-secondary", brightness: 90, clock.UtcNow), "{}", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        wakes.Should().BeEmpty("the standby source's value is not the device's state");

        await sink.DeviceStateChangedAsync("light-primary", Light("light-primary", brightness: 10, clock.UtcNow), "{}", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        var wake = wakes.Should().ContainSingle().Subject;
        wake.SuspensionId.Should().Be(parked.SuspensionId);
        wake.Reason.Should().Be(WorkflowSuspensionWakeReasons.Poll);
        wake.Variables.Should().ContainKey("value").WhoseValue.Should().Be(10d);

        await predicateFeed.StopAsync(CancellationToken.None);
    }

    private sealed class ParkedOnKeys(params WorkflowParkedWait[] rows) : IWorkflowSuspensionResumeStore
    {
        public Task<WorkflowParkedWaitScan> ScanParkedWaitsByDependencyKeyAsync(
            string dependencyKey, WorkflowSuspensionScanCursor after, int limit, CancellationToken cancellationToken) =>
            Task.FromResult(new WorkflowParkedWaitScan(
                rows.Where(row => row.DependencyKeys.Contains(dependencyKey)).ToArray(), WorkflowSuspensionScanCursor.Start));

        public Task<WorkflowParkedWaitScan> ScanParkedWaitsAsync(
            WorkflowSuspensionScanCursor after, int limit, IReadOnlyCollection<WorkflowSuspensionKind>? kinds,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<WorkflowSuspensionScan> ScanAsync(int afterPosition, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ResumeContext?> TryResolveAsync(
            Guid suspensionId, WorkflowSuspensionStatus status, string outcomeJson, DateTimeOffset resolvedAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> ReleaseAsync(
            Guid suspensionId, WorkflowSuspensionStatus takenAs, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private static (Guid deviceId, Guid primarySourceId, Guid secondarySourceId) SeedTwoSourceDevice(
        ReeveDbContext db, Guid instanceId, string deviceType, string primaryExternalId, string secondaryExternalId, DateTimeOffset now)
    {
        var deviceId = Guid.NewGuid();
        var device = LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, primaryExternalId, $"{deviceType} Device", deviceType, null, DeviceAvailability.Online, now, instanceId);

        var secondarySource = new DeviceSource(instanceId, secondaryExternalId, deviceType, "1.0", now);
        device.AttachSource(secondarySource, now);
        device.RecordSourceHealth(secondarySource.Id, SourceHealth.Online, now);

        db.SaveChanges();

        var primarySource = device.Sources.Single(s => s.ExternalId == primaryExternalId);
        return (deviceId, primarySource.Id, secondarySource.Id);
    }

    private static async Task<LogicalDevice> LoadDeviceWithSourcesAsync(ReeveDbContext db, Guid deviceId)
    {
        return await db.LogicalDevices
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .SingleAsync(d => d.Id == deviceId);
    }

    private static CanonicalContracts.LightDevice Light(string externalId, int brightness, DateTimeOffset observedAt) =>
        new(Guid.NewGuid(), externalId, "Lamp", Online: true, LastUpdateUtc: observedAt,
            IsOn: true, Brightness: brightness, ColorTemperature: 4000);

    private static InfrastructureDeviceEventSink CreateSink(
        ServiceProvider provider, Guid instanceId, TestClock clock, InfrastructureTypedDeviceStateFeed? typedFeed = null)
    {
        return new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            typedFeed ?? new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
    }

    private static ServiceProvider CreateProvider(ReeveDbContext dbContext, TestClock clock)
    {
        var connectionString = dbContext.Database.GetConnectionString();
        var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddIngestViewCaching();
        services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(sp).WithApplicationServices().Options));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<IDeviceRealtimeNotifier, NoOpDeviceRealtimeNotifier>();
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        TelemetryRedisTestSupport.RegisterStore(services, clock);
        return services.BuildServiceProvider();
    }
}
