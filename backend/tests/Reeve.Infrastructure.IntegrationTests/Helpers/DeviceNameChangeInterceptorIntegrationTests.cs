using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Helpers;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Helpers;

[Collection("InfrastructureIntegration")]
public sealed class DeviceNameChangeInterceptorIntegrationTests
{
    [Fact]
    public async Task User_rename_racing_device_delete_surfaces_concurrency_conflict_after_reader_closes()
    {
        var databaseName = nameof(User_rename_racing_device_delete_surfaces_concurrency_conflict_after_reader_closes);
        var now = new DateTimeOffset(2026, 9, 30, 12, 0, 0, TimeSpan.Zero);
        var deviceId = Guid.NewGuid();
        var pluginId = Guid.NewGuid();
        using (var seed = TestDbContextFactory.Create(databaseName))
        {
            seed.SeedPluginInstance(pluginId);
            LogicalDeviceTestBuilder.AddLogicalDevice(seed, deviceId, "race-source", "before", "Light",
                null, DeviceAvailability.Online, now, pluginId);
            await seed.SaveChangesAsync();
        }

        var renames = Substitute.For<IHelperDeviceRenameHandler>();
        var interceptor = new DeviceNameChangeInterceptor(() => renames, NullLogger<DeviceNameChangeInterceptor>.Instance);
        var transactions = new TransactionRecorder();
        using var renameContext = TestDbContextFactory.Create(databaseName, ensureFresh: false,
            interceptors: [interceptor, transactions]);
        var device = await renameContext.LogicalDevices.SingleAsync(row => row.Id == deviceId);
        device.Rename("after", now.AddMinutes(1));

        using (var deleteContext = TestDbContextFactory.Create(databaseName, ensureFresh: false))
        {
            deleteContext.LogicalDevices.Remove(await deleteContext.LogicalDevices.SingleAsync(row => row.Id == deviceId));
            await deleteContext.SaveChangesAsync();
        }

        var act = () => renameContext.SaveChangesAsync();
        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
        renameContext.Database.CurrentTransaction.Should().BeNull();
        transactions.SyncRollbacks.Should().Be(0, "an async save must not end its transaction with sync I/O");
        transactions.AsyncRollbacks.Should().Be(1);
        transactions.Failures.Should().Be(0);
        renames.DidNotReceiveWithAnyArgs().OnDeviceRenamed(default, default);
    }

    private sealed class TransactionRecorder : DbTransactionInterceptor
    {
        public int SyncRollbacks { get; private set; }
        public int AsyncRollbacks { get; private set; }
        public int Failures { get; private set; }

        public override void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData) =>
            SyncRollbacks++;

        public override Task TransactionRolledBackAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            AsyncRollbacks++;
            return Task.CompletedTask;
        }

        public override void TransactionFailed(DbTransaction transaction, TransactionErrorEventData eventData) =>
            Failures++;

        public override Task TransactionFailedAsync(
            DbTransaction transaction, TransactionErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            Failures++;
            return Task.CompletedTask;
        }
    }
}
