using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;
using SourceHealth = Reeve.Domain.Entities.SourceHealth;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkSourceHealthTests
{
    public InfrastructureDeviceEventSinkSourceHealthTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    [Fact]
    public async Task RepeatedOnlineUpdates_RecordSourceHealth_OnlyOnce_ThenAgainOnOfflineFlip()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 10, 8, 0, 0, TimeSpan.Zero));
        var healthCalls = new ConcurrentBag<ContractSourceHealth>();
        var provider = CreateProvider(db, clock, healthCalls);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "src-1", "Switch", "Switch", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock);

        await sink.DeviceStateChangedAsync("src-1", """{"state":"ON"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        clock.UtcNow = clock.UtcNow.AddSeconds(5);
        await sink.DeviceStateChangedAsync("src-1", """{"state":"OFF"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        healthCalls.Count(h => h == ContractSourceHealth.Online).Should().Be(1,
            "two consecutive Online state updates for one source must record health only once");

        clock.UtcNow = clock.UtcNow.AddSeconds(5);
        await sink.DeviceAvailabilityChangedAsync("src-1", online: false, CancellationToken.None);

        healthCalls.Count(h => h == ContractSourceHealth.Offline).Should().Be(1,
            "a genuine Online→Offline transition must record health again (dedup preserves real transitions)");
    }

    [Fact]
    public async Task OutOfBandApiHealthWrite_IsReconciled_ByTheNextStateReport()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 10, 10, 30, 0, TimeSpan.Zero));
        var provider = CreateProvider(db, clock, new ConcurrentBag<ContractSourceHealth>());

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "reconcile-src", "Switch", "Switch", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock);

        await sink.DeviceStateChangedAsync("reconcile-src", """{"state":"ON"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        clock.UtcNow = clock.UtcNow.AddSeconds(2);
        var offlineWriteAt = clock.UtcNow;
        using (var scope = provider.GetRequiredService<IServiceScopeFactory>().CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();
            await rt.RecordSourceHealthAsync(deviceId, GetSourceId(db, deviceId), ContractSourceHealth.Offline, offlineWriteAt);
        }

        clock.UtcNow = clock.UtcNow.AddSeconds(2);
        await sink.DeviceStateChangedAsync("reconcile-src", """{"state":"ON"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        db.ChangeTracker.Clear();
        (await LoadSourceHealthAsync(db, deviceId)).Should().Be(SourceHealth.Online,
            "the persisted view detects the out-of-band change on the next report");
    }

    [Fact]
    public async Task Consecutive_batches_for_one_device_read_its_ingest_view_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 10, 3, 9, 0, 0, TimeSpan.Zero));
        var provider = CreateProvider(db, clock, new ConcurrentBag<ContractSourceHealth>());
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "cached-src", "Switch", "Switch", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();
        await using var sink = CreateSink(provider, instanceId, clock);
        var sourceLock = sink.DeviceLocks.For("cached-src");

        for (var i = 0; i < 3; i++)
        {
            clock.UtcNow = clock.UtcNow.AddSeconds(1);
            await sink.DeviceStateChangedAsync("cached-src", $$"""{"state":"{{(i % 2 == 0 ? "ON" : "OFF")}}"}""", CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
            sourceLock.CurrentCount.Should().Be(1, "the batch must release its source stripe after processing");
        }

        provider.GetRequiredService<IngestViewReads>().Of(deviceId).Should().Be(1);
    }

    [Fact]
    public async Task A_bulk_health_write_between_batches_makes_the_next_batch_read_the_view_again()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 10, 3, 9, 30, 0, TimeSpan.Zero));
        var provider = CreateProvider(db, clock, new ConcurrentBag<ContractSourceHealth>());
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "bulk-src", "Switch", "Switch", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();
        await using var sink = CreateSink(provider, instanceId, clock);
        await sink.DeviceStateChangedAsync("bulk-src", """{"state":"ON"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        clock.UtcNow = clock.UtcNow.AddSeconds(2);
        using (var scope = provider.GetRequiredService<IServiceScopeFactory>().CreateScope())
        {
            var runtime = scope.ServiceProvider.GetRequiredService<PluginDeviceRuntimeService>();
            await runtime.RecordSourceHealthAsync(deviceId, GetSourceId(db, deviceId), ContractSourceHealth.Offline, clock.UtcNow);
        }

        clock.UtcNow = clock.UtcNow.AddSeconds(2);
        await sink.DeviceStateChangedAsync("bulk-src", """{"state":"OFF"}""", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        provider.GetRequiredService<IngestViewReads>().Of(deviceId).Should().Be(3);
    }

    [Fact]
    public async Task AvailabilityFlip_IsPersisted_EvenWhenTheAggregateWasTouchedAtALaterTimestamp()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var startedAt = new DateTimeOffset(2026, 8, 13, 7, 0, 0, TimeSpan.Zero);
        var clock = new TestClock(startedAt);
        var provider = CreateProvider(db, clock, new ConcurrentBag<ContractSourceHealth>());

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "camera-src", "Camera", "Camera", null, DeviceAvailability.Online, startedAt, instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock);

        using (var scope = provider.GetRequiredService<IServiceScopeFactory>().CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();
            await rt.RecordSourceHealthAsync(
                deviceId, GetSourceId(db, deviceId), ContractSourceHealth.Online, startedAt.AddSeconds(10));
        }

        clock.UtcNow = startedAt.AddSeconds(5);
        await sink.DeviceAvailabilityChangedAsync("camera-src", online: false, CancellationToken.None);

        db.ChangeTracker.Clear();
        (await LoadSourceHealthAsync(db, deviceId)).Should().Be(SourceHealth.Offline,
            "an availability report must persist even when the aggregate's UpdatedAtUtc is already ahead of it");

        var updatedAt = await LoadUpdatedAtAsync(db, deviceId);
        updatedAt.Should().Be(startedAt.AddSeconds(10),
            "the aggregate's UpdatedAtUtc must be clamped forward, never dragged backwards by the older write");
    }

    [Fact]
    public async Task RecordSourceHealth_WithATimestampBehindTheAggregate_Persists_AndDoesNotRewindUpdatedAt()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var startedAt = new DateTimeOffset(2026, 8, 13, 7, 30, 0, TimeSpan.Zero);
        var clock = new TestClock(startedAt);
        var provider = CreateProvider(db, clock, new ConcurrentBag<ContractSourceHealth>());

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "behind-src", "Switch", "Switch", null, DeviceAvailability.Online, startedAt, instanceId);
        db.SaveChanges();

        var sourceId = GetSourceId(db, deviceId);
        var aheadAt = startedAt.AddMinutes(1);

        using (var scope = provider.GetRequiredService<IServiceScopeFactory>().CreateScope())
        {
            var rt = scope.ServiceProvider.GetRequiredService<IPluginDeviceRuntimeService>();
            await rt.RecordSourceHealthAsync(deviceId, sourceId, ContractSourceHealth.Online, aheadAt);
            await rt.RecordSourceHealthAsync(deviceId, sourceId, ContractSourceHealth.Offline, startedAt.AddSeconds(30));
        }

        db.ChangeTracker.Clear();
        (await LoadSourceHealthAsync(db, deviceId)).Should().Be(SourceHealth.Offline,
            "a health sample stamped behind the aggregate must still be recorded, not silently skipped");
        (await LoadUpdatedAtAsync(db, deviceId)).Should().Be(aheadAt,
            "UpdatedAtUtc is clamped: the late write applies its health without rewinding the aggregate clock");
    }

    [Fact]
    public async Task PerDeviceSemaphore_IsStableAcrossCalls_AndSurvivesConcurrentContention()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(new DateTimeOffset(2026, 6, 10, 9, 0, 0, TimeSpan.Zero));
        var provider = CreateProvider(db, clock, new ConcurrentBag<ContractSourceHealth>());

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);

        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "concurrent-src", "Switch", "Switch", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        await using var sink = CreateSink(provider, instanceId, clock);

        var deviceLocks = sink.DeviceLocks;

        await sink.DeviceAvailabilityChangedAsync("concurrent-src", online: true, CancellationToken.None);
        var afterFirst = deviceLocks.For("concurrent-src");

        await sink.DeviceAvailabilityChangedAsync("concurrent-src", online: false, CancellationToken.None);
        var afterSecond = deviceLocks.For("concurrent-src");
        afterSecond.Should().BeSameAs(afterFirst,
            "the same source must select the same stable stripe across calls");

        var tasks = Enumerable.Range(0, 20)
            .Select(_ => sink.DeviceAvailabilityChangedAsync("concurrent-src", online: true, CancellationToken.None));
        await Task.WhenAll(tasks);

        var finalSem = deviceLocks.For("concurrent-src");
        finalSem.Should().BeSameAs(afterFirst, "concurrent contention uses the same stable stripe");
        finalSem.CurrentCount.Should().Be(1, "every Wait must have been balanced by a Release");
    }

    private static Guid GetSourceId(ReeveDbContext db, Guid deviceId)
    {
        var device = db.LogicalDevices.AsNoTracking().Include(d => d.Sources).Single(d => d.Id == deviceId);
        return device.Sources.Single().Id;
    }

    private static async Task<SourceHealth> LoadSourceHealthAsync(ReeveDbContext db, Guid deviceId)
    {
        var device = await db.LogicalDevices.AsNoTracking().Include(d => d.Sources).SingleAsync(d => d.Id == deviceId);
        return device.Sources.Single().Health;
    }

    private static async Task<DateTimeOffset> LoadUpdatedAtAsync(ReeveDbContext db, Guid deviceId)
    {
        var device = await db.LogicalDevices.AsNoTracking().SingleAsync(d => d.Id == deviceId);
        return device.UpdatedAtUtc;
    }

    private static InfrastructureDeviceEventSink CreateSink(ServiceProvider provider, Guid instanceId, TestClock clock)
    {
        return new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
    }

    private static ServiceProvider CreateProvider(
        ReeveDbContext dbContext, TestClock clock, ConcurrentBag<ContractSourceHealth> healthCalls)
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
        services.AddScoped<PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        services.AddScoped<IPluginDeviceRuntimeService>(sp =>
            new CountingRuntimeService(sp.GetRequiredService<PluginDeviceRuntimeService>(), healthCalls));
        TelemetryRedisTestSupport.RegisterStore(services, clock);
        return services.BuildServiceProvider();
    }

    private sealed class CountingRuntimeService(
        IPluginDeviceRuntimeService inner, ConcurrentBag<ContractSourceHealth> healthCalls) : IPluginDeviceRuntimeService
    {
        public Task NotifyRehomedAsync(
            Guid oldDeviceId, Guid targetDeviceId, DeviceAvailability? oldPreviousAvailability = null,
            DeviceAvailability? targetPreviousAvailability = null, Action<Func<CancellationToken, Task>>? deferPush = null,
            CancellationToken cancellationToken = default) =>
            inner.NotifyRehomedAsync(oldDeviceId, targetDeviceId, oldPreviousAvailability, targetPreviousAvailability, deferPush, cancellationToken);

        public Task<PluginDeviceRuntimeResolution> SyncDiscoveredDeviceAsync(
            PluginDeviceRuntimeDiscoveryRequest request,
            IReadOnlyCollection<Reeve.Contracts.Devices.DeviceCapabilityDto> capabilities,
            ContractSourceHealth health,
            Action<Func<CancellationToken, Task>>? deferPush = null,
            CancellationToken cancellationToken = default) =>
            inner.SyncDiscoveredDeviceAsync(request, capabilities, health, deferPush, cancellationToken);

        public Task<PluginDeviceRuntimeResolution?> FindByExternalIdAsync(
            Guid pluginInstanceId, string externalId, CancellationToken cancellationToken = default) =>
            inner.FindByExternalIdAsync(pluginInstanceId, externalId, cancellationToken);

        public Task RecordSourceHealthAsync(
            Guid logicalDeviceId, Guid sourceId, ContractSourceHealth health,
            DateTimeOffset? timestamp = null, Action<Func<CancellationToken, Task>>? deferPush = null,
            CancellationToken cancellationToken = default)
        {
            healthCalls.Add(health);
            return inner.RecordSourceHealthAsync(logicalDeviceId, sourceId, health, timestamp, deferPush, cancellationToken);
        }

        public Task<int> ReassertSourceHealthAsync(
            Guid logicalDeviceId, Guid sourceId, ContractSourceHealth health,
            CancellationToken cancellationToken = default) =>
            inner.ReassertSourceHealthAsync(logicalDeviceId, sourceId, health, cancellationToken);
    }
}
