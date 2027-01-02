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
public sealed class HelperExpressionPreviewProbeTests : IAsyncLifetime
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly ITestOutputHelper _output;

    public HelperExpressionPreviewProbeTests(ReeveApiFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        _factory.Clock.Reset();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Preview_reports_what_it_can_resolve_for_a_helper_scoped_body()
    {
        await CreateTemperatureSensorAsync("kitchen", 25.0);
        await CreateHelperAsync("Boolean", "vacation_mode", "false");

        var clockOnly = await PreviewAsync("${now.hour} >= 22");
        var helperRef = await PreviewAsync("${helper.vacation_mode} == false");
        var deviceRef = await PreviewAsync("${device.kitchen.sensor.temperature} > 22");

        _output.WriteLine($"clock:  {clockOnly.RootElement.GetRawText()}");
        _output.WriteLine($"helper: {helperRef.RootElement.GetRawText()}");
        _output.WriteLine($"device: {deviceRef.RootElement.GetRawText()}");

        clockOnly.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue(
            "the clock namespace is always available, so this body has nothing that could fail");
        clockOnly.RootElement.GetProperty("type").GetString().Should().Be("Boolean",
            "the preview is the only place the editor can state the return type");

        deviceRef.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse(
            "the library preview builds no device namespace");
    }

    [Fact]
    public async Task Helper_preview_resolves_a_device_reference_the_generic_one_cannot()
    {
        await CreateTemperatureSensorAsync("kitchen", 25.0);

        var result = await HelperPreviewAsync("${device.kitchen.sensor.temperature} > 22");
        _output.WriteLine($"helper-preview: {result.RootElement.GetRawText()}");

        result.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue();
        result.RootElement.GetProperty("type").GetString().Should().Be("Boolean",
            "the operator asked whether 25 > 22, and the answer is a boolean, not null");
        result.RootElement.GetProperty("value").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Helper_preview_reports_a_syntax_error_rather_than_a_value()
    {
        var result = await HelperPreviewAsync("${device.kitchen.sensor.temperature} >");

        result.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        result.RootElement.GetProperty("error").GetProperty("message").GetString()
            .Should().NotBeNullOrWhiteSpace("the editor shows this text verbatim")
            .And.NotContain("No device is named", "a syntax error is reported before a name");
    }

    [Fact]
    public async Task Helper_preview_refuses_a_reference_to_a_missing_device()
    {
        var result = await HelperPreviewAsync("${device.nonexistent.sensor.temperature} > 22");

        result.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse();
        result.RootElement.GetProperty("error").GetProperty("message").GetString()
            .Should().Be("No device is named 'nonexistent'.");
    }

    [Fact]
    public async Task Helper_preview_reads_the_raw_payload_only_through_jsonPath()
    {
        await CreateDeviceWithStateAsync("lamp", """{"color":{"r":255,"g":16}}""");

        var whole = await HelperPreviewAsync("${deviceRaw.lamp}");
        var member = await HelperPreviewAsync("${deviceRaw.lamp.color}");
        var read = await HelperPreviewAsync("jsonPath(${deviceRaw.lamp}, \"$.color.r\", \"Int\")");
        var text = await HelperPreviewAsync("jsonPathText(${deviceRaw.lamp}, \"$.color\", \"String\")");

        whole.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse("a Json value is not a result");
        member.RootElement.GetProperty("ok").GetBoolean().Should().BeFalse("a member of a Json value is not a read");
        read.RootElement.GetProperty("type").GetString().Should().Be("Int");
        read.RootElement.GetProperty("value").GetInt64().Should().Be(255);
        text.RootElement.GetProperty("value").GetString().Should().Contain("255").And.Contain("16");
    }

    [Fact]
    public async Task Helper_preview_reads_a_null_in_the_raw_payload_as_null()
    {
        await CreateDeviceWithStateAsync("lamp", """{"effect":null}""");

        var whole = await HelperPreviewAsync("jsonPath(${deviceRaw.lamp}, \"$.effect\", \"String?\")");
        var isNull = await HelperPreviewAsync("jsonPath(${deviceRaw.lamp}, \"$.effect\", \"String?\") == null");

        whole.RootElement.GetProperty("type").GetString().Should().Be("String?");
        whole.RootElement.GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null);
        isNull.RootElement.GetProperty("value").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Helper_preview_names_a_date_time_result()
    {
        var result = await HelperPreviewAsync("${now}");

        result.RootElement.GetProperty("type").GetString().Should().Be("DateTime");
    }

    private async Task<JsonDocument> HelperPreviewAsync(string expressionBody)
    {
        var response = await _client.PostAsJsonAsync(
            "api/helpers/preview-expression", new PreviewHelperExpressionRequest(expressionBody));
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue("preview answered {0}: {1}", response.StatusCode, body);
        return JsonDocument.Parse(body);
    }

    private async Task<JsonDocument> PreviewAsync(string expression)
    {
        var response = await _client.PostAsJsonAsync(
            "api/expressions/preview", new { expression, contextScope = "helper" });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue("preview answered {0}: {1}", response.StatusCode, body);
        return JsonDocument.Parse(body);
    }

    private async Task CreateHelperAsync(string type, string name, string valueJson)
    {
        var response = await _client.PostAsJsonAsync(
            "api/helpers", new CreateHelperRequest(type, name, name, valueJson, "{}", null));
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

    private async Task CreateDeviceWithStateAsync(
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
    }
}
