using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;
using Xunit;
using Reeve.Tests.Shared;
using ContractSourceHealth = Reeve.Contracts.Devices.SourceHealth;

namespace Reeve.Infrastructure.Tests.Devices;

public sealed class PluginDeviceRuntimeServiceNameLengthTests
{
    private const int Limit = 200;

    [Theory]
    [InlineData(150, "")]
    [InlineData(-1, "\U0001F600")]
    public async Task A_name_longer_than_its_columns_is_stored_cut_and_a_repeated_discovery_keeps_it(int extra, string tail)
    {
        var now = new DateTimeOffset(2026, 5, 30, 12, 0, 0, TimeSpan.Zero);
        using var db = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase($"long_name_{extra}")
            .Options);
        var instanceId = Guid.NewGuid();
        db.PluginInstances.Add(new PluginInstance(instanceId, "test-plugin", "Test Plugin", true, now));
        await db.SaveChangesAsync();
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(now);
        var service = new PluginDeviceRuntimeService(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), clock, new NoOpDeviceRealtimeNotifier(),
            NullLogger<PluginDeviceRuntimeService>.Instance, IngestViewCaching.Standalone(clock), new SettableConfigView<Reeve.Application.Alerts.OpenAlertState>());
        var name = new string('a', Limit + extra) + tail;
        var expected = new string('a', extra < 0 ? Limit + extra : Limit);
        var request = new PluginDeviceRuntimeDiscoveryRequest(instanceId, "ext-1", "ext-1", "Light", name, null);

        var first = await service.SyncDiscoveredDeviceAsync(request, [], ContractSourceHealth.Online);
        var second = await service.SyncDiscoveredDeviceAsync(request, [], ContractSourceHealth.Online);

        second.LogicalDeviceId.Should().Be(first.LogicalDeviceId);
        var stored = await db.LogicalDevices.AsNoTracking().Include(device => device.Sources).SingleAsync();
        stored.FriendlyName.Should().Be(expected);
        stored.Sources.Should().ContainSingle().Which.ReportedName.Should().Be(expected);
    }
}
