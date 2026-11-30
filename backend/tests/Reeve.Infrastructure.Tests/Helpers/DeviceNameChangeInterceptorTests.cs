using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Helpers;
using Reeve.Application.Devices;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class DeviceNameChangeInterceptorTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 9, 23, 10, 0, 0, TimeSpan.Zero);

    private readonly IHelperDeviceRenameHandler _renames = Substitute.For<IHelperDeviceRenameHandler>();
    private readonly DeviceNameChangeInterceptor _interceptor;
    private readonly ReeveDbContext _db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
        .Options);

    public DeviceNameChangeInterceptorTests()
    {
        _interceptor = new DeviceNameChangeInterceptor(() => _renames, NullLogger<DeviceNameChangeInterceptor>.Instance);
    }

    [Fact]
    public async Task A_save_that_changes_another_column_wakes_no_helper()
    {
        var device = Track("kitchen");

        device.SetFreshnessTtlSecondsOverride(120, Now.AddMinutes(1));
        await SaveAsync();

        _renames.DidNotReceiveWithAnyArgs().OnDeviceRenamed(default, default);
    }

    [Fact]
    public async Task A_failed_save_wakes_no_helper_for_a_rename_that_did_not_commit()
    {
        var device = Track("kitchen");

        device.Rename("galley", Now.AddMinutes(1));
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.SaveChangesFailedAsync(ErrorData());

        _renames.DidNotReceiveWithAnyArgs().OnDeviceRenamed(default, default);
    }

    [Fact]
    public async Task A_saved_rename_wakes_the_helpers_of_the_old_name()
    {
        var device = Track("kitchen");

        device.Rename("galley", Now.AddMinutes(1));
        await SaveAsync();

        _renames.Received(1).OnDeviceRenamed("kitchen", "galley");
    }

    [Fact]
    public async Task A_rename_that_closes_a_stored_helper_cycle_is_rejected_before_save()
    {
        var databaseName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName)
            .AddInterceptors(_interceptor)
            .Options;
        await using var db = new ReeveDbContext(options);
        var oldDeviceId = Guid.NewGuid();
        var newDeviceId = Guid.NewGuid();
        var oldDevice = new LogicalDevice(oldDeviceId, "Sensor", "old", null,
            new DeviceSource(Guid.NewGuid(), "old", "Sensor", null, Now), Now);
        var newDevice = new LogicalDevice(newDeviceId, "Sensor", "new", null,
            new DeviceSource(Guid.NewGuid(), "new", "Sensor", null, Now), Now);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        db.AddRange(oldDevice, newDevice,
            new Helper(a, HelperType.ExpressionDerived, "a", "A", "null", "{}", oldDeviceId, Guid.NewGuid(), Now),
            new Helper(b, HelperType.ExpressionDerived, "b", "B", "null", "{}", newDeviceId, Guid.NewGuid(), Now),
            new HelperExpressionDependency(Guid.NewGuid(), a, "helper:new:b", Now),
            new HelperExpressionDependency(Guid.NewGuid(), b, "helper:new:a", Now));
        await db.SaveChangesAsync();

        oldDevice.Rename("new", Now.AddMinutes(1));
        var act = () => db.SaveChangesAsync();

        await act.Should().ThrowAsync<HelperCycleDetectedException>();
        await using var verify = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options);
        (await verify.LogicalDevices.SingleAsync(device => device.Id == oldDeviceId)).FriendlyName.Should().Be("old");
    }

    [Fact]
    public async Task A_rename_wakes_its_helpers_once_not_on_every_later_save()
    {
        var device = Track("kitchen");

        device.Rename("galley", Now.AddMinutes(1));
        await SaveAsync();
        _db.ChangeTracker.AcceptAllChanges();
        device.SetFreshnessTtlSecondsOverride(120, Now.AddMinutes(2));
        await SaveAsync();

        _renames.ReceivedWithAnyArgs(1).OnDeviceRenamed(default, default);
    }

    [Theory]
    [InlineData("kitchen")]
    [InlineData("  kitchen  ")]
    public async Task Resubmitting_the_unchanged_name_wakes_no_helper(string submitted)
    {
        var device = Track("kitchen");

        device.Rename(submitted, Now.AddMinutes(1));
        await SaveAsync();

        _renames.DidNotReceiveWithAnyArgs().OnDeviceRenamed(default, default);
    }

    [Fact]
    public async Task A_delete_or_an_edit_of_another_column_wakes_no_helper()
    {
        var edited = Track("kitchen");
        var deleted = Track("hall");

        edited.SetFreshnessTtlSecondsOverride(120, Now.AddMinutes(1));
        _db.LogicalDevices.Remove(deleted);
        await SaveAsync();

        _renames.DidNotReceiveWithAnyArgs().OnDeviceRenamed(default, default);
    }

    [Fact]
    public async Task A_failed_save_wakes_nothing_until_its_retry_commits()
    {
        var device = Track("kitchen");

        device.Rename("galley", Now.AddMinutes(1));
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.SaveChangesFailedAsync(ErrorData());
        _renames.DidNotReceiveWithAnyArgs().OnDeviceRenamed(default, default);

        await SaveAsync();

        _renames.Received(1).OnDeviceRenamed("kitchen", "galley");
    }

    [Fact]
    public async Task A_rolled_back_rename_wakes_nothing()
    {
        var device = Track("kitchen");

        device.Rename("galley", Now.AddMinutes(1));
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.TransactionRolledBackAsync(null!, TransactionEndData());

        _renames.DidNotReceiveWithAnyArgs().OnDeviceRenamed(default, default);
    }

    [Fact]
    public async Task Two_renames_in_one_transaction_wake_the_first_name_once_it_commits()
    {
        var device = Track("kitchen");

        device.Rename("galley", Now.AddMinutes(1));
        await _interceptor.SavingChangesAsync(ContextData(), default);
        _db.ChangeTracker.AcceptAllChanges();
        device.Rename("scullery", Now.AddMinutes(2));
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.TransactionCommittedAsync(null!, TransactionEndData());

        _renames.ReceivedWithAnyArgs(1).OnDeviceRenamed(default, default);
        _renames.Received(1).OnDeviceRenamed("kitchen", "scullery");
    }

    private LogicalDevice Track(string name)
    {
        var source = new DeviceSource(Guid.NewGuid(), "ext-" + name, "Light", null, Now);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", name, null, source, Now);
        _db.Attach(device);
        return device;
    }

    private async Task SaveAsync()
    {
        await _interceptor.SavingChangesAsync(ContextData(), default);
        await _interceptor.SavedChangesAsync(new SaveChangesCompletedEventData(null!, (_, _) => "", _db, 1), 1);
    }

    private DbContextEventData ContextData() => new(null!, (_, _) => "", _db);

    private TransactionEndEventData TransactionEndData() =>
        new(null!, (_, _) => "", null!, _db, Guid.NewGuid(), Guid.NewGuid(), true, Now, TimeSpan.Zero);

    private DbContextErrorEventData ErrorData() =>
        new(null!, (_, _) => "", _db, new DbUpdateException("save failed"));

    public void Dispose()
    {
        _db.Dispose();
    }
}
