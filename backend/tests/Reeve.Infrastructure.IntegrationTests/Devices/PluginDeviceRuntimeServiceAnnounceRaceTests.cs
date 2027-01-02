using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class PluginDeviceRuntimeServiceAnnounceRaceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Concurrent_announces_of_a_new_device_converge_on_one_row_and_every_caller_proceeds(int replicas)
    {
        var dbName = $"{nameof(Concurrent_announces_of_a_new_device_converge_on_one_row_and_every_caller_proceeds)}_{replicas}";
        var instanceId = Guid.NewGuid();
        using var seed = TestDbContextFactory.Create(dbName);
        seed.SeedPluginInstance(instanceId);

        var rendezvous = new Rendezvous(replicas);
        var saves = Enumerable.Range(0, replicas).Select(_ => new FailedSaveRecorder()).ToList();
        var contexts = saves
            .Select(recorder => TestDbContextFactory.Create(dbName, ensureFresh: false,
                interceptors: [new RendezvousBeforeFirstTransaction(rendezvous), recorder]))
            .ToList();
        try
        {
            var results = await Task.WhenAll(contexts.Select(db => Task.Run(() => AnnounceAsync(db, instanceId, "lamp-1"))));

            results.Select(result => result.LogicalDeviceId).Distinct().Should().ContainSingle();
            results.Select(result => result.DeviceSourceId).Distinct().Should().ContainSingle();
            results.Count(result => result.CreatedDeviceSource).Should().Be(1, "only the winning insert created the source");
            saves.Count(recorder => recorder.SaveFailed).Should().Be(replicas - 1, "every other caller's insert was refused and it retried");

            using var fresh = TestDbContextFactory.Create(dbName, ensureFresh: false);
            (await fresh.DeviceSources.AsNoTracking().CountAsync(s => s.PluginInstanceId == instanceId && s.ExternalId == "lamp-1"))
                .Should().Be(1);
            (await fresh.LogicalDevices.AsNoTracking().CountAsync()).Should().Be(1, "a losing insert must not leave an orphan device");
        }
        finally
        {
            foreach (var db in contexts) await db.DisposeAsync();
        }
    }

    private static Task<PluginDeviceRuntimeResolution> AnnounceAsync(ReeveDbContext db, Guid instanceId, string externalId)
    {
        var clock = new TestClock(Now);
        return new PluginDeviceRuntimeService(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, new NoOpDeviceRealtimeNotifier(),
                NullLogger<PluginDeviceRuntimeService>.Instance, IngestViewCaching.Standalone(clock), new SettableConfigView<Reeve.Application.Alerts.OpenAlertState>())
            .SyncDiscoveredDeviceAsync(
                new PluginDeviceRuntimeDiscoveryRequest(instanceId, externalId, externalId, "Light", "Lamp", null),
                Array.Empty<DeviceCapabilityDto>(),
                SourceHealth.Online);
    }

    private sealed class Rendezvous(int parties)
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int arrived;

        public Task ArriveAsync()
        {
            if (Interlocked.Increment(ref arrived) == parties) released.TrySetResult();
            return released.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private sealed class RendezvousBeforeFirstTransaction(Rendezvous rendezvous) : DbTransactionInterceptor
    {
        private int transactions;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref transactions) == 1) await rendezvous.ArriveAsync();
            return result;
        }
    }

    private sealed class FailedSaveRecorder : SaveChangesInterceptor
    {
        public bool SaveFailed { get; private set; }

        public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            SaveFailed = true;
            return Task.CompletedTask;
        }
    }
}
