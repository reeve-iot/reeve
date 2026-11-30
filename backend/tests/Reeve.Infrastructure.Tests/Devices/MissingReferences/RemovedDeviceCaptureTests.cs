using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.Devices.MissingReferences;

public sealed class RemovedDeviceCaptureTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 10, 0, 0, TimeSpan.Zero);

    private readonly RemovedDeviceSignal _signal = new();
    private readonly RemovedDeviceCapture _capture;
    private readonly ReeveDbContext _db = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
        .Options);

    public RemovedDeviceCaptureTests() => _capture = new RemovedDeviceCapture(_signal);

    [Fact]
    public async Task Removing_one_device_names_it_once_the_save_lands()
    {
        var device = Track("Oven plug");

        await LogicalDeviceRemoval.RemoveAsync(_db, device, CancellationToken.None);
        await SaveAsync();

        Published().Should().Equal(new RemovedDevice(device.Id, "Oven plug"));
    }

    [Fact]
    public async Task A_plugin_uninstall_names_every_device_it_took_when_its_transaction_commits()
    {
        var devices = new[] { Track("Kitchen spots"), Track("Bedroom climate"), Track("Garden valve") };

        await LogicalDeviceRemoval.RemoveAsync(_db, devices, CancellationToken.None);
        await _capture.SavingChangesAsync(ContextData(), default);
        await _capture.TransactionCommittedAsync(null!, TransactionEndData());

        Published().Select(device => device.Id).Should().BeEquivalentTo(devices.Select(device => device.Id));
    }

    [Fact]
    public async Task A_merge_names_only_the_device_merged_away()
    {
        var target = Track("Lamp (Zigbee)");
        var mergedAway = Track("Lamp (Wi-Fi)");

        target.Rename("Lamp", Now.AddMinutes(1));
        await LogicalDeviceRemoval.RemoveAsync(_db, mergedAway, CancellationToken.None);
        await _capture.SavingChangesAsync(ContextData(), default);
        await _capture.TransactionCommittedAsync(null!, TransactionEndData());

        Published().Should().Equal(new RemovedDevice(mergedAway.Id, "Lamp (Wi-Fi)"));
    }

    [Fact]
    public async Task Purging_a_retired_device_names_it()
    {
        var replacement = Track("Thermostat");
        var retired = Track("Thermostat (old)");
        retired.ReleaseReplacedSource(retired.Sources.Single().Id, replacement.Id, Now.AddMinutes(1));
        retired.IsRetired.Should().BeTrue();

        await LogicalDeviceRemoval.RemoveAsync(_db, retired, CancellationToken.None);
        await SaveAsync();

        Published().Should().Equal(new RemovedDevice(retired.Id, "Thermostat (old)"));
    }

    [Fact]
    public async Task A_removal_whose_transaction_rolls_back_names_nothing_even_after_a_later_commit()
    {
        var device = Track("Oven plug");

        await LogicalDeviceRemoval.RemoveAsync(_db, device, CancellationToken.None);
        await _capture.SavingChangesAsync(ContextData(), default);
        await _capture.TransactionRolledBackAsync(null!, TransactionEndData());
        await _capture.TransactionCommittedAsync(null!, TransactionEndData());

        Published().Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_save_names_nothing()
    {
        var device = Track("Oven plug");

        await LogicalDeviceRemoval.RemoveAsync(_db, device, CancellationToken.None);
        await _capture.SavingChangesAsync(ContextData(), default);
        await _capture.SaveChangesFailedAsync(new DbContextErrorEventData(null!, (_, _) => "", _db, new DbUpdateException("save failed")));

        Published().Should().BeEmpty();
    }

    [Fact]
    public async Task A_save_that_removes_no_device_names_nothing()
    {
        var device = Track("Oven plug");

        device.Rename("Oven", Now.AddMinutes(1));
        await SaveAsync();

        Published().Should().BeEmpty();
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
        await _capture.SavingChangesAsync(ContextData(), default);
        await _capture.SavedChangesAsync(new SaveChangesCompletedEventData(null!, (_, _) => "", _db, 1), 1);
    }

    private List<RemovedDevice> Published()
    {
        var published = new List<RemovedDevice>();
        while (_signal.Reader.TryRead(out var batch)) published.AddRange(batch);
        return published;
    }

    private DbContextEventData ContextData() => new(null!, (_, _) => "", _db);

    private TransactionEndEventData TransactionEndData() =>
        new(null!, (_, _) => "", null!, _db, Guid.NewGuid(), Guid.NewGuid(), true, Now, TimeSpan.Zero);

    public void Dispose() => _db.Dispose();
}
