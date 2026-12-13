using System.Diagnostics;
using System.Runtime.CompilerServices;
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
using Reeve.PluginAuthoring.Building;
using CanonicalContracts = Reeve.Contracts.Devices.Canonical;
using DeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkRetentionTests
{
    public InfrastructureDeviceEventSinkRetentionTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static readonly DateTimeOffset At = new(2026, 9, 17, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_feed_publish_waiting_on_a_slow_subscriber_does_not_keep_the_pushed_descriptor_alive()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var clock = new TestClock(At);
        var notifier = new DescriptorWatchingNotifier();
        var provider = CreateProvider(db, clock, notifier);

        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId);
        var deviceId = Guid.NewGuid();
        LogicalDeviceTestBuilder.AddLogicalDevice(
            db, deviceId, "light-held", "Lamp", "Light", null, DeviceAvailability.Online, clock.UtcNow, instanceId);
        db.SaveChanges();

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feed = new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>());
        feed.Subscribe(async (s, _) =>
        {
            if (s.LogicalDeviceId != deviceId) return;
            entered.TrySetResult();
            await gate.Task;
        });

        await using var sink = CreateSink(provider, instanceId, clock, notifier, feed);
        try
        {
            await sink.DeviceCapabilitiesChangedAsync("light-held", BuildLightDescriptor(), CancellationToken.None);
            await sink.WaitForSinkFlushAsync();
            notifier.Arm();

            await sink.DeviceStateChangedAsync(
                "light-held", Light("light-held", brightness: 10), "{\"brightness\":10}", CancellationToken.None);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await notifier.Pushed.WaitAsync(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => sink.PendingStateUpdateCount == 2);
            notifier.PushedDescriptor.Should().NotBeNull("the state push carried the device's descriptor");

            provider.GetRequiredService<DeviceIngestViewCache>().Invalidate([deviceId]);
            CollectFully();

            notifier.PushedDescriptor!.IsAlive.Should().BeFalse(
                "a queued feed publish must hold its snapshot only, not the descriptor the batch pushed to the UI");
            sink.PendingStateUpdateCount.Should().Be(2, "the publishes were still queued while the collection ran");
        }
        finally
        {
            gate.TrySetResult();
        }

        await sink.WaitForSinkFlushAsync();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CollectFully()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(10))
            {
                throw new TimeoutException("The sink did not reach the expected pending count.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class DescriptorWatchingNotifier : IDeviceRealtimeNotifier
    {
        private volatile bool armed;

        private readonly TaskCompletionSource pushed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public WeakReference? PushedDescriptor { get; private set; }

        public Task Pushed => pushed.Task;

        public void Arm() => armed = true;

        public Task NotifyDeviceStateChangedAsync(DeviceStateChangedEvent payload, CancellationToken cancellationToken = default)
        {
            if (armed && PushedDescriptor is null && payload.AvailabilityDescriptor is { } descriptor)
            {
                PushedDescriptor = new WeakReference(descriptor);
                pushed.TrySetResult();
            }

            return Task.CompletedTask;
        }

        public Task NotifyDeviceAvailabilityChangedAsync(DeviceAvailabilityChangedEvent payload, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task NotifyDeviceCommandStatusChangedAsync(DeviceCommandStatusChangedEvent payload, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task NotifyDeviceEventOccurredAsync(DeviceEventOccurredEvent payload, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private static CanonicalContracts.LightDevice Light(string externalId, int brightness) =>
        new(Guid.NewGuid(), externalId, "Lamp", Online: true, LastUpdateUtc: At,
            IsOn: true, Brightness: brightness, ColorTemperature: 4000);

    private static CanonicalContracts.CapabilityAvailabilityDescriptor BuildLightDescriptor() =>
        CanonicalAvailability.For(DeviceType.Light)
            .Toggle("light.isOn", controllable: true)
            .Number("light.brightness", controllable: true)
            .Number("light.colorTemperature", controllable: true)
            .Build();

    private static InfrastructureDeviceEventSink CreateSink(
        ServiceProvider provider, Guid instanceId, TestClock clock, IDeviceRealtimeNotifier notifier,
        InfrastructureDeviceStateFeed feed) =>
        new(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            feed,
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            clock,
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());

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
