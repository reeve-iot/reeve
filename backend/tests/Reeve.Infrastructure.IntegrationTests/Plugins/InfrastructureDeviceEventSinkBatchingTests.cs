using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.IntegrationTests.Plugins;

[Collection("InfrastructureIntegration")]
public sealed class InfrastructureDeviceEventSinkBatchingTests
{
    public InfrastructureDeviceEventSinkBatchingTests(RedisContainerFixture fixture) => TelemetryRedisTestSupport.UseFixture(fixture);

    private static readonly DateTimeOffset At = new(2026, 9, 23, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_device_reporting_twice_inside_the_window_is_written_as_one_batch()
    {
        await using var harness = await Harness.CreateAsync(TimeSpan.FromSeconds(1));

        await harness.Sink.DeviceStateChangedAsync("lamp-1", """{"state":"ON","brightness":10}""", CancellationToken.None);
        await harness.Sink.DeviceStateChangedAsync("lamp-1", """{"state":"ON","brightness":20}""", CancellationToken.None);
        await harness.Sink.WaitForSinkFlushAsync();

        harness.Probe.Batches.Should().Equal([2], "the second report arrived while the first one's batch was still open");
        (await harness.BrightnessReadingsAsync()).Should().BeEquivalentTo([10d, 20d], "both reports are still stored");
    }

    [Fact]
    public async Task A_batch_with_nothing_to_store_opens_no_transaction()
    {
        await using var harness = await Harness.CreateAsync(TimeSpan.Zero);
        await harness.Sink.DeviceStateChangedAsync("lamp-1", """{"state":"ON","brightness":40}""", CancellationToken.None);
        await harness.Sink.WaitForSinkFlushAsync();
        harness.Transactions.Started.Should().BeGreaterThan(0, "the first report stores telemetry, inside a transaction");

        harness.Transactions.Reset();
        await harness.Sink.DeviceStateChangedAsync("lamp-1", """{"state":"ON","brightness":40}""", CancellationToken.None);
        await harness.Sink.WaitForSinkFlushAsync();

        (await harness.BrightnessReadingsAsync()).Should().Equal([40d], "an unchanged report stores no telemetry row");
        harness.Transactions.Started.Should().Be(0, "a batch that writes nothing must not pay a BEGIN and a COMMIT");
    }

    [Fact]
    public async Task A_state_jsonb_cannot_hold_is_refused_for_its_own_update_and_the_rest_of_the_batch_is_stored()
    {
        await using var harness = await Harness.CreateAsync(TimeSpan.FromSeconds(1));

        await harness.Sink.DeviceStateChangedAsync("lamp-1", """{"state":"ON","brightness":10,"name":"a\u0000b"}""", CancellationToken.None);
        await harness.Sink.DeviceStateChangedAsync("lamp-2", """{"state":"ON","brightness":20}""", CancellationToken.None);
        await harness.Sink.WaitForSinkFlushAsync();

        (await harness.BrightnessReadingsAsync(harness.OtherDeviceId)).Should().Equal([20d], "the refused update must not take its batch-mate down");
        (await harness.BrightnessReadingsAsync()).Should().BeEmpty("the refused update stores nothing");
    }

    private sealed class TransactionCounter : DbTransactionInterceptor
    {
        private int started;

        public int Started => Volatile.Read(ref started);

        public void Reset() => Interlocked.Exchange(ref started, 0);

        public override ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref started);
            return ValueTask.FromResult(result);
        }

        public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
        {
            Interlocked.Increment(ref started);
            return result;
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private ReeveDbContext db = null!;
        private ServiceProvider provider = null!;
        private Guid deviceId;

        public Guid OtherDeviceId { get; } = Guid.NewGuid();

        public InfrastructureDeviceEventSink Sink { get; private set; } = null!;

        public TestDomainMetrics.IngestBatchProbe Probe { get; private set; } = null!;

        public TransactionCounter Transactions { get; } = new();

        public static async Task<Harness> CreateAsync(TimeSpan batchWindow)
        {
            var harness = new Harness();
            await harness.InitialiseAsync(batchWindow);
            return harness;
        }

        private async Task InitialiseAsync(TimeSpan batchWindow)
        {
            db = await TestDbContextFactory.CreateAsync();
            var clock = new TestClock(At);
            var connectionString = db.Database.GetConnectionString()!;

            var instanceId = Guid.NewGuid();
            db.SeedPluginInstance(instanceId);
            deviceId = Guid.NewGuid();
            LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, "lamp-1", "Lamp", "Light", null, DeviceAvailability.Online, At, instanceId);
            LogicalDeviceTestBuilder.AddLogicalDevice(db, OtherDeviceId, "lamp-2", "Lamp two", "Light", null, DeviceAvailability.Online, At, instanceId);
            db.SaveChanges();

            (var metrics, Probe) = TestDomainMetrics.CreateIngestBatchProbed();
            var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
            services.AddLogging();
        services.AddIngestViewCaching();
            services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).AddInterceptors(Transactions).WithIngestViewCaching(sp).WithApplicationServices().Options));
            services.AddSingleton<ISystemClock>(clock);
            services.AddSingleton(metrics);
            services.AddSingleton(Options.Create(new DeviceIngestOptions { BatchWindow = batchWindow }));
            services.AddSingleton(Substitute.For<IDeviceRealtimeNotifier>());
            services.AddSingleton(Substitute.For<ILogicalDeviceRealtimeNotifier>());
            services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
            services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
            TelemetryRedisTestSupport.RegisterStore(services, clock);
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

            await Sink.DeviceStateChangedAsync("lamp-1", """{"state":"OFF"}""", CancellationToken.None);
            await Sink.WaitForSinkFlushAsync();
            Probe.Clear();
        }

        public async Task<List<double>> BrightnessReadingsAsync(Guid? ofDevice = null)
        {
            db.ChangeTracker.Clear();
            var target = ofDevice ?? deviceId;
            return await db.TelemetrySamples
                .Where(t => t.LogicalDeviceId == target && t.MetricName.Contains("brightness") && t.NumericValue != null)
                .OrderBy(t => t.RecordedAtUtc)
                .Select(t => t.NumericValue!.Value)
                .ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (Sink is not null) await Sink.DisposeAsync();
            if (provider is not null) await provider.DisposeAsync();
            Probe?.Dispose();
            if (db is not null) await db.DisposeAsync();
        }
    }
}
