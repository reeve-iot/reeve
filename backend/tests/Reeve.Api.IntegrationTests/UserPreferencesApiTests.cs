using System.Net;
using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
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

    [Fact]
    public async Task A_custom_property_write_from_a_stale_copy_keeps_the_favourites_and_the_other_settings()
    {
        var userId = await factory.CreateUserAsync("prefs-stale-mode", SeedIds.HouseholdMemberRoleId);
        var device = await factory.CreateDeviceAsync("prefs-stale-mode-device", "Kitchen Light", null, controllable: true);
        TestAuthHandler.UserId = userId;
        await PutRawAsync("""{"customProperties":{"onboarding.checklistDismissed":true}}""");
        await PutAsync(new UpdateUserPreferencesRequest([device], new Dictionary<string, object?> { ["phone"] = "kept" }));

        var answer = await PutRawAsync("""{"customProperties":{"viewMode":"advanced"}}""");

        answer.FavoriteDeviceIds.Should().Equal(device);
        var stored = await GetAsync();
        stored.FavoriteDeviceIds.Should().Equal(device);
        stored.CustomProperties.Keys.Should().BeEquivalentTo("onboarding.checklistDismissed", "phone", "viewMode");
        stored.CustomProperties["viewMode"]!.ToString().Should().Be("advanced");
    }

    [Fact]
    public async Task Adding_one_favourite_keeps_a_favourite_the_caller_never_read()
    {
        var userId = await factory.CreateUserAsync("prefs-stale-star", SeedIds.HouseholdMemberRoleId);
        var phoneDevice = await factory.CreateDeviceAsync("prefs-stale-star-phone", "Kitchen Light", null, controllable: true);
        var browserDevice = await factory.CreateDeviceAsync("prefs-stale-star-browser", "Hall Light", null, controllable: true);
        TestAuthHandler.UserId = userId;
        await PutAsync(new UpdateUserPreferencesRequest([phoneDevice]));

        var first = await AddAsync(browserDevice);
        var repeated = await AddAsync(browserDevice);

        first.FavoriteDeviceIds.Should().Equal(phoneDevice, browserDevice);
        repeated.FavoriteDeviceIds.Should().Equal(phoneDevice, browserDevice);
        (await GetAsync()).FavoriteDeviceIds.Should().Equal(phoneDevice, browserDevice);
    }

    [Fact]
    public async Task Removing_one_favourite_leaves_the_others_including_a_hidden_one()
    {
        var userId = await factory.CreateUserAsync("prefs-remove", SeedIds.HouseholdMemberRoleId);
        var removed = await factory.CreateDeviceAsync("prefs-remove-one", "Removed", null, controllable: true);
        var kept = await factory.CreateDeviceAsync("prefs-remove-kept", "Kept", null, controllable: true);
        var hidden = await factory.CreateDeviceAsync("prefs-remove-hidden", "Hidden", null, controllable: true);
        TestAuthHandler.UserId = userId;
        await PutAsync(new UpdateUserPreferencesRequest([removed, hidden, kept]));
        await HideAsync(userId, hidden);

        var first = await RemoveAsync(removed);
        var repeated = await RemoveAsync(removed);

        first.FavoriteDeviceIds.Should().Equal(kept);
        repeated.FavoriteDeviceIds.Should().Equal(kept);
        (await StoredFavoritesAsync(userId)).Should().Equal(hidden, kept);
    }

    [Fact]
    public async Task Adding_an_inaccessible_or_unknown_device_answers_200_and_stores_nothing_of_it()
    {
        var userId = await factory.CreateUserAsync("prefs-add-hidden", SeedIds.HouseholdMemberRoleId);
        var visible = await factory.CreateDeviceAsync("prefs-add-visible", "Visible", null, controllable: true);
        var hidden = await factory.CreateDeviceAsync("prefs-add-hidden-device", "Hidden", null, controllable: true);
        TestAuthHandler.UserId = userId;
        await HideAsync(userId, hidden);
        await AddAsync(visible);

        var afterHidden = await AddAsync(hidden);
        var afterUnknown = await AddAsync(Guid.NewGuid());

        afterHidden.FavoriteDeviceIds.Should().Equal(visible);
        afterUnknown.FavoriteDeviceIds.Should().Equal(visible);
        (await StoredFavoritesAsync(userId)).Should().Equal(visible);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrent_adds_keep_both_devices(bool rowExists)
    {
        var userId = await factory.CreateUserAsync("prefs-race-add", SeedIds.HouseholdMemberRoleId);
        var first = await factory.CreateDeviceAsync("prefs-race-add-first", "First", null, controllable: true);
        var second = await factory.CreateDeviceAsync("prefs-race-add-second", "Second", null, controllable: true);
        TestAuthHandler.UserId = userId;

        await RaceAsync(userId, rowExists, () => AddAsync(first), () => AddAsync(second));

        (await GetAsync()).FavoriteDeviceIds.Should().BeEquivalentTo([first, second]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrent_writes_of_different_custom_keys_keep_both(bool rowExists)
    {
        var userId = await factory.CreateUserAsync("prefs-race-merge", SeedIds.HouseholdMemberRoleId);
        TestAuthHandler.UserId = userId;

        await RaceAsync(
            userId,
            rowExists,
            () => PutRawAsync("""{"customProperties":{"viewMode":"advanced"}}"""),
            () => PutRawAsync("""{"customProperties":{"onboarding.checklistDismissed":true}}"""));

        (await GetAsync()).CustomProperties.Keys.Should().BeEquivalentTo("viewMode", "onboarding.checklistDismissed");
    }

    [Fact]
    public async Task The_full_list_write_with_null_custom_properties_replaces_favourites_and_keeps_the_settings()
    {
        var userId = await factory.CreateUserAsync("prefs-old-phone", SeedIds.HouseholdMemberRoleId);
        var before = await factory.CreateDeviceAsync("prefs-old-phone-before", "Before", null, controllable: true);
        var after = await factory.CreateDeviceAsync("prefs-old-phone-after", "After", null, controllable: true);
        TestAuthHandler.UserId = userId;
        await PutAsync(new UpdateUserPreferencesRequest([before], new Dictionary<string, object?> { ["viewMode"] = "advanced" }));

        var answer = await PutRawAsync($$"""{"favoriteDeviceIds":["{{after}}"],"customProperties":null}""");

        answer.FavoriteDeviceIds.Should().Equal(after);
        answer.CustomProperties["viewMode"]!.ToString().Should().Be("advanced");
    }

    [Fact]
    public async Task The_size_limit_applies_to_the_merged_result_and_refuses_the_whole_write()
    {
        var userId = await factory.CreateUserAsync("prefs-merge-size", SeedIds.HouseholdMemberRoleId);
        var device = await factory.CreateDeviceAsync("prefs-merge-size-device", "Kitchen Light", null, controllable: true);
        TestAuthHandler.UserId = userId;
        await PutAsync(new UpdateUserPreferencesRequest([], new Dictionary<string, object?> { ["first"] = new string('a', 40_000) }));

        var response = await client.PutAsJsonAsync(
            "/api/users/me/preferences",
            new UpdateUserPreferencesRequest([device], new Dictionary<string, object?> { ["second"] = new string('b', 40_000) }));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var stored = await GetAsync();
        stored.FavoriteDeviceIds.Should().BeEmpty();
        stored.CustomProperties.Keys.Should().BeEquivalentTo("first");
    }

    private Task<UserPreferencesResponse> GetAsync() => ReadAsync(client.GetAsync("/api/users/me/preferences"));

    private Task<UserPreferencesResponse> PutAsync(UpdateUserPreferencesRequest request) =>
        ReadAsync(client.PutAsJsonAsync("/api/users/me/preferences", request));

    private Task<UserPreferencesResponse> PutRawAsync(string json) =>
        ReadAsync(client.PutAsync("/api/users/me/preferences", new StringContent(json, Encoding.UTF8, "application/json")));

    private Task<UserPreferencesResponse> AddAsync(Guid deviceId) =>
        ReadAsync(client.PutAsync($"/api/users/me/preferences/favorites/{deviceId}", content: null));

    private Task<UserPreferencesResponse> RemoveAsync(Guid deviceId) =>
        ReadAsync(client.DeleteAsync($"/api/users/me/preferences/favorites/{deviceId}"));

    private static async Task<UserPreferencesResponse> ReadAsync(Task<HttpResponseMessage> send)
    {
        using var response = await send;
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<UserPreferencesResponse>())!;
    }

    private async Task HideAsync(Guid userId, Guid deviceId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        dbContext.DeviceAccessOverrides.Add(new DeviceAccessOverride(userId, deviceId, DeviceAccessOverrideMode.Hidden, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();
    }

    private async Task<Guid[]> StoredFavoritesAsync(Guid userId)
    {
        using var scope = factory.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var preferences = await dbContext.UserPreferences.AsNoTracking().SingleAsync(entity => entity.UserId == userId);
        return [.. preferences.FavoriteDeviceIds];
    }

    private async Task RaceAsync(Guid userId, bool rowExists, Func<Task> first, Func<Task> second)
    {
        using var scope = factory.Services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        if (rowExists)
        {
            holder.UserPreferences.Add(new Domain.Entities.UserPreferences(userId));
            await holder.SaveChangesAsync();
        }

        await using var transaction = await holder.Database.BeginTransactionAsync();
        if (rowExists)
        {
            await holder.Database.ExecuteSqlAsync($"""SELECT 1 FROM auth.user_preferences WHERE "UserId" = {userId} FOR UPDATE""");
        }
        else
        {
            holder.UserPreferences.Add(new Domain.Entities.UserPreferences(userId));
            await holder.SaveChangesAsync();
        }

        var writes = Task.WhenAll(first(), second());
        await WaitUntilBlockedAsync(writes, waiters: 2);
        await transaction.RollbackAsync();
        await writes;
    }

    private async Task WaitUntilBlockedAsync(Task writes, int waiters)
    {
        using var scope = factory.Services.CreateScope();
        var probe = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!writes.IsCompleted)
        {
            var waiting = await probe.Database
                .SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%user_preferences%'")
                .SingleAsync(timeout.Token);
            if (waiting >= waiters)
            {
                return;
            }

            await Task.Delay(25, timeout.Token);
        }

        await writes;
        throw new InvalidOperationException("The writes finished without waiting for the held row.");
    }
}
