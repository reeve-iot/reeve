using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Devices.Grains;
using Reeve.Infrastructure.Devices.Reconciling;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;

namespace Reeve.Api.IntegrationTests.Helpers;

[Collection("IntegrationTests")]
public sealed class DependencyTrackingApiTests : IAsyncLifetime, IDisposable
{
    private readonly ReeveApiFactory _factory;
    private readonly HttpClient _client;
    private readonly Guid _defaultUserId = TestAuthHandler.UserId;

    public DependencyTrackingApiTests(ReeveApiFactory factory)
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

    public void Dispose()
    {
        TestAuthHandler.UserId = _defaultUserId;
    }

    private T GetService<T>() where T : notnull
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<T>();
    }

    private InfrastructureDeviceStateFeed GetStateFeed()
        => _factory.Services.GetRequiredService<InfrastructureDeviceStateFeed>();

    private int EvaluationsOf(Guid helperId)
        => _factory.Services.GetRequiredService<CountingHelperEvaluator>().EndedFor(helperId);

    private async Task<Guid> CreateDeviceWithStateAsync(
        string friendlyName,
        string stateJson,
        string deviceType = "Sensor")
    {
        var pluginId = await _factory.CreatePluginInstanceAsync("virtual-devices", "VD " + friendlyName);
        var deviceId = await _factory.CreateLogicalDeviceAsync(deviceType, friendlyName, null, pluginId, "ext-" + friendlyName);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var doc = JsonDocument.Parse(stateJson);
            var device = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == deviceId);
            var sourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
            db.DeviceCurrentStates.Add(new DeviceCurrentState(sourceId, doc, _factory.Clock.UtcNow, _factory.Clock.UtcNow));
            await db.SaveChangesAsync();
        }

        await _factory.WaitForDeviceNameAsync(deviceId, friendlyName);

        return deviceId;
    }

    private async Task<Guid> CreateSensorAsync(string friendlyName, double celsius)
    {
        var pluginId = await _factory.CreatePluginInstanceAsync("virtual-devices", "VD " + friendlyName);
        var deviceId = await _factory.CreateLogicalDeviceAsync("Sensor", friendlyName, null, pluginId, "ext-" + friendlyName);
        var descriptor = new CapabilityAvailabilityDescriptor(DeviceType.Sensor,
            [new CapabilityAvailability("sensor.temperature", CapabilityKind.Number, false, "Temperature")]);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var device = await db.LogicalDevices.Include(d => d.Sources).SingleAsync(d => d.Id == deviceId);
            var sourceId = device.Sources.First(s => s.Id == device.ActiveSourceId).Id;
            db.DeviceCurrentStates.Add(new DeviceCurrentState(
                sourceId,
                JsonDocument.Parse("{}"),
                _factory.Clock.UtcNow,
                _factory.Clock.UtcNow,
                SensorJson(friendlyName, celsius),
                JsonSerializer.SerializeToDocument(descriptor, CapabilityDescriptorSerialization.Options)));
            await db.SaveChangesAsync();
        }

        await _factory.WaitForDeviceNameAsync(deviceId, friendlyName);
        return deviceId;
    }

    private JsonDocument SensorJson(string friendlyName, double celsius)
    {
        var sensor = new SensorDevice(Guid.NewGuid(), "ext-" + friendlyName, friendlyName, Online: true,
            LastUpdateUtc: _factory.Clock.UtcNow, Temperature: celsius);
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        return JsonSerializer.SerializeToDocument(sensor, wire);
    }

    private async Task UpdateSensorAsync(Guid deviceId, double celsius, string friendlyName)
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var device = await db.LogicalDevices.Include(d => d.Sources).ThenInclude(s => s.CurrentState)
                .SingleAsync(d => d.Id == deviceId);
            device.Sources.First(s => s.Id == device.ActiveSourceId).CurrentState!.Update(
                JsonDocument.Parse("{}"), _factory.Clock.UtcNow, _factory.Clock.UtcNow, SensorJson(friendlyName, celsius));
            await db.SaveChangesAsync();
            await _factory.Services.GetRequiredService<ILiveDeviceStates>().ResetAsync([deviceId]);
        }
    }

    private async Task UpdateDeviceStateAsync(Guid deviceId, string stateJson, string friendlyName)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var device = await db.LogicalDevices
            .Include(d => d.Sources)
            .ThenInclude(s => s.CurrentState)
            .SingleAsync(d => d.Id == deviceId);
        var existing = device.Sources.First(s => s.Id == device.ActiveSourceId).CurrentState;
        if (existing != null)
        {
            var doc = JsonDocument.Parse(stateJson);
            existing.Update(doc, _factory.Clock.UtcNow, _factory.Clock.UtcNow);
            await db.SaveChangesAsync();
            await _factory.Services.GetRequiredService<ILiveDeviceStates>().ResetAsync([deviceId]);
        }

        await _factory.WaitForDeviceNameAsync(deviceId, friendlyName);
    }

    private async Task PublishDeviceSnapshotAsync(Guid deviceId, string stateJson)
    {
        var feed = GetStateFeed();
        var snapshot = new DeviceStateSnapshot(
            LogicalDeviceId: deviceId,
            SourceId: "device-" + deviceId.ToString("N"),
            StateJson: stateJson,
            CapturedAtUtc: _factory.Clock.UtcNow);
        await feed.PublishAsync(snapshot, CancellationToken.None);
    }

    private async Task<(HttpResponseMessage Response, HelperDto? Dto)> CreateExpressionHelperAsync(
        string name,
        string expression,
        int debounceMs = 100,
        Guid? attachedDeviceId = null,
        string resultType = "Boolean")
    {
        var req = new CreateHelperRequest(
            "ExpressionDerived",
            name,
            name + " display",
            "false",
            "{}",
            attachedDeviceId,
            ExpressionBody: expression,
            EvaluationDebounceMs: debounceMs,
            ResultType: resultType);
        var response = await _client.PostAsJsonAsync("api/helpers", req);
        HelperDto? dto = null;
        if (response.IsSuccessStatusCode)
            dto = await response.Content.ReadFromJsonAsync<HelperDto>();
        return (response, dto);
    }

    private async Task<HelperDto?> WaitForHelperAsync(
        Guid helperId,
        Func<HelperDto, bool> predicate,
        TimeSpan? timeout = null)
    {
        var statuses = new Dictionary<HttpStatusCode, int>();
        var attempts = 0;
        string? lastValueJson = null;
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < deadline)
        {
            attempts++;
            var response = await _client.GetAsync($"api/helpers/{helperId}");
            statuses[response.StatusCode] = statuses.GetValueOrDefault(response.StatusCode) + 1;
            if (response.IsSuccessStatusCode)
            {
                var dto = await response.Content.ReadFromJsonAsync<HelperDto>();
                lastValueJson = dto?.ValueJson;
                if (dto != null && predicate(dto))
                {
                    _lastWaitOutcome = $"attempts={attempts} statuses=[{FormatStatuses(statuses)}] lastValue={lastValueJson ?? "<null>"} satisfied=true";
                    return dto;
                }
            }
            await Task.Delay(100);
        }
        _lastWaitOutcome = $"attempts={attempts} statuses=[{FormatStatuses(statuses)}] lastValue={lastValueJson ?? "<null>"} satisfied=false";
        return null;
    }

    private string _lastWaitOutcome = "<no wait yet>";

    private static string FormatStatuses(Dictionary<HttpStatusCode, int> statuses)
        => string.Join(",", statuses.Select(kv => $"{(int)kv.Key}x{kv.Value}"));

    private async Task WaitForEvaluationsAsync(
        Guid helperId, int atLeast, Guid? deviceId = null, string deviceName = "kitchen", TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        int observed;
        while ((observed = EvaluationsOf(helperId)) < atLeast)
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Timed out waiting for helper {helperId} to reach {atLeast} evaluation(s); "
                    + $"it was evaluated {observed} time(s). "
                    + await DescribePipelineStateAsync(helperId, deviceId ?? Guid.Empty, deviceName));
            }
            await Task.Delay(25);
        }
    }

    private async Task<string> DescribePipelineStateAsync(Guid helperId, Guid deviceId, string deviceName)
    {
        var sb = new System.Text.StringBuilder();
        try
        {
            sb.Append("[diag] poll{").Append(_lastWaitOutcome).Append('}');
            sb.Append(" clock=").Append(_factory.Clock.UtcNow.ToString("O"));
            sb.Append(" evalsForHelper=").Append(EvaluationsOf(helperId));
            sb.Append(" resolvedDeviceName=").Append(ReeveApiFactory.ReadDeviceName(_factory.Services, deviceId) ?? "<null>");

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var helper = await db.Helpers.AsNoTracking().FirstOrDefaultAsync(h => h.Id == helperId);
            sb.Append(" dbHelperValue=").Append(helper?.ValueJson ?? "<missing>");
            sb.Append(" dbHelperDebounceMs=").Append(helper?.EvaluationDebounceMs.ToString() ?? "<missing>");
            sb.Append(" dbHelperUpdatedAt=").Append(helper?.UpdatedAtUtc.ToString("O") ?? "<missing>");

            var devices = await db.LogicalDevices.AsNoTracking()
                .Where(d => d.FriendlyName == deviceName)
                .Include(d => d.Sources).ThenInclude(s => s.CurrentState)
                .ToListAsync();
            sb.Append(" devicesNamed'").Append(deviceName).Append("'=").Append(devices.Count);
            foreach (var d in devices)
            {
                sb.Append(" [device ").Append(d.Id.ToString("N")[..8])
                  .Append(" state=").Append(d.CurrentState?.RawPayloadJson?.RootElement.GetRawText() ?? "<null>")
                  .Append(']');
            }
        }
        catch (Exception ex)
        {
            sb.Append(" [diag failed: ").Append(ex.GetType().Name).Append(": ").Append(ex.Message).Append(']');
        }
        return sb.ToString();
    }

    [Fact]
    public async Task Device_state_change_crosses_threshold_helper_transitions_false_to_true()
    {
        var deviceId = await CreateSensorAsync("kitchen", 20);

        var (createResp, helperDto) = await CreateExpressionHelperAsync(
            "temp_above_22",
            "${device.kitchen.sensor.temperature} > 22");
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);

        await WaitForEvaluationsAsync(helperDto!.Id, atLeast: 1, deviceId);
        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMilliseconds(200);

        await PublishDeviceSnapshotAsync(deviceId, "{\"temperature\": 20}");

        await WaitForEvaluationsAsync(helperDto.Id, atLeast: 2, deviceId);

        var afterInitial = await WaitForHelperAsync(helperDto.Id, h => h.ValueJson == "false");
        afterInitial.Should().NotBeNull(
            "the helper must have been evaluated against temperature 20 and settled at false. "
            + await DescribePipelineStateAsync(helperDto.Id, deviceId, "kitchen"));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var deps = await db.HelperExpressionDependencies
                .Where(d => d.HelperId == helperDto.Id)
                .Select(d => d.DependencyKey)
                .ToListAsync();
            deps.Should().Contain("device:kitchen:sensor:temperature",
                "helper depending on kitchen.temperature should have that dep key registered");
        }

        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMilliseconds(200);

        await UpdateSensorAsync(deviceId, 23, "kitchen");
        await PublishDeviceSnapshotAsync(deviceId, "{\"temperature\": 23}");

        await WaitForEvaluationsAsync(helperDto.Id, atLeast: 3, deviceId);

        var result = await WaitForHelperAsync(helperDto.Id, h => h.ValueJson == "true");
        result.Should().NotBeNull("helper must transition to true when temperature crosses 22. "
            + await DescribePipelineStateAsync(helperDto.Id, deviceId, "kitchen"));
        result!.ValueJson.Should().Be("true",
            "${device.kitchen.sensor.temperature} > 22 is true when temperature is 23");
    }

    [Fact]
    public async Task Sub_threshold_device_change_does_not_emit_change_event()
    {
        var deviceId = await CreateSensorAsync("bedroom", 20);
        var (createResp, helperDto) = await CreateExpressionHelperAsync(
            "bedroom_temp_above_22",
            "${device.bedroom.sensor.temperature} > 22");
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);

        await WaitForEvaluationsAsync(helperDto!.Id, atLeast: 1, deviceId, "bedroom");
        var initial = await WaitForHelperAsync(
            helperDto.Id, h => h.ValueJson == "false" && h.LastEvaluationStatus == nameof(HelperEvaluationStatus.Ok));
        initial.Should().NotBeNull("helper should evaluate to false at temp 20");

        var initialUpdateTime = initial!.UpdatedAtUtc;

        var evaluationsBefore = EvaluationsOf(helperDto.Id);

        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMilliseconds(200);

        await UpdateSensorAsync(deviceId, 20.1, "bedroom");
        await PublishDeviceSnapshotAsync(deviceId, "{\"temperature\": 20.1}");

        await WaitForEvaluationsAsync(helperDto.Id, evaluationsBefore + 1, deviceId, "bedroom");

        var helperAfter = await _client.GetFromJsonAsync<HelperDto>($"api/helpers/{helperDto.Id}");
        helperAfter!.ValueJson.Should().Be("false",
            "expression still evaluates to false at temp 20.1 — no change event should fire");
        helperAfter.UpdatedAtUtc.Should().Be(initialUpdateTime,
            "UpdatedAtUtc must not change when evaluation result is unchanged");
    }

    [Fact]
    public async Task Idle_helper_with_no_dependencies_never_evaluates()
    {
        var (createResp, helperDto) = await CreateExpressionHelperAsync(
            "literal_true",
            "1 == 1");
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var depCount = await db.HelperExpressionDependencies
                .Where(d => d.HelperId == helperDto!.Id)
                .CountAsync();
            depCount.Should().Be(0,
                "literal-only expression has no device/helper dependencies");
        }

        var settled = await WaitForHelperAsync(helperDto!.Id, h => h.ValueJson == "true");
        settled.Should().NotBeNull("the helper is evaluated once on creation (1 == 1 → true)");
        var updatedAtBaseline = settled!.UpdatedAtUtc;

        var unrelatedDeviceId = Guid.NewGuid();
        var feed = GetStateFeed();
        for (int i = 0; i < 10; i++)
        {
            await feed.PublishAsync(new DeviceStateSnapshot(
                LogicalDeviceId: unrelatedDeviceId,
                SourceId: "unrelated-" + i,
                StateJson: "{\"v\":" + i + "}",
                CapturedAtUtc: _factory.Clock.UtcNow), CancellationToken.None);
        }

        await Task.Delay(500);

        var helperAfter = await _client.GetFromJsonAsync<HelperDto>($"api/helpers/{helperDto.Id}");

        helperAfter!.UpdatedAtUtc.Should().Be(updatedAtBaseline,
            "idle helper is never re-enqueued by unrelated device events");
        helperAfter.ValueJson.Should().Be("true",
            "value stays at the creation-eval result; no re-evaluation occurs");
    }

    [Fact]
    public async Task Cyclic_helper_save_returns_422_with_helper_cycle_body()
    {
        var (createB, helperB) = await CreateExpressionHelperAsync("cycle_helper_b", "1 > 0");
        createB.StatusCode.Should().Be(HttpStatusCode.Created);
        var (createA, _) = await CreateExpressionHelperAsync("cycle_helper_a", "${helper.cycle_helper_b} == true");
        createA.StatusCode.Should().Be(HttpStatusCode.Created);

        var update = await _client.PutAsJsonAsync(
            $"api/helpers/{helperB!.Id}",
            new UpdateHelperRequest("cycle_helper_b display", null, ExpressionBody: "${helper.cycle_helper_a} == true"));

        update.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity,
            "saving helper B so that it would create a cycle must return 422");

        var body = await update.Content.ReadAsStringAsync();
        body.Should().Contain("helper_cycle",
            "response body must contain 'helper_cycle' error code");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var b = await db.Helpers.AsNoTracking().SingleAsync(h => h.Name == "cycle_helper_b");
            b.ExpressionBody.Should().Be("1 > 0", "a cyclic helper save must not persist");
        }
    }

    [Theory]
    [InlineData("$.v", HelperEvaluationStatus.Ok)]
    [InlineData("$.missing", HelperEvaluationStatus.UnresolvedReference)]
    public async Task A_torrent_of_device_events_costs_one_evaluation_per_debounce(string path, HelperEvaluationStatus expectedStatus)
    {
        const string deviceName = "sensor_f7";
        const int debounceMs = 500;
        const int events = 300;

        var deviceId = await CreateDeviceWithStateAsync(deviceName, "{\"v\": 0}");
        var (createResp, helperDto) = await CreateExpressionHelperAsync(
            "torrent_helper",
            $"jsonPath(${{deviceRaw.{deviceName}}}, \"{path}\", \"Int\") >= {events}",
            debounceMs: debounceMs);
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);
        await WaitForEvaluationsAsync(helperDto!.Id, atLeast: 1, deviceId, deviceName);

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var evaluationsBefore = EvaluationsOf(helperDto.Id);
        for (var i = 1; i <= events; i++)
        {
            var state = "{\"v\":" + i + "}";
            await UpdateDeviceStateAsync(deviceId, state, deviceName);
            await PublishDeviceSnapshotAsync(deviceId, state);
        }

        var expectedValue = expectedStatus == HelperEvaluationStatus.Ok ? "true" : helperDto.ValueJson.Trim();
        (await WaitForHelperAsync(helperDto.Id, h => h.ValueJson.Trim() == expectedValue && h.LastEvaluationStatus == expectedStatus.ToString()))
            .Should().NotBeNull("the last evaluation reads the last state. " + await DescribePipelineStateAsync(helperDto.Id, deviceId, deviceName));

        await WaitForEvaluationsAsync(helperDto.Id, evaluationsBefore + 1, deviceId, deviceName);

        var evaluations = EvaluationsOf(helperDto.Id) - evaluationsBefore;
        var windows = (int)(elapsed.ElapsedMilliseconds / debounceMs) + 1;
        evaluations.Should().BeLessThanOrEqualTo(windows + 1);
    }

    [Fact]
    public async Task Cascade_helper_chain_reevaluates_in_order_when_device_changes()
    {
        var deviceId = await CreateSensorAsync("lounge", 20);

        var (createA, helperA) = await CreateExpressionHelperAsync(
            "lounge_warm",
            "${device.lounge.sensor.temperature} > 22");
        createA.StatusCode.Should().Be(HttpStatusCode.Created);

        var (createB, helperB) = await CreateExpressionHelperAsync(
            "lounge_warm_copy",
            "${helper.lounge_warm}");
        createB.StatusCode.Should().Be(HttpStatusCode.Created);

        await PublishDeviceSnapshotAsync(deviceId, "{\"temperature\": 20}");
        var initialA = await WaitForHelperAsync(helperA!.Id, h => h.ValueJson == "false");
        initialA.Should().NotBeNull("helper A should evaluate to false at temp 20");

        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMilliseconds(300);

        await UpdateSensorAsync(deviceId, 25, "lounge");
        await PublishDeviceSnapshotAsync(deviceId, "{\"temperature\": 25}");

        var resultA = await WaitForHelperAsync(helperA.Id, h => h.ValueJson == "true",
            timeout: TimeSpan.FromSeconds(15));
        resultA.Should().NotBeNull("cascade: helper A must re-evaluate when device D changes");
        resultA!.ValueJson.Should().Be("true");

        var resultB = await WaitForHelperAsync(helperB!.Id, h => h.ValueJson == "true",
            timeout: TimeSpan.FromSeconds(15));
        resultB.Should().NotBeNull("cascade: helper B must re-evaluate after helper A changes");
        resultB!.ValueJson.Should().Be("true",
            "cascade: ${helper.lounge_warm} must mirror helper A's true value");
    }

    [Fact]
    public async Task DeviceNameResolution_helper_fires_when_device_changes_using_friendly_name()
    {
        const string friendlyName = "outdoor_sensor";
        var deviceId = await CreateSensorAsync(friendlyName, 10);

        var (createResp, helperDto) = await CreateExpressionHelperAsync(
            "outdoor_warm",
            "${device.outdoor_sensor.sensor.temperature} > 15");
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var deps = await db.HelperExpressionDependencies
                .Where(d => d.HelperId == helperDto!.Id)
                .Select(d => d.DependencyKey)
                .ToListAsync();
            deps.Should().Contain("device:outdoor_sensor:sensor:temperature",
                "DeviceNameResolution: dependency key must use the device friendly name");
        }

        await PublishDeviceSnapshotAsync(deviceId, "{\"temperature\": 10}");
        await WaitForHelperAsync(helperDto!.Id, h => h.ValueJson == "false");

        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMilliseconds(200);

        await UpdateSensorAsync(deviceId, 20, friendlyName);
        await PublishDeviceSnapshotAsync(deviceId, "{\"temperature\": 20}");

        var result = await WaitForHelperAsync(helperDto.Id, h => h.ValueJson == "true",
            timeout: TimeSpan.FromSeconds(10));
        result.Should().NotBeNull(
            "DeviceNameResolution: helper must fire when device changes; the device state must translate GUID -> friendly name");
        result!.ValueJson.Should().Be("true");
    }
}
