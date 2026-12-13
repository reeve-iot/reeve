using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkMirrorTests
{
    public InfrastructureDeviceEventSinkMirrorTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static readonly DateTimeOffset At = new(2026, 6, 8, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_blocked_feed_subscriber_does_not_hold_the_realtime_push_of_a_later_device()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var armed = false;
        var deviceB = Guid.NewGuid();
        var bPushed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        notifier.NotifyDeviceStateChangedAsync(
                Arg.Do<DeviceStateChangedEvent>(e =>
                {
                    if (Volatile.Read(ref armed) && e.DeviceId == deviceB) bPushed.TrySetResult();
                }),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceA = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceA, "light-a", "Lamp A", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceB, "light-b", "Lamp B", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feed = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        feed.Subscribe(async (s, _) =>
        {
            if (s.LogicalDeviceId != deviceA) return;
            entered.TrySetResult();
            await gate.Task;
        });

        await using var sink = CreateSink(provider, instanceId, clock, notifier, feed);
        try
        {
            await sink.DeviceCapabilitiesChangedAsync("light-a", BuildLightDescriptor(), CancellationToken.None);
            await sink.DeviceCapabilitiesChangedAsync("light-b", BuildLightDescriptor(), CancellationToken.None);
            Volatile.Write(ref armed, true);

            await sink.DeviceStateChangedAsync("light-a", Light("light-a", brightness: 10), "{}", CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await sink.DeviceStateChangedAsync("light-b", Light("light-b", brightness: 20), "{}", CancellationToken.None);

            var pushed = await Task.WhenAny(bPushed.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            pushed.Should().BeSameAs(bPushed.Task,
                "the UI push of a device ingested later must not wait on a feed subscriber still busy with an earlier one");
        }
        finally
        {
            gate.TrySetResult();
        }

        await sink.WaitForSinkFlushAsync();
    }

    [Fact]
    public async Task A_slow_feed_subscriber_still_sees_one_device_in_ingest_order()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-order", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var seen = new ConcurrentQueue<string>();
        var feed = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        feed.Subscribe(async (s, _) =>
        {
            if (s.LogicalDeviceId != deviceId) return;
            await Task.Delay(5, TestContext.Current.CancellationToken);
            seen.Enqueue(s.CanonicalState!["light.brightness"]!);
        });

        await using var sink = CreateSink(provider, instanceId, clock, notifier, feed);
        await sink.DeviceCapabilitiesChangedAsync("light-order", BuildLightDescriptor(), CancellationToken.None);

        const int count = 30;
        for (var i = 1; i <= count; i++)
        {
            await sink.DeviceStateChangedAsync(
                "light-order", Light("light-order", brightness: i, observedAt: At.AddSeconds(i)), "{}", CancellationToken.None);
        }

        await sink.WaitForSinkFlushAsync();

        seen.Should().Equal(Enumerable.Range(1, count).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            "a flush means every subscriber has been handed every state, one device's in the order it was ingested");
    }

    [Fact]
    public async Task An_availability_flip_does_not_wait_on_a_blocked_typed_feed_subscriber()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-avail", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var typedFeed = new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>());
        await using var sink = CreateSink(
            provider, instanceId, clock, notifier,
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()), typedFeed);

        await sink.DeviceCapabilitiesChangedAsync("light-avail", BuildLightDescriptor(), CancellationToken.None);
        await sink.DeviceStateChangedAsync("light-avail", Light("light-avail", brightness: 40), "{}", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        await sink.DeviceAvailabilityChangedAsync("light-avail", online: false, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        typedFeed.Subscribe(async (s, _) =>
        {
            if (s.LogicalDeviceId != deviceId) return;
            await gate.Task;
            delivered.TrySetResult();
        });

        try
        {
            var flip = sink.DeviceAvailabilityChangedAsync("light-avail", online: true, CancellationToken.None);
            var finished = await Task.WhenAny(flip, Task.Delay(TimeSpan.FromSeconds(5)));
            finished.Should().BeSameAs(flip,
                "a plugin's availability callback must not wait on a typed feed subscriber");
            await flip;
        }
        finally
        {
            gate.TrySetResult();
        }

        await sink.WaitForSinkFlushAsync();
        delivered.Task.IsCompleted.Should().BeTrue("the flip's typed snapshot still reaches the subscriber");
    }

    [Fact]
    public async Task A_state_report_and_an_availability_flip_hand_the_canonical_values_to_a_canonical_subscriber()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-canon", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var typedFeed = new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>());
        await using var sink = CreateSink(
            provider, instanceId, clock, notifier,
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()), typedFeed);

        var maps = new ConcurrentQueue<IReadOnlyDictionary<string, CanonicalContracts.CanonicalCapabilityStateValue?>>();
        var availabilityNotifications = 0;
        notifier.NotifyDeviceAvailabilityChangedAsync(Arg.Any<DeviceAvailabilityChangedEvent>(), Arg.Any<CancellationToken>())
            .Returns(_ => { Interlocked.Increment(ref availabilityNotifications); return Task.CompletedTask; });
        typedFeed.SubscribeCanonical((s, map, _, _) =>
        {
            if (s.LogicalDeviceId == deviceId) maps.Enqueue(map);
            return Task.CompletedTask;
        });

        await sink.DeviceCapabilitiesChangedAsync("light-canon", BuildLightDescriptor(), CancellationToken.None);
        await sink.DeviceStateChangedAsync("light-canon", Light("light-canon", brightness: 40), "{}", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var reported = maps.Should().ContainSingle().Subject;
        reported["light.brightness"]!.Number.Should().Be(40);

        await sink.DeviceAvailabilityChangedAsync("light-canon", online: true, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        maps.Should().ContainSingle("an unchanged callback must not re-emit a typed snapshot");
        Volatile.Read(ref availabilityNotifications).Should().Be(0);

        await sink.DeviceAvailabilityChangedAsync("light-canon", online: false, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();
        await sink.DeviceAvailabilityChangedAsync("light-canon", online: true, CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        maps.Should().HaveCount(2, "the offline leg has no active source, so only the online flip re-reports");
        Volatile.Read(ref availabilityNotifications).Should().Be(2);
        maps.Last()["light.brightness"].Should().BeEquivalentTo(reported["light.brightness"]);
    }

    [Fact]
    public async Task A_state_report_that_lifts_a_source_the_host_held_Offline_publishes_Online_once()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-held", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();
        await db.DeviceSources.Where(s => EF.Property<Guid?>(s, "LogicalDeviceId") == deviceId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(p => p.Health, SourceHealth.Offline).SetProperty(p => p.OfflineByHost, true),
                TestContext.Current.CancellationToken);
        provider.GetRequiredService<DeviceIngestViewCache>().Invalidate([deviceId]);

        var pushed = new ConcurrentQueue<DeviceAvailabilityChangedEvent>();
        notifier.NotifyDeviceAvailabilityChangedAsync(Arg.Do<DeviceAvailabilityChangedEvent>(pushed.Enqueue), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        await using var sink = CreateSink(
            provider, instanceId, clock, notifier,
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()));
        await sink.DeviceCapabilitiesChangedAsync("light-held", BuildLightDescriptor(), CancellationToken.None);

        await sink.DeviceStateChangedAsync("light-held", Light("light-held", brightness: 30), "{}", CancellationToken.None);
        await sink.WaitForSinkFlushAsync();

        var source = await db.DeviceSources.AsNoTracking()
            .SingleAsync(s => EF.Property<Guid?>(s, "LogicalDeviceId") == deviceId, TestContext.Current.CancellationToken);
        source.Health.Should().Be(SourceHealth.Online);
        source.OfflineByHost.Should().BeFalse();
        var online = pushed.Should().ContainSingle().Subject;
        online.DeviceId.Should().Be(deviceId);
        online.Availability.Should().Be(nameof(DeviceAvailability.Online));
    }

    [Fact]
    public async Task Disposing_the_sink_sheds_the_queued_backlog_instead_of_delivering_it()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = Substitute.For<IDeviceRealtimeNotifier>();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-shed", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feed = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        feed.Subscribe(async (s, _) =>
        {
            if (s.LogicalDeviceId != deviceId) return;
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.TrySetResult();
                await gate.Task;
            }
        });

        var sink = CreateSink(provider, instanceId, clock, notifier, feed);
        var disposed = false;
        try
        {
            await sink.DeviceCapabilitiesChangedAsync("light-shed", BuildLightDescriptor(), CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
            await sink.DeviceStateChangedAsync(
                "light-shed", Light("light-shed", brightness: 1, observedAt: At.AddSeconds(1)), "{}", CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            const int backlog = 20;
            for (var i = 2; i <= backlog + 1; i++)
            {
                await sink.DeviceStateChangedAsync(
                    "light-shed", Light("light-shed", brightness: i, observedAt: At.AddSeconds(i)), "{}", CancellationToken.None);
            }

            var queued = 2 * (backlog + 1);
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (sink.PendingStateUpdateCount != queued && waited.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(10);
            }
            sink.PendingStateUpdateCount.Should().Be(queued, "the backlog must be queued on the mirror before the stop");

            var dispose = sink.DisposeAsync().AsTask();
            gate.TrySetResult();
            await dispose.WaitAsync(TimeSpan.FromSeconds(10));
            disposed = true;

            Volatile.Read(ref calls).Should().Be(1,
                "a stopping sink must not hand its whole backlog to subscribers with a cancelled token");
        }
        finally
        {
            gate.TrySetResult();
            if (!disposed) await sink.DisposeAsync();
        }
    }

    private static CanonicalContracts.LightDevice Light(string externalId, int brightness, DateTimeOffset? observedAt = null) =>
        new(Guid.NewGuid(), externalId, "Lamp", Online: true, LastUpdateUtc: observedAt ?? At,
            IsOn: true, Brightness: brightness, ColorTemperature: 4000);

    private static CanonicalContracts.CapabilityAvailabilityDescriptor BuildLightDescriptor() =>
        CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.brightness", controllable: true)
            .Number("light.colorTemperature", controllable: true)
            .Build();

    private static InfrastructureDeviceEventSink CreateSink(
        ServiceProvider provider, Guid instanceId, TestClock clock, IDeviceRealtimeNotifier notifier,
        InfrastructureDeviceStateFeed feed, InfrastructureTypedDeviceStateFeed? typedFeed = null)
    {
        return new InfrastructureDeviceEventSink(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            feed,
            typedFeed ?? new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());
    }

    private static ServiceProvider CreateProvider(ReeveDbContext dbContext, TestClock clock, IDeviceRealtimeNotifier notifier)
    {
        var connectionString = dbContext.Database.GetConnectionString();
        var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
        services.AddLogging();
        services.AddIngestViewCaching();
        services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).WithIngestViewCaching(sp).WithApplicationServices().Options));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton(notifier);
        services.AddSingleton<ILogicalDeviceRealtimeNotifier, NoOpLogicalDeviceRealtimeNotifier>();
        services.AddSingleton<Reeve.Application.Devices.IDeviceRealtimeNotifier, Reeve.Infrastructure.Devices.NoOpDeviceRealtimeNotifier>();
        services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
        services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
        services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
        TelemetryRedisTestSupport.RegisterStore(services, clock);
        return services.BuildServiceProvider();
    }
}
