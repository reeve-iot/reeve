using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkRemovedMidBatchTests
{
    private static readonly DateTimeOffset At = new(2026, 9, 17, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_device_deleted_while_its_batch_is_prepared_costs_only_its_own_updates()
    {
        await using var harness = await Harness.CreateAsync();
        harness.Hook.Mutation = async db =>
        {
            await DeleteAsync(db, harness.XId);
            await harness.ResetGrainAsync(harness.XId);
        };

        await harness.RunBatchAsync();

        harness.Hook.Mutated.Should().BeTrue("the hook removed X before its grain was asked");
        harness.Pushes.Should().Contain(e => e.DeviceId == harness.CId,
            "an unrelated device's push must survive another device being deleted mid-batch");
        harness.Pushes.Should().NotContain(e => e.DeviceId == harness.XId && e.DeviceSourceId == harness.XbSourceId,
            "nothing is published for a device that no longer exists");
        (await harness.TelemetryCountAsync(harness.CId)).Should().BeGreaterThan(0, "the batch's telemetry still commits");
    }

    [Fact]
    public async Task A_device_merged_away_while_its_batch_is_prepared_is_not_published_under_its_old_id_and_its_sources_follow_the_target()
    {
        await using var harness = await Harness.CreateAsync();
        harness.Hook.Mutation = async db =>
        {
            await MergeAsync(db, harness.TargetId, harness.XId);
            await harness.ResetGrainAsync(harness.XId);
        };

        await harness.RunBatchAsync();

        harness.Hook.Mutated.Should().BeTrue();
        harness.Pushes.Should().Contain(e => e.DeviceId == harness.CId);
        harness.Pushes.Should().NotContain(e => e.DeviceId == harness.XId && e.DeviceSourceId == harness.XbSourceId,
            "a source merged into another device must not publish under the merged-away id");

        harness.ClearPushes();
        await harness.Sink.DeviceStateChangedAsync("x-b", """{"state":"ON","brightness":7}""", CancellationToken.None);
        await harness.Sink.WaitForSinkFlushAsync();

        harness.Pushes.Should().ContainSingle(e => e.DeviceSourceId == harness.XbSourceId)
            .Which.DeviceId.Should().Be(harness.TargetId, "the next report resolves the source to the device it now belongs to");
    }

    private static async Task DeleteAsync(ReeveDbContext db, Guid deviceId)
    {
        var device = await db.LogicalDevices.Include(d => d.Sources).ThenInclude(s => s.CurrentState).SingleAsync(d => d.Id == deviceId);
        db.LogicalDevices.Remove(device);
        await db.SaveChangesAsync();
    }

    private static async Task MergeAsync(ReeveDbContext db, Guid targetId, Guid mergedId)
    {
        var target = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == targetId);
        var merged = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == mergedId);
        foreach (var source in merged.Sources.OrderBy(s => s.Priority).ToList())
        {
            target.AttachSource(source, At.AddMinutes(1));
        }

        db.LogicalDevices.Remove(merged);
        await db.SaveChangesAsync();
    }

    private sealed class MutatingSaveInterceptor(string connectionString) : SaveChangesInterceptor
    {
        private int armed;
        private int mutated;

        public Func<ReeveDbContext, Task>? Mutation { get; set; }

        public bool Mutated => Volatile.Read(ref mutated) > 0;

        public void Arm() => Volatile.Write(ref armed, 1);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Mutation is not null && Volatile.Read(ref armed) == 1 && Interlocked.Exchange(ref mutated, 1) == 0)
            {
                await using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).Options);
                await Mutation(db);
            }

            return result;
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly List<(Guid DeviceId, Guid? DeviceSourceId)> pushes = [];
        private ReeveDbContext db = null!;
        private ServiceProvider provider = null!;
        private readonly TaskCompletionSource releaseFirstBatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Guid blockerId;

        public Guid XId { get; private set; }

        public Guid XbSourceId { get; private set; }

        public Guid CId { get; private set; }

        public Guid TargetId { get; private set; }

        public MutatingSaveInterceptor Hook { get; private set; } = null!;

        public InfrastructureDeviceEventSink Sink { get; private set; } = null!;

        public IReadOnlyList<(Guid DeviceId, Guid? DeviceSourceId)> Pushes
        {
            get { lock (pushes) return pushes.ToList(); }
        }

        public void ClearPushes()
        {
            lock (pushes) pushes.Clear();
        }

        public Task ResetGrainAsync(Guid logicalDeviceId) =>
            provider.GetRequiredService<ILiveDeviceStates>().ResetAsync([logicalDeviceId]);

        public static async Task<Harness> CreateAsync()
        {
            var harness = new Harness();
            await harness.InitialiseAsync();
            return harness;
        }

        private async Task InitialiseAsync()
        {
            db = await TestDbContextFactory.CreateAsync();
            var clock = new TestClock(At);
            var connectionString = db.Database.GetConnectionString()!;

            blockerId = Guid.NewGuid();
            var notifier = Substitute.For<IDeviceRealtimeNotifier>();
            notifier.NotifyDeviceStateChangedAsync(Arg.Any<DeviceStateChangedEvent>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var sent = call.Arg<DeviceStateChangedEvent>();
                    lock (pushes) pushes.Add((sent.DeviceId, sent.DeviceSourceId));
                    return Task.CompletedTask;
                });
            notifier.NotifyDeviceSourceStateChangedAsync(Arg.Any<DeviceSourceStateChangedEvent>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var sent = call.Arg<DeviceSourceStateChangedEvent>();
                    lock (pushes) pushes.Add((sent.DeviceId, sent.DeviceSourceId));
                    return Task.CompletedTask;
                });

            var instanceId = Guid.NewGuid();
            db.SeedPluginInstance(instanceId);
            XId = Guid.NewGuid();
            var x = LogicalDeviceTestBuilder.AddLogicalDevice(db, XId, "x-a", "X", "Light", null, DeviceAvailability.Online, At, instanceId);
            var xb = new DeviceSource(instanceId, "x-b", "Light", "1.0", At);
            x.AttachSource(xb, At);
            XbSourceId = xb.Id;
            CId = Guid.NewGuid();
            LogicalDeviceTestBuilder.AddLogicalDevice(db, CId, "c-1", "C", "Light", null, DeviceAvailability.Online, At, instanceId);
            TargetId = Guid.NewGuid();
            LogicalDeviceTestBuilder.AddLogicalDevice(db, TargetId, "t-1", "Target", "Light", null, DeviceAvailability.Online, At, instanceId);
            LogicalDeviceTestBuilder.AddLogicalDevice(db, blockerId, "blocker", "Blocker", "Light", null, DeviceAvailability.Online, At, instanceId);
            db.SaveChanges();

            Hook = new MutatingSaveInterceptor(connectionString);
            var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
            services.AddLogging();
        services.AddIngestViewCaching();
            services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).AddInterceptors(Hook).WithIngestViewCaching(sp).WithApplicationServices().Options));
            services.AddSingleton<ISystemClock>(clock);
            services.AddSingleton(notifier);
            services.AddSingleton(Substitute.For<ILogicalDeviceRealtimeNotifier>());
            services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
            services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
            services.AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Helpers.IHelperDeviceRenameHandler>());
            services.AddSingleton<TelemetryLastValues>();
            provider = services.BuildServiceProvider();

            Sink = new InfrastructureDeviceEventSink(
                instanceId,
                provider.GetRequiredService<IServiceScopeFactory>(),
                provider.GetRequiredService<DeviceIngestViewCache>(),
                new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
                new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
                new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
                clock,
                Substitute.For<ILogger<InfrastructureDeviceEventSink>>());

            await Sink.DeviceStateChangedAsync("x-b", """{"state":"ON"}""", CancellationToken.None);
            await Sink.WaitForSinkFlushAsync();
        }

        public async Task RunBatchAsync()
        {
            var firstBatchHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var batches = 0;
            Sink.BeforeProcessBatchAsync = async _ =>
            {
                if (Interlocked.Increment(ref batches) == 1)
                {
                    firstBatchHeld.TrySetResult();
                    await releaseFirstBatch.Task;
                    return;
                }

                Hook.Arm();
            };

            await Sink.DeviceStateChangedAsync("blocker", """{"state":"ON"}""", CancellationToken.None);
            await firstBatchHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
            ClearPushes();

            await Sink.DeviceStateChangedAsync("x-a", """{"state":"ON"}""", CancellationToken.None);
            await Sink.DeviceStateChangedAsync("c-1", """{"state":"ON","brightness":40}""", CancellationToken.None);
            await Sink.DeviceStateChangedAsync("x-b", """{"state":"OFF"}""", CancellationToken.None);
            releaseFirstBatch.TrySetResult();
            await Sink.WaitForSinkFlushAsync();
        }

        public async Task<int> TelemetryCountAsync(Guid deviceId)
        {
            db.ChangeTracker.Clear();
            return await db.TelemetrySamples.CountAsync(t => t.LogicalDeviceId == deviceId);
        }

        public async ValueTask DisposeAsync()
        {
            releaseFirstBatch.TrySetResult();
            if (Sink is not null) await Sink.DisposeAsync();
            if (provider is not null) await provider.DisposeAsync();
            if (db is not null) await db.DisposeAsync();
        }
    }
}
