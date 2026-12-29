using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Requests;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests.Helpers;

[Collection("IntegrationTests")]
public sealed class HelperEvaluationOutcomeApiTests : IAsyncLifetime, IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;

    public HelperEvaluationOutcomeApiTests(ReeveApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public async ValueTask InitializeAsync()
    {
        await _factory.ResetDatabaseAsync();
        await _factory.SeedHouseholdMemberAsync();
        await _factory.GrantDevicesManageAsync();
        _factory.Clock.Reset();
    }

    // xUnit v3 calls only DisposeAsync when a class has both, so the reset in Dispose runs from here.
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = _defaultUserId;
    }

    [Fact]
    public async Task A_resolving_expression_reports_Ok()
    {
        var deviceId = await CreateTemperatureSensorAsync("kitchen", 25.0);
        var helper = await CreateExpressionHelperAsync("warm", "${device.kitchen.sensor.temperature} > 22", "Boolean");

        var dto = await WaitForHelperAsync(helper.Id, h => h.ValueJson.Trim() == "true");
        dto.Should().NotBeNull();
        dto!.LastEvaluationStatus.Should().Be(nameof(HelperEvaluationStatus.Ok));
        dto.LastEvaluationDetail.Should().BeNull();
        dto.LastEvaluationStatusChangedAtUtc.Should().NotBeNull();

        deviceId.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(RenameEndpoint.LogicalDeviceName)]
    [InlineData(RenameEndpoint.DeviceMetadata)]
    public async Task Renaming_a_referenced_device_makes_the_broken_reference_visible(RenameEndpoint endpoint)
    {
        var deviceId = await CreateTemperatureSensorAsync("kitchen", 25.0);
        var helper = await CreateExpressionHelperAsync("warm", "${device.kitchen.sensor.temperature} > 22", "Boolean");

        var healthy = await WaitForHelperAsync(helper.Id, h => h.ValueJson.Trim() == "true");
        healthy.Should().NotBeNull("the helper must be healthy before the rename breaks it");

        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMinutes(1);

        var rename = endpoint == RenameEndpoint.LogicalDeviceName
            ? await _client.PutAsJsonAsync(
                $"api/logical-devices/{deviceId}/name",
                new RenameLogicalDeviceRequest("kitchen_sensor"))
            : await _client.PutAsJsonAsync(
                $"api/devices/{deviceId}/metadata",
                new UpdateDeviceMetadataRequest("kitchen_sensor"));
        rename.IsSuccessStatusCode.Should().BeTrue(
            "the {0} endpoint answered {1}", endpoint, rename.StatusCode);

        var broken = await WaitForHelperAsync(
            helper.Id,
            h => h.LastEvaluationStatus == nameof(HelperEvaluationStatus.UnresolvedReference));

        broken.Should().NotBeNull(
            "renaming the only referenced device must be reported, not swallowed");
        broken!.LastEvaluationDetail.Should().Contain("device.kitchen.sensor.temperature",
            "the operator needs to be told WHICH reference stopped resolving");

        broken.ValueJson.Trim().Should().Be("true",
            "a null result deliberately does not overwrite the stored value — which is exactly why the "
            + "failure has to be reported some other way");
    }

    [Fact]
    public async Task A_zero_debounce_is_stored_as_zero()
    {
        await CreateTemperatureSensorAsync("kitchen", 25.0);
        var helper = await CreateExpressionHelperAsync("warm", "${device.kitchen.sensor.temperature} > 22", "Boolean");

        helper.EvaluationDebounceMs.Should().Be(0, "the create response must echo what was asked for");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.Helpers.AsNoTracking().SingleAsync(h => h.Id == helper.Id);
        row.EvaluationDebounceMs.Should().Be(0, "and the row must agree with the response");
    }

    [Fact]
    public async Task A_helper_reading_a_raw_payload_member_stores_it_as_its_declared_term()
    {
        await CreateDeviceWithStateAsync("lamp", """{"color":{"r":255,"b":0,"g":16}}""");
        var helper = await CreateExpressionHelperAsync(
            "lamp_red", "jsonPath(${deviceRaw.lamp}, \"$.color.r\", \"Int\")", "Int", value: "0");

        var dto = await WaitForHelperAsync(helper.Id, h => h.ValueJson.Trim() == "255");

        dto!.LastEvaluationStatus.Should().Be(nameof(HelperEvaluationStatus.Ok));
    }

    [Fact]
    public async Task A_null_in_the_raw_payload_equals_null_in_a_helper()
    {
        await CreateDeviceWithStateAsync("lamp", """{"effect":null}""");
        var helper = await CreateExpressionHelperAsync(
            "no_effect", "jsonPath(${deviceRaw.lamp}, \"$.effect\", \"String?\") == null", "Boolean");

        var dto = await WaitForHelperAsync(helper.Id, h => h.ValueJson == "true");

        dto!.ValueJson.Should().Be("true");
        dto.LastEvaluationStatus.Should().Be(nameof(HelperEvaluationStatus.Ok));
    }

    [Fact]
    public async Task A_stored_value_reads_back_as_the_declared_term_and_one_off_the_term_is_refused()
    {
        await CreateDeviceWithStateAsync("lamp", """{"level":1}""");
        var onTerm = await CreateExpressionHelperAsync(
            "on_term", "jsonPath(${deviceRaw.lamp}, \"$.n\", \"Int\")", "Int", value: "0");
        var offTerm = await CreateExpressionHelperAsync(
            "off_term", "jsonPath(${deviceRaw.lamp}, \"$.n\", \"Int\")", "Int", value: "0");
        await WaitForHelperAsync(onTerm.Id, h => h.LastEvaluationStatus == nameof(HelperEvaluationStatus.UnresolvedReference));
        await WaitForHelperAsync(offTerm.Id, h => h.LastEvaluationStatus == nameof(HelperEvaluationStatus.UnresolvedReference));
        await StoreValueAsync(onTerm.Id, "7");
        await StoreValueAsync(offTerm.Id, "\"seven\"");

        var read = await HelperPreviewAsync("${helper.on_term} + 1");
        var refused = await HelperPreviewAsync("${helper.off_term} + 1");

        read.GetProperty("ok").GetBoolean().Should().BeTrue();
        read.GetProperty("type").GetString().Should().Be("Int");
        read.GetProperty("value").GetInt64().Should().Be(8);
        refused.GetProperty("ok").GetBoolean().Should().BeFalse("a stored value off its declared term is not read");
    }

    [Fact]
    public async Task A_helper_whose_value_becomes_null_stores_null_and_it_equals_null_in_another_helper_and_in_a_workflow_expression()
    {
        var deviceId = await CreateDeviceWithStateAsync("lamp", """{"effect":"rainbow"}""");
        var effect = await CreateExpressionHelperAsync(
            "lamp_effect", "jsonPath(${deviceRaw.lamp}, \"$.effect\", \"String?\")", "String?", value: "null");
        await WaitForHelperAsync(effect.Id, h => h.ValueJson == "\"rainbow\"");

        await ReevaluateAsync(deviceId, """{"effect":null}""");
        var held = await WaitForHelperAsync(
            effect.Id, h => h.ValueJson == "null" && h.LastEvaluationStatus == nameof(HelperEvaluationStatus.Ok));
        held!.ValueJson.Should().Be("null", "the expression now computes null, and a nullable declaration admits it");

        var noEffect = await CreateExpressionHelperAsync("lamp_has_no_effect", "${helper.lamp_effect} == null", "Boolean");
        var read = await WaitForHelperAsync(noEffect.Id, h => h.LastEvaluationStatus == nameof(HelperEvaluationStatus.Ok));
        read!.ValueJson.Should().Be("true");

        (await ExpressionPreviewAsync("expr:${helper.lamp_effect} == null")).GetBoolean().Should().BeTrue();
        (await ExpressionPreviewAsync("expr:${helper.lamp_effect} == \"null\"")).GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_changed_value_is_announced_once_and_an_unchanged_one_is_not()
    {
        var deviceId = await CreateDeviceWithStateAsync("lamp", """{"level":5}""");
        var helper = await CreateExpressionHelperAsync(
            "lamp_level", "jsonPath(${deviceRaw.lamp}, \"$.level\", \"Int\")", "Int", value: "0");
        await WaitForHelperAsync(helper.Id, h => h.ValueJson.Trim() == "5");

        var events = new System.Collections.Concurrent.ConcurrentQueue<JsonElement>();
        var ownSource = HelperEventConstants.BuildSourceId(helper.Id);
        Task Record(DeviceStateSnapshot snapshot, CancellationToken _)
        {
            if (snapshot.SourceId == ownSource)
                events.Enqueue(JsonElement.Parse(snapshot.StateJson!));
            return Task.CompletedTask;
        }

        var feed = _factory.Services.GetRequiredService<InfrastructureDeviceStateFeed>();
        feed.Subscribe(Record);
        try
        {
            await ReevaluateAsync(deviceId, """{"level":5}""");
            await ReevaluateAsync(deviceId, """{"level":6}""");
            await WaitForHelperAsync(helper.Id, h => h.ValueJson.Trim() == "6");
        }
        finally
        {
            feed.Unsubscribe(Record);
        }

        events.Select(e => (Previous: Read(e, "PreviousValue"), New: Read(e, "NewValue"))).Should().Equal(
            [("5", "6")],
            "the unchanged evaluation says nothing and the change is announced once");
    }

    private static string? Read(JsonElement helperEvent, string name) =>
        helperEvent.EnumerateObject().Single(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            .Value.GetString();

    private async Task ReevaluateAsync(Guid deviceId, string stateJson)
    {
        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMinutes(1);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var device = await db.LogicalDevices.Include(d => d.Sources).ThenInclude(s => s.CurrentState)
                .SingleAsync(d => d.Id == deviceId);
            device.Sources.First(s => s.Id == device.ActiveSourceId).CurrentState!
                .Update(JsonDocument.Parse(stateJson), _factory.Clock.UtcNow, _factory.Clock.UtcNow);
            await db.SaveChangesAsync();
            await _factory.Services.GetRequiredService<ILiveDeviceStates>().ResetAsync([deviceId]);
        }

        await _factory.Services.GetRequiredService<InfrastructureDeviceStateFeed>().PublishAsync(
            new DeviceStateSnapshot(deviceId, "device-" + deviceId.ToString("N"), stateJson, _factory.Clock.UtcNow),
            CancellationToken.None);
    }

    private async Task<JsonElement> ExpressionPreviewAsync(string expression)
    {
        var response = await _client.PostAsJsonAsync(
            "api/expressions/preview", new { Expression = expression, ContextScope = "global" });
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue("preview answered {0}: {1}", response.StatusCode, body);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("ok").GetBoolean().Should().BeTrue(body);
        return document.RootElement.GetProperty("value").Clone();
    }

    private async Task StoreValueAsync(Guid helperId, string valueJson)
    {
        using var scope = _factory.Services.CreateScope();
        var values = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Helpers.ILiveHelperValues>();
        await values.ResetAsync([helperId]);
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = await db.Helpers.SingleAsync(h => h.Id == helperId);
        db.Entry(row).Property(h => h.ValueJson).CurrentValue = valueJson;
        db.Entry(row).Property(h => h.UpdatedAtUtc).CurrentValue = _factory.Clock.UtcNow;
        await db.SaveChangesAsync();
        await values.ResetAsync([helperId]);
    }

    private async Task<JsonElement> HelperPreviewAsync(string expressionBody)
    {
        var response = await _client.PostAsJsonAsync(
            "api/helpers/preview-expression", new PreviewHelperExpressionRequest(expressionBody));
        var body = await response.Content.ReadAsStringAsync();
        response.IsSuccessStatusCode.Should().BeTrue("preview answered {0}: {1}", response.StatusCode, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.Clone();
    }

    public enum RenameEndpoint
    {
        LogicalDeviceName,
        DeviceMetadata,
    }

    private async Task<Guid> CreateTemperatureSensorAsync(string friendlyName, double celsius)
    {
        var sensor = new SensorDevice(Guid.NewGuid(), "ext-" + friendlyName, friendlyName, Online: true,
            LastUpdateUtc: _factory.Clock.UtcNow, Temperature: celsius);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Sensor,
            [new CapabilityAvailability("sensor.temperature", CapabilityKind.Number, false, "Temperature")]);
        return await CreateDeviceWithStateAsync(friendlyName, "{}", sensor, descriptor);
    }

    private async Task<Guid> CreateDeviceWithStateAsync(
        string friendlyName, string stateJson, CanonicalDevice? canonical = null, CapabilityAvailabilityDescriptor? descriptor = null)
    {
        var pluginId = await _factory.CreatePluginInstanceAsync("virtual-devices", "VD " + friendlyName);
        var deviceId = await _factory.CreateLogicalDeviceAsync(
            "Sensor", friendlyName, null, pluginId, "ext-" + friendlyName);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var doc = JsonDocument.Parse(stateJson);
            var device = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == deviceId);
            var sourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
            var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            };
            db.DeviceCurrentStates.Add(new DeviceCurrentState(
                sourceId,
                doc,
                _factory.Clock.UtcNow,
                _factory.Clock.UtcNow,
                canonical is null ? null : JsonSerializer.SerializeToDocument(canonical, canonical.GetType(), wire),
                descriptor is null ? null : JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
            await db.SaveChangesAsync();
        }

        await _factory.WaitForDeviceNameAsync(deviceId, friendlyName);
        return deviceId;
    }

    private async Task<HelperDto> CreateExpressionHelperAsync(
        string name, string expression, string resultType, string value = "false")
    {
        var request = new CreateHelperRequest(
            "ExpressionDerived", name, name + " display", value, "{}", null,
            ExpressionBody: expression, EvaluationDebounceMs: 0, ResultType: resultType);
        var response = await _client.PostAsJsonAsync("api/helpers", request);
        response.IsSuccessStatusCode.Should().BeTrue("create answered {0}", response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<HelperDto>())!;
    }

    private async Task<HelperDto?> WaitForHelperAsync(
        Guid helperId, Func<HelperDto, bool> predicate, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        HelperDto? last = null;
        while (DateTime.UtcNow < deadline)
        {
            var response = await _client.GetAsync($"api/helpers/{helperId}");
            if (response.IsSuccessStatusCode)
            {
                last = await response.Content.ReadFromJsonAsync<HelperDto>();
                if (last != null && predicate(last))
                    return last;
            }
            await Task.Delay(100);
        }

        throw new Xunit.Sdk.XunitException(
            $"Helper {helperId} never satisfied the predicate. Last seen: "
            + $"value={last?.ValueJson ?? "<none>"} status={last?.LastEvaluationStatus ?? "<none>"} "
            + $"detail={last?.LastEvaluationDetail ?? "<none>"}");
    }
}
