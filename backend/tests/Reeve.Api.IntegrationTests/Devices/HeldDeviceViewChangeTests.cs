using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Devices.Requests;

namespace Reeve.Api.IntegrationTests.Devices;

[Collection("IntegrationTests")]
public sealed class HeldDeviceViewChangeTests(ReeveApiFactory factory) : IDisposable
{
    private readonly HttpClient client = factory.CreateClient();

    public void Dispose() => factory.Clock.Reset();

    [Fact]
    public async Task A_name_a_label_or_a_tile_preference_changed_through_its_service_shows_in_the_very_next_read()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        await factory.GrantDevicesManageAsync();
        var lamp = await factory.CreateDeviceAsync("0xHELDVIEW", "Hall lamp", null, controllable: true);
        var phone = await ReportLocationAsync("first phone");
        var other = await ReportLocationAsync("second phone", knownDevice: phone);
        (await client.PostAsync($"api/logical-devices/{phone}/merge/{other}", null)).EnsureSuccessStatusCode();

        (await ReadAsync(lamp, phone, lamp, CapabilityName)).Should().Equal("State", "State");
        (await ReadAsync(lamp, phone, lamp, QuickAction)).Should().Equal(null, null);
        (await ReadAsync(lamp, phone, phone, ReporterLabel)).Should().Equal("first phone", "first phone");
        (await ReadAsync(lamp, phone, lamp, Name)).Should().Equal("Hall lamp", "Hall lamp");

        (await client.PutAsJsonAsync(
            $"api/devices/{lamp}/metadata",
            new UpdateDeviceMetadataRequest("Hall lamp", new Dictionary<string, string?> { ["state"] = "Main switch" })))
            .EnsureSuccessStatusCode();
        (await ReadAsync(lamp, phone, lamp, CapabilityName)).Should().Equal("Main switch", "Main switch");

        (await client.PutAsJsonAsync(
            $"api/logical-devices/{lamp}/basic-tile",
            new BasicTilePreferencesDto("none", BasicTileStateLineDto.Auto, BasicTileVisibility.Hidden)))
            .EnsureSuccessStatusCode();
        (await ReadAsync(lamp, phone, lamp, QuickAction)).Should().Equal("none", "none");

        await PostLocationAsync("second phone");
        (await ReadAsync(lamp, phone, phone, ReporterLabel)).Should().Equal("second phone", "second phone");

        (await client.PutAsJsonAsync($"api/logical-devices/{lamp}/name", new RenameLogicalDeviceRequest("Porch lamp")))
            .EnsureSuccessStatusCode();
        (await ReadAsync(lamp, phone, lamp, Name)).Should().Equal("Porch lamp", "Porch lamp");
    }

    private async Task<Guid> ReportLocationAsync(string reporterLabel, Guid? knownDevice = null)
    {
        await PostLocationAsync(reporterLabel);
        var devices = await client.GetFromJsonAsync<JsonElement>("api/devices");
        return devices.EnumerateArray()
            .Where(device => device.GetProperty("deviceType").GetString() == nameof(DeviceKind.Phone))
            .Select(device => device.GetProperty("id").GetGuid())
            .Single(id => id != knownDevice);
    }

    private async Task PostLocationAsync(string reporterLabel)
    {
        factory.Clock.UtcNow += TimeSpan.FromMinutes(1);
        var response = await client.PostAsJsonAsync(
            "api/locations/me",
            new
            {
                latitude = 55.1111111,
                longitude = 18.111111,
                accuracy = 100.0,
                recordedAtUtc = factory.Clock.UtcNow,
                deviceKind = DeviceKind.Phone,
                reporterLabel,
            });
        response.EnsureSuccessStatusCode();
    }

    private async Task<string?[]> ReadAsync(Guid lamp, Guid phone, Guid asked, Func<JsonElement, string?> value)
    {
        var joined = await client.GetFromJsonAsync<JsonElement>($"api/devices/bulk?ids={lamp}&ids={phone}");
        var single = await client.GetFromJsonAsync<JsonElement>($"api/devices/{asked}");
        return [value(joined.EnumerateArray().Single(device => device.GetProperty("id").GetGuid() == asked)), value(single)];
    }

    private static string? Name(JsonElement device) => device.GetProperty("friendlyName").GetString();

    private static string? CapabilityName(JsonElement device) =>
        device.GetProperty("capabilities").EnumerateArray().Single().GetProperty("displayName").GetString();

    private static string? QuickAction(JsonElement device) =>
        device.TryGetProperty("basicTilePreferences", out var preferences) && preferences.ValueKind == JsonValueKind.Object
            ? preferences.GetProperty("quickAction").GetString()
            : null;

    private static string? ReporterLabel(JsonElement device) =>
        device.GetProperty("locationSubject").GetProperty("reporterLabel").GetString();
}
