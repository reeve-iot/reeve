using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Api.IntegrationTests.Helpers;

[Collection("IntegrationTests")]
public sealed class HelperExpressionSchemaApiTests : IAsyncLifetime, IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;

    public HelperExpressionSchemaApiTests(ReeveApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public async ValueTask InitializeAsync()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        _factory.Clock.Reset();
    }

    // xUnit v3 calls only DisposeAsync when a class has both, so the reset in Dispose runs from here.
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose() => TestAuthHandler.UserId = _defaultUserId;

    [Fact]
    public async Task Helper_scope_offers_only_the_namespaces_a_helper_context_has()
    {
        var response = await GetSchemaAsync("helper");

        response.Namespaces.Select(n => n.Name).Should().BeEquivalentTo(["device", "deviceRaw", "helper", "now"]);
        response.Namespaces.Select(n => n.Name).Should().NotContain("trigger",
            "a helper is not evaluated from a trigger, so suggesting the namespace would be a lie");
        response.Namespaces.Select(n => n.Name).Should().NotContain(["parameter", "previous"]);
    }

    [Fact]
    public async Task Workflow_scope_offers_only_the_namespaces_a_run_context_has()
    {
        var response = await GetSchemaAsync("global");

        response.Namespaces.Select(n => n.Name).Should()
            .BeEquivalentTo(["trigger", "now", "parameter", "previous", "helper"]);
        response.Namespaces.Select(n => n.Name).Should().NotContain("device",
            "a run's context carries no device state, so offering the namespace suggested a path that "
            + "resolves to null; a workflow reads a device through the device blocks");
    }

    [Fact]
    public async Task Device_names_and_their_declared_capabilities_are_suggestible_with_their_terms()
    {
        await CreateTemperatureSensorAsync("kitchen", 21.5);

        var response = await GetSchemaAsync("helper");

        var device = response.Namespaces.Single(n => n.Name == "device");
        var kitchen = device.Children.Should().ContainSingle(c => c.Name == "kitchen").Subject;
        var sensor = kitchen.Children.Should().ContainSingle(c => c.Name == "sensor").Subject;

        sensor.Children!.Select(c => (c.Name, c.Type)).Should().BeEquivalentTo(
            [("temperature", "Number")],
            "the leaves must be what the device declares, with the term the helper scope answers, "
            + "so the editor cannot suggest a path that is refused");
    }

    [Fact]
    public async Task The_raw_payload_of_each_device_is_suggestible_as_json()
    {
        await CreateDeviceWithStateAsync("lamp", """{"color":{"r":1}}""");

        var response = await GetSchemaAsync("helper");

        var raw = response.Namespaces.Single(n => n.Name == "deviceRaw");
        raw.Children!.Select(c => (c.Name, c.Type)).Should().BeEquivalentTo([("lamp", "Json?")]);
    }

    [Fact]
    public async Task Other_helpers_are_suggestible_with_their_value_type()
    {
        await CreateHelperAsync("Boolean", "vacation_mode", "Vacation mode", "false");
        await CreateHelperAsync("Counter", "party_counter", "Party counter", "0");

        var response = await GetSchemaAsync("helper");

        var helper = response.Namespaces.Single(n => n.Name == "helper");
        helper.Children!.Select(c => (c.Name, c.Type)).Should().BeEquivalentTo(
        [
            ("party_counter", "Int"),
            ("vacation_mode", "Boolean"),
        ]);
    }

    [Fact]
    public async Task A_user_without_device_access_is_offered_no_device_names()
    {
        await CreateTemperatureSensorAsync("kitchen", 21.5);

        var strangerId = Guid.NewGuid();
        await _factory.CreateUserWithoutRolesAsync(strangerId, "stranger");
        TestAuthHandler.UserId = strangerId;

        var response = await GetSchemaAsync("helper");

        var device = response.Namespaces.Single(n => n.Name == "device");
        (device.Children ?? []).Should().BeEmpty(
            "the autocomplete tree must not name devices its user cannot see");
        (response.Namespaces.Single(n => n.Name == "deviceRaw").Children ?? []).Should().BeEmpty();
    }

    private async Task<ExpressionContextSchemaResponse> GetSchemaAsync(string scope)
    {
        var response = await _client.GetAsync($"api/expressions/context-schema?scope={scope}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<ExpressionContextSchemaResponse>())!;
    }

    private async Task CreateHelperAsync(string type, string name, string displayName, string valueJson)
    {
        var response = await _client.PostAsJsonAsync(
            "api/helpers",
            new CreateHelperRequest(type, name, displayName, valueJson, "{}", null));
        response.IsSuccessStatusCode.Should().BeTrue("create answered {0}", response.StatusCode);
    }

    private async Task CreateTemperatureSensorAsync(string friendlyName, double celsius)
    {
        var sensor = new SensorDevice(Guid.NewGuid(), "ext-" + friendlyName, friendlyName, Online: true,
            LastUpdateUtc: _factory.Clock.UtcNow, Temperature: celsius);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Sensor,
            [new CapabilityAvailability("sensor.temperature", CapabilityKind.Number, false, "Temperature")]);
        await CreateDeviceWithStateAsync(friendlyName, "{}", sensor, descriptor);
    }

    private async Task<Guid> CreateDeviceWithStateAsync(
        string friendlyName, string stateJson, CanonicalDevice? canonical = null, CapabilityAvailabilityDescriptor? descriptor = null)
    {
        var pluginId = await _factory.CreatePluginInstanceAsync("virtual-devices", "VD " + friendlyName);
        var deviceId = await _factory.CreateLogicalDeviceAsync(
            "Sensor", friendlyName, null, pluginId, "ext-" + friendlyName);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == deviceId);
        var sourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        db.DeviceCurrentStates.Add(new DeviceCurrentState(
            sourceId,
            JsonDocument.Parse(stateJson),
            _factory.Clock.UtcNow,
            _factory.Clock.UtcNow,
            canonical is null ? null : JsonSerializer.SerializeToDocument(canonical, canonical.GetType(), wire),
            descriptor is null ? null : JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
        await db.SaveChangesAsync();
        return deviceId;
    }
}
