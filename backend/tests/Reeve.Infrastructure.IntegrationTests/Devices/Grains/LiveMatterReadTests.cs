using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Integrations.MatterBridge;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;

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

    [Theory]
    [InlineData("sensor", null)]
    [InlineData("SmokeCoDetector", 3600)]
    public async Task A_device_that_goes_silent_is_read_as_silent_from_memory_until_it_reports_again(string deviceType, int? window)
    {
        var device = await world.SeedAsync(TestLamps.Light(), TestLamps.Descriptor());
        await using (var database = world.Database())
        {
            var logical = await database.LogicalDevices.FindAsync(device.DeviceId);
            database.Entry(logical!).Property(entity => entity.DeviceType).CurrentValue = deviceType;
            database.Entry(logical!).Property(entity => entity.FreshnessTtlSecondsOverride).CurrentValue = window;
            await database.SaveChangesAsync();
        }

        await world.ReportAsync(device, TestLamps.Light());
        var user = await world.SeedMemberAsync();
        AccessState access;
        await using (var database = world.Database())
        {
            access = AccessViews.Read(database);
        }

        var clock = new TestClock(LiveDeviceWorld.ReportedAt);
        await using var services = world.Services(world.States, services => services.AddScoped(provider => new DeviceAccessContextProvider(
            AccessViews.Of(access), Substitute.For<IAuthorizationService>(), Substitute.For<ICurrentUserAccessor>(),
            HomeConfigs.Default, NullLogger<DeviceAccessContextProvider>.Instance)));
        var reader = new MatterBridgeDeviceReader(
            services.GetRequiredService<IServiceScopeFactory>(), world.IngestViews(services), world.States, clock,
            Options.Create(new AutomationFreshnessOptions()));

        async Task<bool> SilentAsync() =>
            (await reader.ReadVisibleAsync(user, [device.DeviceId], CancellationToken.None))[device.DeviceId].Silent;

        (await SilentAsync()).Should().BeFalse();
        var statements = (world.Commands.Count, world.SiloCommands.Count);

        clock.UtcNow += new AutomationFreshnessOptions().SilentAfter;
        (await SilentAsync()).Should().BeFalse();
        clock.UtcNow += TimeSpan.FromSeconds(1);
        (await SilentAsync()).Should().BeTrue();

        await world.Grain(device.DeviceId).ReportAsync(
            [new DeviceReport(device.SourceId, null, LiveDeviceWorld.Json(TestLamps.Light()), clock.UtcNow, null, [], null)]);
        (await SilentAsync()).Should().BeFalse();
        (world.Commands.Count, world.SiloCommands.Count).Should().Be(statements);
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
        new(
            services.GetRequiredService<IServiceScopeFactory>(), world.IngestViews(services), world.States, world.Clock,
            Options.Create(new AutomationFreshnessOptions()));

    private ServiceProvider Services() => world.Services(world.States, services => services.AddScoped(provider =>
    {
        var database = provider.GetRequiredService<ReeveDbContext>();
        return TestAccessContexts.Create(database, world.Authorization(database), Substitute.For<ICurrentUserAccessor>());
    }));
}
