using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class UtilityMainMeterDevicesApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public UtilityMainMeterDevicesApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
    }

    private async Task<Guid> SeedMainsWithAPlugBehindAsync()
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = DateTimeOffset.UtcNow;
        var mainsDeviceId = Guid.NewGuid();
        var plugDeviceId = Guid.NewGuid();
        dbContext.LogicalDevices.Add(new LogicalDevice(mainsDeviceId, "Sensor", "Mains", null, new DeviceSource(Guid.NewGuid(), "mains-ext", "Sensor", "v1", now), now));
        dbContext.LogicalDevices.Add(new LogicalDevice(plugDeviceId, "Outlet", "Plug", null, new DeviceSource(Guid.NewGuid(), "plug-ext", "Outlet", "v1", now), now));
        var mains = new UtilityMeter(Guid.NewGuid(), "Mains", Reeve.Domain.Entities.UtilityType.Electricity, mainsDeviceId, "energy", "kWh", Reeve.Domain.Entities.MeasurementKind.CumulativeCounter, null, null, true, null, now, measuresWholeSupply: true);
        dbContext.UtilityMeters.Add(mains);
        dbContext.UtilityMeters.Add(new UtilityMeter(Guid.NewGuid(), "Plug", Reeve.Domain.Entities.UtilityType.Electricity, plugDeviceId, "energy", "kWh", Reeve.Domain.Entities.MeasurementKind.CumulativeCounter, null, mains.Id, true, null, now));
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), mainsDeviceId, "sensor.energy", "Energy", false, "watt_hour"));
        dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), plugDeviceId, "outlet.power.energy", "Energy", false, "watt_hour"));
        await dbContext.SaveChangesAsync();
        return mainsDeviceId;
    }

    [Fact]
    public async Task A_family_member_without_utility_view_learns_the_main_meter_device_but_not_the_meters()
    {
        var mainsDeviceId = await SeedMainsWithAPlugBehindAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("main-meter-family", SeedIds.FamilyMemberRoleId);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.UtilityView);

        var mainDevices = await client.GetFromJsonAsync<MainMeterDevicesResponse>("/api/utility/meters/main-devices");
        var meters = await client.GetAsync("/api/utility/meters");

        mainDevices!.Mains.Should().ContainSingle().Which.DeviceId.Should().Be(mainsDeviceId);
        mainDevices.Use!.Basis.Should().Be(HomeElectricityBasis.MainMeters);
        mainDevices.Use.Readings.Should().Equal(new CountedReading(mainsDeviceId, "Mains", "sensor.energy"));
        mainDevices.Draw!.Basis.Should().Be(HomeElectricityBasis.AllDevices);
        meters.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_user_who_sees_one_device_through_an_override_gets_its_draw_and_use_and_nothing_else()
    {
        await SeedMainsWithAPlugBehindAsync();
        var userId = Guid.NewGuid();
        Guid plugDeviceId;
        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var now = DateTimeOffset.UtcNow;
            var devices = dbContext.LogicalDevices.ToList();
            foreach (var device in devices)
            {
                dbContext.DeviceCapabilities.Add(new DeviceCapability(Guid.NewGuid(), device.Id, "outlet.power.power", "Power", false, "watt"));
            }

            plugDeviceId = devices.Single(device => device.FriendlyName == "Plug").Id;
            var roleId = Guid.NewGuid();
            dbContext.Roles.Add(new Role(roleId, "One device only", "Integration test role", false));
            dbContext.Users.Add(new User(userId, "one-device", "one-device", "one-device@example.com", UserStatus.Active, false));
            dbContext.UserRoles.Add(new UserRole(userId, roleId, now));
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, plugDeviceId, DeviceAccessOverrideMode.ViewOnly, now));
            await dbContext.SaveChangesAsync();
        }

        await factory.AwaitAppliedAsync();
        TestAuthHandler.UserId = userId;
        TestAuthHandler.ExcludedPermissions.UnionWith(PermissionCodes.All);

        var answer = await client.GetFromJsonAsync<MainMeterDevicesResponse>("/api/utility/meters/main-devices");

        answer!.Mains.Should().BeEmpty();
        answer.Draw!.Readings.Should().Equal(new CountedReading(plugDeviceId, "Plug", "outlet.power.power"));
        answer.Draw.SilentMains.Should().BeEmpty();
        answer.Draw.LoneMeters.Should().BeEmpty();
        answer.Use!.Readings.Should().Equal(new CountedReading(plugDeviceId, "Plug", "outlet.power.energy"));
        answer.Use.SilentMains.Should().BeEmpty();
        answer.Use.LoneMeters.Should().BeEmpty();
    }

    [Fact]
    public async Task The_home_use_of_a_range_is_answered_to_whoever_sees_the_devices()
    {
        await SeedMainsWithAPlugBehindAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync("home-use-family", SeedIds.FamilyMemberRoleId);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.UtilityView);

        var use = await client.GetFromJsonAsync<HomeUseResponse>(
            "/api/utility/home-use?fromUtc=2026-06-01T00:00:00Z&toUtc=2026-06-02T00:00:00Z");

        use!.Basis.Should().Be(HomeElectricityBasis.AllDevices);
        use.KilowattHours.Should().BeNull();
        use.SilentMains.Select(device => device.DeviceName).Should().Equal("Mains");
    }
}
