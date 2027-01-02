using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Generations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Live;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Live;

[Collection("InfrastructureIntegration")]
public sealed class DeviceConfigGroupLoadTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 24, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_health_of_a_source_is_not_a_change_of_the_devices_and_a_freshness_limit_is()
    {
        await using var db = await TestDbContextFactory.CreateAsync($"device_group_{Guid.NewGuid():N}");
        var changed = AddDevice(db, "Hallway");
        var untouched = AddDevice(db, "Kitchen");
        await db.SaveChangesAsync();
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddDbContext<ReeveDbContext>(options => options.UseNpgsql(db.Database.GetConnectionString()).UseTimescaleDb())
            .AddDeviceSnapshot(db.Database.GetConnectionString()!)
            .AddSingleton(NSubstitute.Substitute.For<Reeve.Application.Abstractions.IClusterBus>())
            .BuildServiceProvider();
        var snapshot = services.GetRequiredService<IConfigSnapshot>();
        var view = services.GetRequiredService<IConfigView<DeviceState>>();
        await snapshot.ReloadAsync(CancellationToken.None);
        var first = view.Current;

        await db.DeviceSources.ExecuteUpdateAsync(set => set.SetProperty(source => source.Health, SourceHealth.Offline));
        await snapshot.ReloadAsync(CancellationToken.None);
        view.Current.Should().BeSameAs(first);

        changed.SetFreshnessTtlSecondsOverride(30, Now);
        await db.SaveChangesAsync();
        await snapshot.ReloadAsync(CancellationToken.None);
        view.Current.Devices[changed.Id].FreshnessTtlSecondsOverride.Should().Be(30);
        view.Current.Devices[untouched.Id].Should().BeSameAs(first.Devices[untouched.Id]);
    }

    private static LogicalDevice AddDevice(ReeveDbContext db, string name)
    {
        var pluginId = Guid.NewGuid();
        db.SeedPluginInstance(pluginId);
        var device = new LogicalDevice(Guid.NewGuid(), "Light", name, null, new DeviceSource(pluginId, name, "Light", "test", Now), Now);
        db.LogicalDevices.Add(device);
        return device;
    }
}
