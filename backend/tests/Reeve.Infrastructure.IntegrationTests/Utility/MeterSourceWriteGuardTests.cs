using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Utility;
using Reeve.Cluster;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Utility;
using MeasurementKind = Reeve.Domain.Entities.MeasurementKind;
using UtilityType = Reeve.Domain.Entities.UtilityType;

namespace Reeve.Infrastructure.IntegrationTests.Utility;

[Collection("InfrastructureIntegration")]
public sealed class MeterSourceWriteGuardTests
{
    private const string PluginTypeId = "test-plugin";
    private const string DeleteHolder = "live-delete";
    private static readonly DateTimeOffset At = new(2026, 11, 18, 10, 0, 0, TimeSpan.Zero);

    private readonly IClusterSlots slots = Substitute.For<IClusterSlots>();

    [Fact]
    public async Task A_meter_on_a_device_whose_only_plugin_instance_is_being_deleted_is_refused()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (deviceId, instanceId) = await SeedDeviceAsync(db);
        await MarkAsync(db, instanceId, DeleteHolder);
        HeldBy(DeleteHolder);

        var act = () => Service(db).CreateMeterAsync(Guid.NewGuid(), Request(deviceId));

        (await act.Should().ThrowAsync<UtilityMeterSourceBeingDeletedException>()).Which.DeviceId.Should().Be(deviceId);
        db.ChangeTracker.Clear();
        (await db.UtilityMeters.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task A_mark_whose_delete_no_longer_holds_the_update_start_mutex_is_ignored()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (deviceId, instanceId) = await SeedDeviceAsync(db);
        await MarkAsync(db, instanceId, "crashed-delete");
        HeldBy(DeleteHolder);

        var created = await Service(db).CreateMeterAsync(Guid.NewGuid(), Request(deviceId));

        created.SourceDeviceId.Should().Be(deviceId);
    }

    [Fact]
    public async Task A_device_that_another_instance_also_feeds_takes_the_meter_while_one_instance_is_deleted()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (deviceId, instanceId) = await SeedDeviceAsync(db);
        var otherInstanceId = Guid.NewGuid();
        db.SeedPluginInstance(otherInstanceId, PluginTypeId, "Other");
        var device = await db.LogicalDevices.Include(item => item.Sources).SingleAsync(item => item.Id == deviceId);
        var second = new DeviceSource(otherInstanceId, "second", "EnergyMeter", null, At);
        device.AttachSource(second, At);
        db.Entry(second).State = EntityState.Added;
        await db.SaveChangesAsync();
        await MarkAsync(db, instanceId, DeleteHolder);
        HeldBy(DeleteHolder);

        var created = await Service(db).CreateMeterAsync(Guid.NewGuid(), Request(deviceId));

        created.SourceDeviceId.Should().Be(deviceId);
    }

    [Fact]
    public async Task Repointing_a_meter_at_a_device_being_deleted_with_its_instance_is_refused()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (keptDeviceId, _) = await SeedDeviceAsync(db);
        var (deletedDeviceId, deletedInstanceId) = await SeedDeviceAsync(db);
        var meter = new UtilityMeter(Guid.NewGuid(), "Main", UtilityType.Electricity, keptDeviceId, "energy", "kWh",
            MeasurementKind.CumulativeCounter, null, null, true, null, At);
        db.UtilityMeters.Add(meter);
        await db.SaveChangesAsync();
        await MarkAsync(db, deletedInstanceId, DeleteHolder);
        HeldBy(DeleteHolder);

        var act = () => Service(db).UpdateMeterAsync(Guid.NewGuid(), meter.Id, new UpdateUtilityMeterRequest(
            "Main", "Electricity", deletedDeviceId, "energy", "kWh", "CumulativeCounter", null, null, true, null));

        await act.Should().ThrowAsync<UtilityMeterSourceBeingDeletedException>();
        db.ChangeTracker.Clear();
        (await db.UtilityMeters.SingleAsync()).SourceDeviceId.Should().Be(keptDeviceId);
    }

    [Fact]
    public async Task A_meter_waiting_on_the_instance_row_reads_the_mark_committed_while_it_waited()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (deviceId, instanceId) = await SeedDeviceAsync(db);
        HeldBy(DeleteHolder);
        await using var deleteConnection = new NpgsqlConnection(db.Database.GetConnectionString());
        await deleteConnection.OpenAsync();
        await using var deleteTransaction = await deleteConnection.BeginTransactionAsync();
        await MarkAsync(deleteConnection, deleteTransaction, instanceId, DeleteHolder);

        var create = Service(db).CreateMeterAsync(Guid.NewGuid(), Request(deviceId));
        await UntilWaitingOnALockAsync(db, create);
        await deleteTransaction.CommitAsync();

        await create.Awaiting(task => task.WaitAsync(TimeSpan.FromSeconds(30)))
            .Should().ThrowAsync<UtilityMeterSourceBeingDeletedException>();
    }

    [Fact]
    public async Task A_mark_waits_for_a_meter_that_holds_the_instance_row_so_the_delete_check_after_it_sees_that_meter()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var (deviceId, instanceId) = await SeedDeviceAsync(db);
        HeldBy(DeleteHolder);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var guard = new PluginDeletionMeterSourceGuard(db, new Lazy<IClusterSlots>(slots));

        var write = guard.WriteAsync(deviceId, async () =>
        {
            db.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Main", UtilityType.Electricity, deviceId, "energy", "kWh",
                MeasurementKind.CumulativeCounter, null, null, true, null, At));
            await db.SaveChangesAsync();
            saved.SetResult();
            await release.Task;
        }, CancellationToken.None);
        await saved.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await using var deleteConnection = new NpgsqlConnection(db.Database.GetConnectionString());
        await deleteConnection.OpenAsync();
        var mark = MarkAsync(deleteConnection, null, instanceId, DeleteHolder);
        await UntilWaitingOnALockAsync(db, mark);
        release.SetResult();
        await write.WaitAsync(TimeSpan.FromSeconds(30));
        await mark.WaitAsync(TimeSpan.FromSeconds(30));

        await using var check = new NpgsqlCommand(
            "SELECT count(*) FROM utility.utility_meters WHERE \"SourceDeviceId\" = @device", deleteConnection);
        check.Parameters.AddWithValue("device", deviceId);
        ((long)(await check.ExecuteScalarAsync())!).Should().Be(1);
    }

    private UtilityMeterService Service(ReeveDbContext db)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(At);
        return new UtilityMeterService(db, clock, TestAccessContexts.Create(db), Substitute.For<IDeviceModelRevalidator>(),
            new PluginDeletionMeterSourceGuard(db, new Lazy<IClusterSlots>(slots)));
    }

    private static CreateUtilityMeterRequest Request(Guid deviceId) =>
        new("Main", "Electricity", deviceId, "energy", "kWh", "CumulativeCounter", null, null, true, null);

    private void HeldBy(string holder) =>
        slots.ReadHoldersAsync(PluginRepositoryService.UpdateStartLockKey(PluginTypeId), Arg.Any<CancellationToken>())
            .Returns([new SlotHolder { Id = holder, ReplicaId = "replica-a", Epoch = 1 }]);

    private static async Task<(Guid DeviceId, Guid InstanceId)> SeedDeviceAsync(ReeveDbContext db)
    {
        var deviceId = Guid.NewGuid();
        var instanceId = Guid.NewGuid();
        db.SeedPluginInstance(instanceId, PluginTypeId, "Acme");
        LogicalDeviceTestBuilder.AddLogicalDevice(db, deviceId, $"mains-{deviceId:N}", "Mains", "EnergyMeter", null,
            DeviceAvailability.Online, At, instanceId);
        await db.SaveChangesAsync();
        return (deviceId, instanceId);
    }

    private static Task MarkAsync(ReeveDbContext db, Guid instanceId, string holder) =>
        db.PluginInstances.Where(row => row.Id == instanceId)
            .ExecuteUpdateAsync(row => row.SetProperty(entity => entity.DeletionHolder, holder));

    private static async Task MarkAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid instanceId, string holder)
    {
        await using var mark = new NpgsqlCommand(
            "UPDATE integration.plugin_instances SET deletion_holder = @holder WHERE \"Id\" = @id", connection, transaction);
        mark.Parameters.AddWithValue("holder", holder);
        mark.Parameters.AddWithValue("id", instanceId);
        await mark.ExecuteNonQueryAsync();
    }

    private static async Task UntilWaitingOnALockAsync(ReeveDbContext db, Task pending)
    {
        await using var observer = new NpgsqlConnection(db.Database.GetConnectionString());
        await observer.OpenAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var probe = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND pid <> pg_backend_pid()",
            observer);
        while (!pending.IsCompleted && (long)(await probe.ExecuteScalarAsync(deadline.Token))! == 0)
            await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
    }
}
