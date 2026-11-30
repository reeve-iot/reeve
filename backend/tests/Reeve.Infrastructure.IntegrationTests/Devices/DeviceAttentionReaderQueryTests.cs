using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Alerts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices;

[Collection("InfrastructureIntegration")]
public sealed class DeviceAttentionReaderQueryTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);
    private readonly Guid simulator = Guid.NewGuid();
    private readonly IAlertQuery alerts = Substitute.For<IAlertQuery>();
    private readonly AlertViewer viewer = new(Guid.NewGuid(), new HashSet<string>());

    [Fact]
    public async Task The_count_covers_only_the_devices_the_viewer_may_see_and_no_retired_one()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.SeedPluginInstance(simulator);
        var visible = await SeedAsync(db, SourceHealth.Online);
        await SeedAsync(db, SourceHealth.Online);
        var retired = await SeedAsync(db, SourceHealth.Offline, offlineByHost: true, retired: true);
        alerts.DevicesInViewAsync(viewer, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<Guid> { visible });

        var attention = await new DeviceAttentionReader(db, alerts).ReadAsync(viewer, Enabled, new HashSet<Guid> { simulator }, CancellationToken.None);

        attention.Should().Be(new DevicesAttention(1, SourceLost: 1, ReportedOffline: 0));
        await alerts.Received(1).DevicesInViewAsync(viewer,
            Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 2 && !ids.Contains(retired)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_host_recorded_offline_mark_is_read_from_the_stored_source()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        db.SeedPluginInstance(simulator);
        var device = await SeedAsync(db, SourceHealth.Offline, offlineByHost: true);
        alerts.DevicesInViewAsync(viewer, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new HashSet<Guid> { device });

        var attention = await new DeviceAttentionReader(db, alerts).ReadAsync(viewer, Enabled, new HashSet<Guid>(), CancellationToken.None);

        attention.SourceLost.Should().Be(1);
    }

    private IReadOnlySet<Guid> Enabled => new HashSet<Guid> { simulator };

    private async Task<Guid> SeedAsync(ReeveDbContext db, SourceHealth health, bool offlineByHost = false, bool retired = false)
    {
        var deviceId = Guid.NewGuid();
        var source = new DeviceSource(simulator, $"ext-{deviceId:N}", "Light", "1.0", Now);
        var device = new LogicalDevice(deviceId, "Light", "Lamp", roomId: null, source, Now);
        if (health != SourceHealth.Online)
            device.RecordSourceHealth(source.Id, health, Now);
        db.LogicalDevices.Add(device);
        db.Entry(source).Property(item => item.OfflineByHost).CurrentValue = offlineByHost;
        if (retired)
            db.Entry(device).Property(item => item.RetiredAtUtc).CurrentValue = Now;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return deviceId;
    }
}
