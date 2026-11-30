using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Api.IntegrationTests.Devices;

[Collection("IntegrationTests")]
public sealed class PresenceDeviceLocationSubjectTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public PresenceDeviceLocationSubjectTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    private async Task<Guid> ReportLocationAsync(DeviceKind deviceKind, string? reporterLabel)
    {
        var response = await client.PostAsJsonAsync("api/locations/me", new
        {
            latitude = 55.1111111,
            longitude = 18.111111,
            accuracy = 100.0,
            recordedAtUtc = DateTimeOffset.UtcNow,
            deviceKind,
            reporterLabel,
        });
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        var devices = await client.GetFromJsonAsync<IReadOnlyCollection<TypedDeviceSummaryResponse>>("api/devices");
        var presence = devices!.Single(device => device.DeviceType == deviceKind.ToString());
        return presence.Id;
    }

    [Fact]
    public async Task Detail_carries_the_location_subject_for_a_presence_device()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await ReportLocationAsync(DeviceKind.Phone, "Pixel 8");

        var payload = await client.GetFromJsonAsync<JsonElement>($"api/devices/{deviceId}");

        var subject = payload.GetProperty("locationSubject");
        subject.ValueKind.Should().NotBe(JsonValueKind.Null);
        subject.GetProperty("userId").GetGuid().Should().Be(TestAuthHandler.UserId);
        subject.GetProperty("deviceKind").GetInt32().Should().Be(
            (int)DeviceKind.Phone,
            "DeviceKind serialises as an ordinal, so the frontend must parse either form");
        subject.GetProperty("reporterLabel").GetString().Should().Be("pixel 8");
    }

    [Fact]
    public async Task Summary_carries_the_location_subject_too()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await ReportLocationAsync(DeviceKind.Phone, null);

        var payload = await client.GetFromJsonAsync<JsonElement>("api/devices");

        var presence = payload.EnumerateArray()
            .Single(device => device.GetProperty("deviceType").GetString() == "Phone");
        presence.GetProperty("locationSubject").GetProperty("userId").GetGuid()
            .Should().Be(TestAuthHandler.UserId);
    }

    [Fact]
    public async Task Detail_carries_a_null_location_subject_for_an_ordinary_device()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var pluginId = await factory.CreatePluginInstanceAsync("zigbee2mqtt", "Zigbee2MQTT");
        var deviceId = await factory.CreateDeviceWithPluginInstanceAsync(
            "0x00124b0022aa55bb", "Kitchen Light", pluginId);

        var payload = await client.GetFromJsonAsync<JsonElement>($"api/devices/{deviceId}");

        payload.GetProperty("locationSubject").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Detail_never_carries_coordinates_in_device_state()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        var deviceId = await ReportLocationAsync(DeviceKind.Phone, null);

        var payload = await client.GetFromJsonAsync<JsonElement>($"api/devices/{deviceId}");

        var raw = payload.GetRawText();
        raw.Should().NotContain("latitude").And.NotContain("longitude",
            "coordinates on a device response would leak to every devices.view holder, canonical state, "
            + "automations and the Matter bridge export");
        raw.Should().NotContain("55.1111", "not even as a bare number");
    }

    [Fact]
    public async Task A_user_without_locations_view_or_home_manage_cannot_read_another_users_coordinates()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await ReportLocationAsync(DeviceKind.Phone, null);
        var subjectUserId = TestAuthHandler.UserId;

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.LocationsView);
        using var restricted = factory.CreateClient();

        var response = await restricted.GetAsync($"api/locations/user/{subjectUserId}/latest");

        response.StatusCode.Should().Be(
            HttpStatusCode.Forbidden,
            "the locationSubject field must not become a way around the locations.view gate on coordinates");
    }

    [Fact]
    public async Task A_user_without_home_manage_can_still_read_their_own_coordinates()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await ReportLocationAsync(DeviceKind.Phone, null);

        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.HomeManage);
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.LocationsView);
        using var restricted = factory.CreateClient();

        var response = await restricted.GetAsync("api/locations/me/latest");

        response.StatusCode.Should().Be(
            HttpStatusCode.OK,
            "a member must be able to see their OWN phone without being an admin");
    }
}
