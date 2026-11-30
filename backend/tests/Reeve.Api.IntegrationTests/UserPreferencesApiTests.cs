using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Contracts.Common;
using Reeve.Contracts.Devices;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class UserPreferencesApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public UserPreferencesApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }

    [Fact]
    public async Task PutAndGet_preferences_roundtrip_for_current_user()
    {
        var userId = await factory.CreateUserAsync("prefs-member", SeedIds.HouseholdMemberRoleId);
        var deviceA = await factory.CreateDeviceAsync("prefs-source-a", "Kitchen Light", null, controllable: true);
        var deviceB = await factory.CreateDeviceAsync("prefs-source-b", "Hall Sensor", null, controllable: false);
        TestAuthHandler.UserId = userId;

        var putResponse = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new UpdateUserPreferencesRequest([deviceA, deviceA, Guid.Empty, deviceB]));
        putResponse.EnsureSuccessStatusCode();

        var updated = await putResponse.Content.ReadFromJsonAsync<UserPreferencesResponse>();
        updated.Should().NotBeNull();
        updated!.FavoriteDeviceIds.Should().Equal(deviceA, deviceB);

        var getResponse = await client.GetFromJsonAsync<UserPreferencesResponse>("/api/users/me/preferences");
        getResponse.Should().NotBeNull();
        getResponse!.FavoriteDeviceIds.Should().Equal(deviceA, deviceB);
    }

    [Fact]
    public async Task Preferences_are_isolated_per_user()
    {
        var firstUserId = await factory.CreateUserAsync("prefs-user-1", SeedIds.HouseholdMemberRoleId);
        var secondUserId = await factory.CreateUserAsync("prefs-user-2", SeedIds.HouseholdMemberRoleId);
        var favoriteDevice = await factory.CreateDeviceAsync("prefs-isolation", "Porch Outlet", null, controllable: true);

        TestAuthHandler.UserId = firstUserId;
        var firstPut = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new UpdateUserPreferencesRequest([favoriteDevice]));
        firstPut.EnsureSuccessStatusCode();

        TestAuthHandler.UserId = secondUserId;
        var secondGet = await client.GetFromJsonAsync<UserPreferencesResponse>("/api/users/me/preferences");
        secondGet.Should().NotBeNull();
        secondGet!.FavoriteDeviceIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Put_filters_out_unknown_and_inaccessible_devices()
    {
        var userId = await factory.CreateUserAsync("prefs-filter-user", SeedIds.HouseholdMemberRoleId);
        var visibleDevice = await factory.CreateDeviceAsync("prefs-visible", "Visible", null, controllable: true);
        var hiddenDevice = await factory.CreateDeviceAsync("prefs-hidden", "Hidden", null, controllable: true);
        var unknownDevice = Guid.NewGuid();
        TestAuthHandler.UserId = userId;

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(
                userId,
                hiddenDevice,
                DeviceAccessOverrideMode.Hidden,
                DateTimeOffset.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        var putResponse = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new UpdateUserPreferencesRequest([visibleDevice, hiddenDevice, unknownDevice]));
        putResponse.EnsureSuccessStatusCode();

        var updated = await putResponse.Content.ReadFromJsonAsync<UserPreferencesResponse>();
        updated.Should().NotBeNull();
        updated!.FavoriteDeviceIds.Should().Equal(visibleDevice);

        var getResponse = await client.GetFromJsonAsync<UserPreferencesResponse>("/api/users/me/preferences");
        getResponse.Should().NotBeNull();
        getResponse!.FavoriteDeviceIds.Should().Equal(visibleDevice);
    }

    [Fact]
    public async Task Favourite_outside_its_access_time_window_survives_the_get_put_roundtrip()
    {
        var userId = await factory.CreateUserAsync("prefs-window-user", SeedIds.HouseholdMemberRoleId);
        var openDevice = await factory.CreateDeviceAsync("prefs-window-open", "Kitchen Light", null, controllable: true);
        var windowedDevice = await factory.CreateDeviceAsync("prefs-window-restricted", "Garage Door", null, controllable: true);
        var laterDevice = await factory.CreateDeviceAsync("prefs-window-later", "Porch Lamp", null, controllable: true);
        TestAuthHandler.UserId = userId;

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(
                Guid.NewGuid(),
                userId,
                windowedDevice,
                DayOfWeek.Tuesday,
                new TimeOnly(16, 0),
                new TimeOnly(20, 0)));
            await dbContext.SaveChangesAsync();
        }

        factory.Clock.UtcNow = new DateTimeOffset(2026, 4, 28, 17, 0, 0, TimeSpan.Zero);
        var insidePut = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new UpdateUserPreferencesRequest([openDevice, windowedDevice]));
        insidePut.EnsureSuccessStatusCode();
        var insideUpdated = await insidePut.Content.ReadFromJsonAsync<UserPreferencesResponse>();
        insideUpdated!.FavoriteDeviceIds.Should().Equal(openDevice, windowedDevice);

        factory.Clock.UtcNow = new DateTimeOffset(2026, 4, 28, 21, 0, 0, TimeSpan.Zero);

        var closedList = await client.GetFromJsonAsync<PagedResult<LogicalDeviceDto>>("/api/logical-devices");
        closedList!.Items.Should().NotContain(
            item => item.Id == windowedDevice,
            because: "the device list must keep hiding a device whose access window is currently closed");
        closedList.Items.Should().Contain(item => item.Id == openDevice);

        var closedGet = await client.GetFromJsonAsync<UserPreferencesResponse>("/api/users/me/preferences");
        closedGet!.FavoriteDeviceIds.Should().Equal(
            new[] { openDevice, windowedDevice },
            "a closed time window hides a device for now; it does not un-favourite it");

        var afterStar = closedGet.FavoriteDeviceIds.Append(laterDevice).ToArray();
        var closedPut = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new UpdateUserPreferencesRequest(afterStar));
        closedPut.EnsureSuccessStatusCode();
        var closedUpdated = await closedPut.Content.ReadFromJsonAsync<UserPreferencesResponse>();
        closedUpdated!.FavoriteDeviceIds.Should().Equal(openDevice, windowedDevice, laterDevice);

        factory.Clock.UtcNow = new DateTimeOffset(2026, 4, 28, 17, 30, 0, TimeSpan.Zero);
        var reopenedList = await client.GetFromJsonAsync<PagedResult<LogicalDeviceDto>>("/api/logical-devices");
        reopenedList!.Items.Should().Contain(item => item.Id == windowedDevice);
        var reopenedGet = await client.GetFromJsonAsync<UserPreferencesResponse>("/api/users/me/preferences");
        reopenedGet!.FavoriteDeviceIds.Should().Equal(openDevice, windowedDevice, laterDevice);
    }

    [Fact]
    public async Task Get_still_prunes_favourites_hidden_by_a_permanent_override()
    {
        var userId = await factory.CreateUserAsync("prefs-hidden-get-user", SeedIds.HouseholdMemberRoleId);
        var visibleDevice = await factory.CreateDeviceAsync("prefs-hidden-get-visible", "Visible", null, controllable: true);
        var hiddenDevice = await factory.CreateDeviceAsync("prefs-hidden-get-hidden", "Hidden", null, controllable: true);
        TestAuthHandler.UserId = userId;

        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            dbContext.UserPreferences.Add(new Domain.Entities.UserPreferences(userId, [visibleDevice, hiddenDevice]));
            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(
                userId,
                hiddenDevice,
                DeviceAccessOverrideMode.Hidden,
                DateTimeOffset.UtcNow));
            await dbContext.SaveChangesAsync();
        }

        var getResponse = await client.GetFromJsonAsync<UserPreferencesResponse>("/api/users/me/preferences");
        getResponse!.FavoriteDeviceIds.Should().Equal(visibleDevice);
    }

    [Fact]
    public async Task ViewOnly_arm_still_prunes_by_permission_while_ignoring_a_closed_time_window()
    {
        var grantedDevice = await factory.CreateDeviceAsync("prefs-viewonly-granted", "Garage Door", null, controllable: true);
        var ungrantedDevice = await factory.CreateDeviceAsync("prefs-viewonly-ungranted", "Boiler", null, controllable: true);

        Guid userId;
        using (var scope = factory.Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

            var roleId = Guid.NewGuid();
            dbContext.Roles.Add(new Role(roleId, $"prefs-noperm-{roleId:N}", "no permissions test role", isSystem: false));

            userId = Guid.NewGuid();
            dbContext.Users.Add(new User(userId, "prefs-viewonly-user", "prefs-viewonly-user", "prefs-viewonly@example.com", UserStatus.Active, false));
            dbContext.UserRoles.Add(new UserRole(userId, roleId, factory.Clock.UtcNow));

            dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(
                userId,
                grantedDevice,
                DeviceAccessOverrideMode.ViewOnly,
                DateTimeOffset.UtcNow));
            dbContext.DeviceAccessTimeWindows.Add(new DeviceAccessTimeWindow(
                Guid.NewGuid(),
                userId,
                grantedDevice,
                DayOfWeek.Tuesday,
                new TimeOnly(16, 0),
                new TimeOnly(20, 0)));

            dbContext.UserPreferences.Add(new Domain.Entities.UserPreferences(userId, [grantedDevice, ungrantedDevice]));
            await dbContext.SaveChangesAsync();
        }

        TestAuthHandler.UserId = userId;

        factory.Clock.UtcNow = new DateTimeOffset(2026, 4, 28, 21, 0, 0, TimeSpan.Zero);

        var closedGet = await client.GetFromJsonAsync<UserPreferencesResponse>("/api/users/me/preferences");
        closedGet!.FavoriteDeviceIds.Should().Equal(
            new[] { grantedDevice },
            "the ViewOnly arm must ignore the closed window (the favourite is kept) but must still prune a device this user was never granted");

        var put = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new UpdateUserPreferencesRequest([.. closedGet.FavoriteDeviceIds, ungrantedDevice]));
        put.EnsureSuccessStatusCode();
        var updated = await put.Content.ReadFromJsonAsync<UserPreferencesResponse>();
        updated!.FavoriteDeviceIds.Should().Equal(grantedDevice);

        factory.Clock.UtcNow = new DateTimeOffset(2026, 4, 28, 17, 0, 0, TimeSpan.Zero);
        var reopenedGet = await client.GetFromJsonAsync<UserPreferencesResponse>("/api/users/me/preferences");
        reopenedGet!.FavoriteDeviceIds.Should().Equal(grantedDevice);
    }

    [Fact]
    public async Task Oversized_custom_properties_are_rejected_and_nothing_is_stored()
    {
        var userId = await factory.CreateUserAsync("prefs-blob", SeedIds.HouseholdMemberRoleId);
        var device = await factory.CreateDeviceAsync("prefs-blob-device", "Kitchen Light", roomId: null, controllable: true);
        TestAuthHandler.UserId = userId;

        var seed = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new UpdateUserPreferencesRequest([device], new Dictionary<string, object?> { ["viewMode"] = "basic" }));
        seed.EnsureSuccessStatusCode();

        var oversized = new Dictionary<string, object?> { ["blob"] = new string('x', 200_000) };

        var response = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new UpdateUserPreferencesRequest([], oversized));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var stored = await client.GetFromJsonAsync<UserPreferencesResponse>("/api/users/me/preferences");
        stored!.FavoriteDeviceIds.Should().Equal(new[] { device }, "the rejected write must not have applied its favourites either");
        stored.CustomProperties["viewMode"]!.ToString().Should().Be("basic");
        stored.CustomProperties.Should().NotContainKey("blob");
    }

    [Fact]
    public async Task Custom_properties_within_the_bound_round_trip()
    {
        var userId = await factory.CreateUserAsync("prefs-blob-ok", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        var properties = new Dictionary<string, object?> { ["viewMode"] = "advanced", ["notes"] = new string('y', 4_000) };

        var response = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new UpdateUserPreferencesRequest([], properties));

        response.EnsureSuccessStatusCode();
        var stored = await client.GetFromJsonAsync<UserPreferencesResponse>("/api/users/me/preferences");
        stored!.CustomProperties.Should().ContainKey("viewMode");
        stored.CustomProperties["viewMode"]!.ToString().Should().Be("advanced");
    }
}
