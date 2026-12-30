using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Devices.Grains;

[Collection("InfrastructureIntegration")]
public sealed class LiveMatterReadTests(LiveDeviceWorld world) : IClassFixture<LiveDeviceWorld>
{
    [Fact]
    public async Task A_device_is_read_with_the_values_only_the_grain_holds()
    {
        var device = await world.SeedAsync(TestLamps.Light(brightness: 10), TestLamps.Descriptor());
        await world.ReportAsync(device, TestLamps.Light(brightness: 70, vendorMode: "party"));

        var content = await ReadAsync(await world.SeedMemberAsync(), device.DeviceId);

        content.Availability.Should().Be("Online");
        content.Descriptor.Should().NotBeNull();
        content.CanonicalState!["light.brightness"]!.Number.Should().Be(70);
        content.UnmappedProperties.Should().ContainSingle().Which.CurrentValue.Should().Be("party");
    }

    [Fact]
    public async Task A_device_with_no_working_source_keeps_the_shape_of_the_source_heard_last_and_shows_no_value()
    {
        var device = await world.SeedAsync(
            TestLamps.Light(brightness: 10, vendorMode: "party"), TestLamps.Descriptor(), health: SourceHealth.Offline);
        await using (var database = world.Database())
        {
            var logical = await database.LogicalDevices.FindAsync(device.DeviceId);
            database.Entry(logical!).Property(entity => entity.CriticalCapabilityKeysJson).CurrentValue = """["light.isOn"]""";
            await database.SaveChangesAsync();
        }

        var content = await ReadAsync(await world.SeedMemberAsync(), device.DeviceId);

        content.Availability.Should().Be("Offline");
        content.CanonicalState.Should().BeNull();
        content.Descriptor!.Capabilities.Single(capability => capability.IsCritical).Key.Should().Be("light.isOn");
        content.UnmappedProperties.Should().ContainSingle().Which.Key.Should().Be("vendor_mode");
    }

    [Fact]
    public async Task A_device_the_user_may_not_see_is_not_read()
    {
        var hidden = await world.SeedAsync(TestLamps.Light(), TestLamps.Descriptor());
        var shown = await world.SeedAsync(TestLamps.Light(), TestLamps.Descriptor());
        var user = await world.SeedMemberAsync();
        await using (var database = world.Database())
        {
            database.DeviceAccessOverrides.Add(new DeviceAccessOverride(user, hidden.DeviceId, DeviceAccessOverrideMode.Hidden, DeviceRows.Start));
            await database.SaveChangesAsync();
        }

        await using var services = Services();
        var read = await Reader(services).ReadVisibleAsync(user, [hidden.DeviceId, shown.DeviceId], CancellationToken.None);

        read.Keys.Should().Equal(shown.DeviceId);
    }

    [Fact]
    public async Task The_views_of_many_devices_are_loaded_with_one_statement_and_then_held()
    {
        var devices = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            devices.Add((await world.SeedAsync(TestLamps.Light(), TestLamps.Descriptor())).DeviceId);
        }

        await using var services = Services();
        using var views = world.IngestViews(services);
        var before = world.Commands.Count;

        var loaded = await views.GetAsync(devices, CancellationToken.None);
        var held = await views.GetAsync(devices, CancellationToken.None);

        world.Commands.Count.Should().Be(before + 1);
        loaded.Keys.Should().BeEquivalentTo(devices);
        held.Values.Should().BeEquivalentTo(loaded.Values, options => options.ComparingByValue<object>());
    }

    private async Task<MatterBridgeDeviceContent> ReadAsync(Guid user, Guid device)
    {
        await using var services = Services();
        return (await Reader(services).ReadVisibleAsync(user, [device], CancellationToken.None))[device];
    }

    private MatterBridgeDeviceReader Reader(IServiceProvider services) =>
        new(services.GetRequiredService<IServiceScopeFactory>(), world.IngestViews(services), world.States, world.Clock);

    private ServiceProvider Services() => world.Services(world.States, services => services.AddScoped(provider =>
    {
        var database = provider.GetRequiredService<ReeveDbContext>();
        return TestAccessContexts.Create(database, world.Authorization(database), Substitute.For<ICurrentUserAccessor>());
    }));
}
