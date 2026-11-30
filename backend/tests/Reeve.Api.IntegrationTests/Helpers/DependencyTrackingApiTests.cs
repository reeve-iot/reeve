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

        ResumeWorker();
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
        ResumeWorker();
    }

    private T GetService<T>() where T : notnull
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<T>();
    }

    private InfrastructureDeviceStateFeed GetStateFeed()
        => _factory.Services.GetRequiredService<InfrastructureDeviceStateFeed>();

    private HelperEvaluationWorker GetWorker()
        => _factory.Services.GetRequiredService<HelperEvaluationWorker>();

    private HelperEvaluationQueue GetQueue()
        => _factory.Services.GetRequiredService<HelperEvaluationQueue>();

    private void SuspendWorker() => GetWorker().SuspendForTest();
    private void ResumeWorker() => GetWorker().ResumeForTest();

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
        return JsonSerializer.SerializeToDocument(sensor, typeof(SensorDevice), wire);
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

    private async Task WaitForWorkerEvaluationsAsync(
        Guid helperId, long atLeast, Guid? deviceId = null, string deviceName = "kitchen", TimeSpan? timeout = null)
    {
        var worker = GetWorker();
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        long observed;
        while ((observed = worker.GetEvaluationsForHelper(helperId)) < atLeast)
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new Xunit.Sdk.XunitException(
                    $"Timed out waiting for helper {helperId} to reach {atLeast} worker evaluation(s); "
                    + $"the worker recorded {observed}. "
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
            var worker = GetWorker();
            var queue = GetQueue();

            sb.Append("[diag] poll{").Append(_lastWaitOutcome).Append('}');
            sb.Append(" clock=").Append(_factory.Clock.UtcNow.ToString("O"));
            sb.Append(" queueDepth=").Append(queue.Count);
            sb.Append(" queueDropped=").Append(queue.DroppedCount);
            sb.Append(" workerPaused=").Append(worker.PauseForTest);
            sb.Append(" evalsForHelper=").Append(worker.GetEvaluationsForHelper(helperId));
            sb.Append(" totalEvals=").Append(worker.TotalEvaluations);
            sb.Append(" resolvedDeviceName=").Append(await ReeveApiFactory.ReadDeviceNameAsync(_factory.Services, deviceId) ?? "<null>");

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
                  .Append(" state=").Append(d.CurrentState?.RawPayloadJson.RootElement.GetRawText() ?? "<null>")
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

        await WaitForWorkerEvaluationsAsync(helperDto!.Id, atLeast: 1, deviceId);
        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMilliseconds(200);

        await PublishDeviceSnapshotAsync(deviceId, "{\"temperature\": 20}");

        await WaitForWorkerEvaluationsAsync(helperDto.Id, atLeast: 2, deviceId);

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

        await WaitForWorkerEvaluationsAsync(helperDto.Id, atLeast: 3, deviceId);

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

        await PublishDeviceSnapshotAsync(deviceId, "{\"temperature\": 20}");
        var initial = await WaitForHelperAsync(helperDto!.Id, h => h.ValueJson == "false");
        initial.Should().NotBeNull("helper should evaluate to false at temp 20");

        var initialUpdateTime = initial!.UpdatedAtUtc;

        var workerEvalsBefore = GetWorker().GetEvaluationsForHelper(helperDto!.Id);

        _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMilliseconds(200);

        await UpdateSensorAsync(deviceId, 20.1, "bedroom");
        await PublishDeviceSnapshotAsync(deviceId, "{\"temperature\": 20.1}");

        await Task.Delay(500);

        var workerEvalsAfter = GetWorker().GetEvaluationsForHelper(helperDto!.Id);
        workerEvalsAfter.Should().BeGreaterThan(workerEvalsBefore,
            "worker must re-evaluate when device state changes");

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

    [Fact]
    public Task Torrent_of_device_events_debounced_to_at_most_10_evaluations() =>
        AssertTorrentIsDebouncedAsync(
            "sensor_f7", "torrent_helper", "jsonPath(${deviceRaw.sensor_f7}, \"$.v\", \"Int\") > 500", HelperEvaluationStatus.Ok);

    [Fact]
    public Task twin_Torrent_of_device_events_for_a_failing_helper_is_debounced_to_the_same_bound() =>
        AssertTorrentIsDebouncedAsync(
            "sensor_f7b", "failing_torrent_helper", "jsonPath(${deviceRaw.sensor_f7b}, \"$.missing\", \"Int\") > 500",
            HelperEvaluationStatus.UnresolvedReference);

    private async Task AssertTorrentIsDebouncedAsync(string deviceName, string helperName, string expression, HelperEvaluationStatus expectedStatus)
    {
        const int debounceMs = 200;
        const int numWindows = 5;
        const int eventsPerWindow = 200;

        var deviceId = await CreateDeviceWithStateAsync(deviceName, "{\"v\": 0}");
        var (createResp, helperDto) = await CreateExpressionHelperAsync(
            helperName,
            expression,
            debounceMs: debounceMs);
        createResp.StatusCode.Should().Be(HttpStatusCode.Created);

        var worker = GetWorker();
        var queue = GetQueue();
        (await WaitForHelperAsync(helperDto!.Id, h => h.LastEvaluationStatus == expectedStatus.ToString()))
            .Should().NotBeNull("the creation-time evaluation must settle before the torrent starts");
        await worker.WhenTrailingIdleForTest().WaitAsync(TorrentBound);
        var evalsBefore = worker.GetEvaluationsForHelper(helperDto.Id);

        var gate = new TrailingPassGate();
        worker.DelayForTest = gate.DelayAsync;
        try
        {
            var feed = GetStateFeed();
            for (int w = 0; w < numWindows; w++)
            {
                _factory.Clock.UtcNow = _factory.Clock.UtcNow.AddMilliseconds(debounceMs + 10);

                for (int i = 0; i < eventsPerWindow; i++)
                {
                    await UpdateDeviceStateAsync(deviceId, "{\"v\":" + (w * eventsPerWindow + i) + "}", deviceName);
                    await feed.PublishAsync(new DeviceStateSnapshot(
                        LogicalDeviceId: deviceId,
                        SourceId: $"sensor-f7-{w}-{i}",
                        StateJson: "{\"v\":" + (w * eventsPerWindow + i) + "}",
                        CapturedAtUtc: _factory.Clock.UtcNow), CancellationToken.None);
                }

                await gate.Holding.WaitAsync(TorrentBound);
                await WaitForQueueDrainedAsync(queue);
                gate.ReleaseHeld();
            }
        }
        finally
        {
            gate.Open();
            worker.DelayForTest = Task.Delay;
        }

        await WaitForQueueDrainedAsync(queue);
        await worker.WhenTrailingIdleForTest().WaitAsync(TorrentBound);

        var actualEvals = worker.GetEvaluationsForHelper(helperDto.Id) - evalsBefore;

        actualEvals.Should().BeInRange(numWindows, 2 * numWindows,
            $"{eventsPerWindow} events inside one {debounceMs} ms window cost at most its leading and its trailing evaluation, " +
            "however long the torrent takes to publish, and every window ends in a trailing evaluation");

        var finalState = await _client.GetFromJsonAsync<HelperDto>($"api/helpers/{helperDto.Id}");
        finalState!.LastEvaluationStatus.Should().Be(expectedStatus.ToString(),
            "the helper must end in the status that makes this the success or the failure variant");
    }

    private static readonly TimeSpan TorrentBound = TimeSpan.FromSeconds(30);

    private static async Task WaitForQueueDrainedAsync(HelperEvaluationQueue queue)
    {
        var deadline = DateTime.UtcNow + TorrentBound;
        while (queue.Count > 0)
        {
            if (DateTime.UtcNow >= deadline)
                throw new Xunit.Sdk.XunitException($"The helper evaluation queue still holds {queue.Count} request(s).");
            await Task.Delay(25);
        }
    }

    private sealed class TrailingPassGate
    {
        private readonly object _sync = new();
        private readonly List<TaskCompletionSource> _held = [];
        private TaskCompletionSource _holding = NewSignal();
        private bool _open;

        public Task Holding
        {
            get
            {
                lock (_sync)
                    return _holding.Task;
            }
        }

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            lock (_sync)
            {
                if (_open)
                    return Task.CompletedTask;
                var pass = NewSignal();
                _held.Add(pass);
                _holding.TrySetResult();
                return pass.Task.WaitAsync(cancellationToken);
            }
        }

        public void ReleaseHeld()
        {
            lock (_sync)
            {
                foreach (var pass in _held)
                    pass.TrySetResult();
                _held.Clear();
                _holding = NewSignal();
            }
        }

        public void Open()
        {
            lock (_sync)
                _open = true;
            ReleaseHeld();
        }

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [Fact]
    public async Task Queue_overflow_with_suspended_worker_drops_at_least_5000_items()
    {
        SuspendWorker();
        await Task.Delay(200);

        var queue = GetQueue();

        var droppedBefore = queue.DroppedCount;

        try
        {
            var helperId = Guid.NewGuid();
            var now = _factory.Clock.UtcNow;

            for (int i = 0; i < 15_000; i++)
            {
                queue.Enqueue(new HelperEvaluationRequest(helperId, HelperTriggerSource.Device, now));
            }

            var dropped = queue.DroppedCount - droppedBefore;
            dropped.Should().BeGreaterThanOrEqualTo(4_990,
                "enqueuing 15 000 items into a 10 000-capacity DropOldest queue " +
                "must drop at least 4 990 (allowing for up to 10 worker threads that may " +
                "have each dequeued one item before suspension took full effect)");
        }
        finally
        {
            queue.DrainForTest();
            ResumeWorker();
        }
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
