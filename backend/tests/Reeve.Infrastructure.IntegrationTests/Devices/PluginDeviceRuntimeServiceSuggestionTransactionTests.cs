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
public sealed class PluginDeviceRuntimeServiceSuggestionTransactionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);
    private readonly Guid instanceId = Guid.NewGuid();

    [Fact]
    public async Task A_new_device_whose_suggestion_cannot_be_stored_is_not_stored_either()
    {
        const string database = nameof(A_new_device_whose_suggestion_cannot_be_stored_is_not_stored_either);
        using var db = await SeedOneLampAsync(database);
        await RefusingTrigger.RefuseAsync(db, "INSERT", "core.merge_suggestions");
        using var announcing = TestDbContextFactory.Create(database, ensureFresh: false);

        await RefusingTrigger.ShouldBeRefusedAsync(() => AnnounceAsync(announcing, "lamp-2"));

        (await db.LogicalDevices.CountAsync()).Should().Be(1);
        (await db.DeviceSources.AnyAsync(source => source.ExternalId == "lamp-2")).Should().BeFalse();
    }

    [Fact]
    public async Task A_new_device_is_stored_together_with_its_suggestion()
    {
        const string database = nameof(A_new_device_is_stored_together_with_its_suggestion);
        using var db = await SeedOneLampAsync(database);
        using var announcing = TestDbContextFactory.Create(database, ensureFresh: false);

        await AnnounceAsync(announcing, "lamp-2");

        (await db.LogicalDevices.CountAsync()).Should().Be(2);
        (await db.MergeSuggestions.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_caller_that_holds_a_transaction_decides_about_the_device_and_the_suggestion()
    {
        const string database = nameof(A_caller_that_holds_a_transaction_decides_about_the_device_and_the_suggestion);
        using var db = await SeedOneLampAsync(database);
        using var announcing = TestDbContextFactory.Create(database, ensureFresh: false);

        await using (var transaction = await announcing.Database.BeginTransactionAsync())
        {
            await AnnounceAsync(announcing, "lamp-2");
            await transaction.RollbackAsync();
        }

        (await db.LogicalDevices.CountAsync()).Should().Be(1);
        (await db.MergeSuggestions.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Of_two_new_devices_arriving_together_the_second_waits_and_suggests_the_first()
    {
        const string database = nameof(Of_two_new_devices_arriving_together_the_second_waits_and_suggests_the_first);
        using var db = TestDbContextFactory.Create(database);
        db.SeedPluginInstance(instanceId);
        var held = new HoldAfterFirstSave();
        using var first = TestDbContextFactory.Create(database, ensureFresh: false, interceptors: [held]);
        using var second = TestDbContextFactory.Create(database, ensureFresh: false);

        var firstAnnounce = Task.Run(() => AnnounceAsync(first, "lamp-1"));
        await held.Reached;
        var secondAnnounce = Task.Run(() => AnnounceAsync(second, "lamp-2"));
        await AdvisoryLockHolder.WaitForWaiterAsync(TestDbContextFactory.ConnectionStringForTestDatabase(database), secondAnnounce);
        held.Release();
        await Task.WhenAll(firstAnnounce, secondAnnounce);

        (await db.LogicalDevices.CountAsync()).Should().Be(2);
        (await db.MergeSuggestions.CountAsync()).Should().Be(1);
    }

    private async Task<ReeveDbContext> SeedOneLampAsync(string database)
    {
        var db = TestDbContextFactory.Create(database);
        db.SeedPluginInstance(instanceId);
        using var announcing = TestDbContextFactory.Create(database, ensureFresh: false);
        await AnnounceAsync(announcing, "lamp-1");
        return db;
    }

    private Task<PluginDeviceRuntimeResolution> AnnounceAsync(ReeveDbContext db, string externalId)
    {
        var clock = new TestClock(Now);
        return new PluginDeviceRuntimeService(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, new NoOpDeviceRealtimeNotifier(),
                NullLogger<PluginDeviceRuntimeService>.Instance, IngestViewCaching.Standalone(clock), new SettableConfigView<Reeve.Application.Alerts.OpenAlertState>())
            .SyncDiscoveredDeviceAsync(
                new PluginDeviceRuntimeDiscoveryRequest(instanceId, externalId, externalId, "Light", "Lamp", null),
                Array.Empty<DeviceCapabilityDto>(),
                SourceHealth.Online);
    }

    private sealed class HoldAfterFirstSave : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => reached.Task;

        public void Release() => released.TrySetResult();

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (reached.TrySetResult())
            {
                await released.Task;
            }

            return result;
        }
    }
}
