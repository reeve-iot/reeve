using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Alerts;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BusinessEvents;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.MissingReferences;
using Reeve.Infrastructure.Persistence;
using Xunit;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class PluginDeviceRuntimeServiceKeptDeviceReturnTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private readonly IBusinessEvents events = Substitute.For<IBusinessEvents>();

    [Theory]
    [InlineData(SourceHealth.Offline, ContractSourceHealth.Online, true, true)]
    [InlineData(SourceHealth.Offline, ContractSourceHealth.Online, false, false)]
    [InlineData(SourceHealth.Online, ContractSourceHealth.Online, true, false)]
    [InlineData(SourceHealth.Online, ContractSourceHealth.Offline, true, false)]
    [InlineData(SourceHealth.Offline, ContractSourceHealth.Offline, true, false)]
    public async Task An_event_is_raised_only_when_a_source_of_a_device_with_the_alert_comes_back(
        SourceHealth stored, ContractSourceHealth reported, bool alertOpen, bool raised)
    {
        await using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", "Lamp", null,
            new DeviceSource(Guid.NewGuid(), "ext-1", "Light", "1.0.0", Start), Start);
        var sourceId = device.Sources.Single().Id;
        device.RecordSourceHealth(sourceId, stored, Start);
        db.LogicalDevices.Add(device);
        await db.SaveChangesAsync();
        var open = new SettableConfigView<OpenAlertState>(AlertStates.Open(alertOpen
            ? [new OpenAlertRef("kept", DeviceKeptForMetersAlerts.Code,
                new Dictionary<string, string> { ["deviceId"] = device.Id.ToString("D") }, null)]
            : []));
        var clock = new TestClock(Start);
        var service = new PluginDeviceRuntimeService(db, events, clock, Substitute.For<IDeviceRealtimeNotifier>(),
            NullLogger<PluginDeviceRuntimeService>.Instance, IngestViewCaching.Standalone(clock), open);

        await service.RecordSourceHealthAsync(device.Id, sourceId, reported, Start.AddMinutes(1));

        events.Received(raised ? 1 : 0).Raise(db, Arg.Is<KeptDeviceChanged>(happened => happened.DeviceId == device.Id));
    }
}
