using System.Collections.Concurrent;
using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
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
    public async Task A_batch_with_nothing_to_store_sends_no_statement()
    {
        await using var harness = await Harness.CreateAsync(TimeSpan.Zero);
        await harness.Sink.DeviceStateChangedAsync("lamp-1", """{"state":"ON","brightness":40}""", CancellationToken.None);
        await harness.Sink.WaitForSinkFlushAsync();
        harness.Inserts.Sent.Should().NotBeEmpty("the first report stores telemetry");

        harness.Inserts.Clear();
        await harness.Sink.DeviceStateChangedAsync("lamp-1", """{"state":"ON","brightness":40}""", CancellationToken.None);
        await harness.Sink.WaitForSinkFlushAsync();

        (await harness.BrightnessReadingsAsync()).Should().Equal([40d], "an unchanged report stores no telemetry row");
        harness.Inserts.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Batches_of_several_plugin_instances_store_their_history_with_one_insert_a_second()
    {
        await using var harness = await Harness.CreateAsync(TimeSpan.Zero);
        await using var other = harness.CreateSink(harness.OtherInstanceId);
        harness.Inserts.Clear();

        foreach (var brightness in new[] { 10, 20, 30 })
        {
            var report = $$"""{"state":"ON","brightness":{{brightness}}}""";
            await harness.Sink.DeviceStateChangedAsync("lamp-1", report, CancellationToken.None);
            await harness.Sink.WaitForSinkDrainAsync();
            await other.DeviceStateChangedAsync("lamp-3", report, CancellationToken.None);
            await other.WaitForSinkDrainAsync();
        }

        harness.Inserts.Sent.Should().BeEmpty("the second is not over");
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        await harness.Sink.History.Writing;

        harness.Inserts.Sent.Should().ContainSingle();
        (await harness.BrightnessReadingsAsync()).Should().BeEquivalentTo([10d, 20d, 30d]);
        (await harness.BrightnessReadingsAsync(harness.ThirdDeviceId)).Should().BeEquivalentTo([10d, 20d, 30d]);
    }

    [Fact]
    public async Task Rows_offered_again_after_the_answer_of_the_database_was_lost_are_stored_once()
    {
        await using var harness = await Harness.CreateAsync(TimeSpan.Zero);
        await harness.Sink.DeviceStateChangedAsync("lamp-1", """{"state":"ON","brightness":40}""", CancellationToken.None);
        await harness.Sink.WaitForSinkDrainAsync();
        harness.Inserts.Clear();
        harness.Inserts.LoseNextAnswer();

        var flush = () => harness.Sink.History.FlushAsync(CancellationToken.None);
        await flush.Should().ThrowAsync<NpgsqlException>();
        await harness.Sink.WaitForSinkFlushAsync();

        (await harness.BrightnessReadingsAsync()).Should().Equal([40d]);
        harness.Inserts.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task History_that_arrives_after_its_device_was_removed_does_not_hold_up_the_rest()
    {
        await using var harness = await Harness.CreateAsync(TimeSpan.Zero);
        await harness.Sink.DeviceStateChangedAsync("lamp-1", """{"state":"ON","brightness":10}""", CancellationToken.None);
        await harness.Sink.DeviceStateChangedAsync("lamp-2", """{"state":"ON","brightness":20}""", CancellationToken.None);
        await harness.Sink.WaitForSinkDrainAsync();
        await harness.RemoveDeviceAsync(harness.OtherDeviceId);

        await harness.Sink.WaitForSinkFlushAsync();

        (await harness.BrightnessReadingsAsync()).Should().Equal([10d]);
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

    private sealed class HistoryInserts : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> sent = new();
        private int answersToLose;

        public IReadOnlyCollection<string> Sent => sent;

        public void Clear() => sent.Clear();

        public void LoseNextAnswer() => Interlocked.Exchange(ref answersToLose, 1);

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO telemetry.", StringComparison.Ordinal))
            {
                sent.Enqueue(command.CommandText);
                if (Interlocked.Exchange(ref answersToLose, 0) == 1)
                {
                    throw new NpgsqlException("The connection is gone.");
                }
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private ReeveDbContext db = null!;
        private ServiceProvider provider = null!;
        private Guid deviceId;

        public Guid OtherDeviceId { get; } = Guid.NewGuid();

        public Guid ThirdDeviceId { get; } = Guid.NewGuid();

        public Guid OtherInstanceId { get; } = Guid.NewGuid();

        public FakeTimeProvider Time { get; } = new(At);

        public InfrastructureDeviceEventSink Sink { get; private set; } = null!;

        public TestDomainMetrics.IngestBatchProbe Probe { get; private set; } = null!;

        public HistoryInserts Inserts { get; } = new();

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
            db.SeedPluginInstance(OtherInstanceId);
            deviceId = Guid.NewGuid();
            LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, "lamp-1", "Lamp", "Light", null, DeviceAvailability.Online, At, instanceId);
            LogicalDeviceTestBuilder.AddLogicalDevice(db, OtherDeviceId, "lamp-2", "Lamp two", "Light", null, DeviceAvailability.Online, At, instanceId);
            LogicalDeviceTestBuilder.AddLogicalDevice(db, ThirdDeviceId, "lamp-3", "Lamp three", "Light", null, DeviceAvailability.Online, At, OtherInstanceId);
            db.SaveChanges();

            (var metrics, Probe) = TestDomainMetrics.CreateIngestBatchProbed();
            var services = new ServiceCollection();
        Reeve.Infrastructure.IntegrationTests.Devices.GateTestKit.AddGate(services);
            services.AddLogging();
        services.AddIngestViewCaching();
            services.AddScoped(sp => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseNpgsql(connectionString).AddInterceptors(Inserts).WithIngestViewCaching(sp).WithApplicationServices().Options));
            services.AddSingleton<ISystemClock>(clock);
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton(metrics);
            services.AddSingleton(Options.Create(new DeviceIngestOptions { BatchWindow = batchWindow }));
            services.AddSingleton(Substitute.For<IDeviceRealtimeNotifier>());
            services.AddSingleton(Substitute.For<ILogicalDeviceRealtimeNotifier>());
            services.AddSingleton(Substitute.For<IDeviceViewerSnapshotProvider>());
            services.AddScoped<IPluginDeviceRuntimeService, PluginDeviceRuntimeService>();
            services.AddSingleton<TelemetryLastValues>();
            provider = services.BuildServiceProvider();

            Sink = CreateSink(instanceId);

            await Sink.DeviceStateChangedAsync("lamp-1", """{"state":"OFF"}""", CancellationToken.None);
            await Sink.WaitForSinkFlushAsync();
            Probe.Clear();
        }

        public InfrastructureDeviceEventSink CreateSink(Guid instanceId) => new(
            instanceId,
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<DeviceIngestViewCache>(),
            new InfrastructureDeviceStateFeed(Substitute.For<ILogger<InfrastructureDeviceStateFeed>>()),
            new InfrastructureTypedDeviceStateFeed(Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>()),
            new InfrastructureDeviceEventFeed(Substitute.For<ILogger<InfrastructureDeviceEventFeed>>()),
            provider.GetRequiredService<ISystemClock>(),
            Substitute.For<ILogger<InfrastructureDeviceEventSink>>());

        public async Task RemoveDeviceAsync(Guid id)
        {
            db.ChangeTracker.Clear();
            db.LogicalDevices.Remove(await db.LogicalDevices.Include(device => device.Sources).SingleAsync(device => device.Id == id));
            await db.SaveChangesAsync();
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
