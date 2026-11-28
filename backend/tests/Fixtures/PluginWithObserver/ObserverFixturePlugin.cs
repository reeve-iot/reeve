using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;

namespace Reeve.Plugins.ObserverFixture;

/// <summary>The registration the host reaches the factory through; an assembly declaring factories and no
/// registration contributes no plugin type at all.</summary>
public sealed class ObserverFixtureRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new ObserverFixtureFactory()];
}

/// <summary>A minimal adapter plugin that ingests, observes and checkpoints one counter per sensor. Its broken
/// variants build from this source, each switched on at build time, and none of their code is in the honest one.</summary>
public sealed class ObserverFixtureFactory : IPluginFactory
{
    /// <summary>The workload this fixture declares, so the end-to-end tier has an instance to dial and command.</summary>
    public const string WorkloadId = "observer-fixture-adapter";

    public string PluginTypeId => "observer-fixture";
    public string DisplayName => "Observer Fixture";
    public string Description => "Ingests sensorReading frames, observes them on every other replica, and checkpoints the result.";
    public PluginCategory Category => PluginCategory.Input;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    // The end-to-end tier needs the instance and its token without an operator clicking through consent, which
    // is what IsSystem plus a bundled deployment buys; the image is never pulled under the manual provider.
    public bool IsSystem => true;

    public IReadOnlyList<string> RequestedPermissions =>
        [PluginPermissions.WorkloadsDeploy, PluginPermissions.WorkloadsCommand, PluginPermissions.HttpEndpoints];

    public string? DeploymentManifestJson => $$"""
    {
      "schemaVersion": 1,
      "workloads": [
        {
          "id": "{{WorkloadId}}",
          "displayName": "Observer Fixture Adapter",
          "image": {
            "ref": "registry.invalid/reeve/observer-fixture-adapter",
            "digest": "sha256:0000000000000000000000000000000000000000000000000000000000000000"
          },
          "kind": "single-node",
          "health": { "mode": "adapter-session" },
          "extensions": { "reeve": { "protocol": { "version": "1", "minSupported": "1" } } }
        }
      ]
    }
    """;

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        => new ObserverFixturePlugin(host);
}

internal sealed class ObserverFixturePlugin(IPluginHostServices host)
    : IHttpEndpointPlugin, IAdapterDataFrameIngestor, IAdapterTelemetryIngestor, IAdapterObservationConsumer
#if !OBSERVER_NO_CHECKPOINT
    , IAdapterObservationCheckpointSource
#endif
{
    /// <summary>The private DATA kind this plugin claims; the gateway routes nothing else to it.</summary>
    public const string SensorKind = "sensorReading";

    /// <summary>The well-known state kind, named here because an observation carries it as a frame kind string.</summary>
    public const string StateKind = "state";

#if OBSERVER_FAULTING
    private const string FaultingSensor = "fault";
#endif

    /// <summary>How long the command path waits for this replica to catch up with the owner before translating.</summary>
    private static readonly TimeSpan CatchUpTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);

    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly Lock _lock = new();
    private readonly SortedDictionary<string, long> _sensors = new(StringComparer.Ordinal);
    private long _applied;

    // Learned from whichever of the two the host calls first, so the command path has an instance id to ask
    // about without the caller supplying one; a request may still name one explicitly.
    private Guid _instanceId;

    public IReadOnlySet<string> ObservedDataKinds => new HashSet<string>(StringComparer.Ordinal) { SensorKind };

    public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.State;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        host.Logger.LogDebug("Observer fixture started.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UnixEpoch);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task IngestAdapterDataFrameAsync(string dataKind, string payloadJson, CancellationToken cancellationToken = default)
    {
#if OBSERVER_FAULTING
        // The fault this variant exists for: the owner's ingestor throws on one frame, before applying it.
        if (Read(payloadJson).Sensor == FaultingSensor) throw new InvalidOperationException("The fixture refuses this frame.");
#endif
        Apply(dataKind, payloadJson);
        return Task.CompletedTask;
    }

    /// <summary>The discovered frame the owner turns into a device source, which is what makes this instance
    /// readable through the physical-device diagnostics endpoint on every replica.</summary>
    public Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default)
        => host.DeviceEvents.DeviceDiscoveredAsync(
            new DiscoveredUnknownDevice(message.ExternalId, message.FriendlyName ?? message.ExternalId, SourceTopic: null),
            cancellationToken);

    public Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
    {
        ApplyState(message.ExternalId, ValueOf(message.Telemetry));
        return host.DeviceEvents.DeviceStateChangedAsync(
            message.ExternalId, JsonSerializer.Serialize(message.Telemetry, CamelCase), cancellationToken);
    }

    public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
    {
#if OBSERVER_SLOW
        // The stall this variant exists to be caught for: an observer that never finishes applying a frame.
        return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, ct));
#else
        Remember(observation.Instance.InstanceId);
#if OBSERVER_EFFECTFUL
        RaiseTheEventTheOwnerAlreadyRaised(observation);
#endif
#if OBSERVER_DRIFTING
        ApplyDifferently(observation.FrameKind, observation.PayloadJson);
#else
        Apply(observation.FrameKind, observation.PayloadJson);
#endif
        return ValueTask.CompletedTask;
#endif
    }

    public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
    {
        Remember(gap.Instance.InstanceId);
        return ValueTask.CompletedTask;
    }

#if !OBSERVER_NO_CHECKPOINT
#if OBSERVER_CONSTANT_CHECKPOINT
    /// <summary>The constant this variant exists to be caught for: a checkpoint that answers the same before and
    /// after the frames, so comparing the two sides compares nothing.</summary>
    public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct) =>
        ValueTask.FromResult<AdapterObservationCheckpoint?>(
            new AdapterObservationCheckpoint("""{"applied":0,"sensors":{}}""", Complete: true));
#else
    public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct)
    {
        lock (_lock)
        {
            var sensors = new JsonObject();
            foreach (var (sensor, value) in _sensors) sensors[sensor] = JsonValue.Create(value);
            var state = new JsonObject { ["applied"] = JsonValue.Create(_applied), ["sensors"] = sensors };
            return ValueTask.FromResult<AdapterObservationCheckpoint?>(
                new AdapterObservationCheckpoint(state.ToJsonString(), Complete: true));
        }
    }
#endif

    public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct)
    {
        var state = JsonNode.Parse(checkpointJson)?.AsObject();
        lock (_lock)
        {
            _sensors.Clear();
            _applied = state?["applied"]?.GetValue<long>() ?? 0;
            if (state?["sensors"] is JsonObject sensors)
                foreach (var (sensor, value) in sensors)
                    _sensors[sensor] = value?.GetValue<long>() ?? 0;
        }
        return ValueTask.CompletedTask;
    }
#endif

    /// <summary>The one state application the ingestor and the observer share, as the authoring guide asks.</summary>
    private void Apply(string kind, string payloadJson)
    {
        if (string.Equals(kind, StateKind, StringComparison.Ordinal))
        {
            var (externalId, stateValue) = ReadState(payloadJson);
            if (externalId is not null) ApplyState(externalId, stateValue);
            return;
        }

        if (!string.Equals(kind, SensorKind, StringComparison.Ordinal)) return;
        var (sensor, value) = Read(payloadJson);
        if (sensor is null) return;
        ApplyState(sensor, value);
    }

    /// <summary>The single mutation both frame shapes funnel into, so the owner and every observer write the
    /// same state for the same frame.</summary>
    private void ApplyState(string key, long value)
    {
        lock (_lock)
        {
            _sensors[key] = value;
            _applied++;
        }
    }

    private void Remember(Guid instanceId)
    {
        if (instanceId != Guid.Empty) _instanceId = instanceId;
    }

#if OBSERVER_DRIFTING
    /// <summary>The drift this variant exists to be caught for: the same frame, a different resulting state.</summary>
    private void ApplyDifferently(string kind, string payloadJson)
    {
        if (!string.Equals(kind, SensorKind, StringComparison.Ordinal)) return;
        var (sensor, value) = Read(payloadJson);
        if (sensor is null) return;
        lock (_lock)
        {
            _sensors[sensor] = value * 10;
            _applied++;
        }
    }
#endif

#if OBSERVER_EFFECTFUL
    /// <summary>The effect this variant exists to be caught for, swallowed on purpose: the kit must still see it.</summary>
    private void RaiseTheEventTheOwnerAlreadyRaised(AdapterObservation observation)
    {
        try
        {
            host.DeviceEvents.DeviceStateChangedAsync(observation.MessageId, observation.PayloadJson, CancellationToken.None);
        }
        catch (Exception)
        {
        }
    }
#endif

    /// <summary>Two routes: the state this replica holds, and the command path the end-to-end run exercises.</summary>
    public async Task<HttpEndpointResponse> HandleRequestAsync(HttpEndpointRequest request, CancellationToken ct)
    {
        var path = request.Path.Trim('/');
        if (string.Equals(path, "state", StringComparison.Ordinal)) return Json(200, StateJson());
        if (!string.Equals(path, "translate", StringComparison.Ordinal)) return Json(404, new JsonObject { ["error"] = "no such route" });

        var body = Parse(request.Body);
        var externalId = body?["externalId"]?.GetValue<string>();
        if (externalId is null) return Json(400, new JsonObject { ["error"] = "externalId is required" });
        if (Guid.TryParse(body?["instanceId"]?.GetValue<string>(), out var named)) Remember(named);
        if (_instanceId == Guid.Empty) return Json(409, new JsonObject { ["error"] = "no workload instance is known yet" });

        // Read before the catch-up as well as after, so a caller can tell what the CALL fetched apart from
        // what a background round had already delivered; the frame count is what measures that, not a value.
        long? before;
        long appliedBefore;
        lock (_lock)
        {
            before = _sensors.TryGetValue(externalId, out var held) ? held : null;
            appliedBefore = _applied;
        }

        // The rule the authoring guide states: wait for what the owner had assigned, then translate against
        // state only when this replica's view is one you may trust.
        var view = host.TryGet<IWorkloadObservationView>();
        var freshness = view is null
            ? new ObservationFreshness(ObservationAvailability.Unavailable, Complete: false, BehindOwner: null, OwnerPaused: false)
            : await view.CatchUpAsync(_instanceId, CatchUpTimeout, ct);
        var trusted = freshness.Availability == ObservationAvailability.Local
            || (freshness.Availability == ObservationAvailability.Replicated && freshness.Complete && !freshness.OwnerPaused);

        long? value;
        long applied;
        lock (_lock)
        {
            value = _sensors.TryGetValue(externalId, out var after) ? after : null;
            applied = _applied;
        }

        var answer = new JsonObject
        {
            ["instanceId"] = _instanceId.ToString(),
            ["valueBefore"] = before,
            ["appliedBefore"] = appliedBefore,
            ["applied"] = applied,
            ["availability"] = freshness.Availability.ToString(),
            ["complete"] = freshness.Complete,
            ["ownerPaused"] = freshness.OwnerPaused,
            ["behindOwnerMs"] = freshness.BehindOwner is { } behind ? (long)behind.TotalMilliseconds : null,
            ["trusted"] = trusted,
            ["externalId"] = externalId,
            ["value"] = value,
        };

        if (!trusted || value is null)
        {
            answer["outcome"] = "NotTranslated";
            return Json(200, answer);
        }

        var sender = host.TryGet<IWorkloadCommandSender>();
        if (sender is null)
        {
            answer["outcome"] = "NoCommandSender";
            return Json(200, answer);
        }

        var payload = new JsonObject { ["externalId"] = externalId, ["value"] = value }.ToJsonString();
        var result = await sender.SendAdapterCommandAndAwaitAsync(
            ObserverFixtureFactory.WorkloadId,
            new AdapterCommand("setValue", Guid.NewGuid(), payload),
            CommandTimeout,
            ct);

        answer["outcome"] = result.Outcome.ToString();
        answer["commandPayload"] = payload;
        answer["responsePayload"] = result.Response?.PayloadJson;
        answer["responseSuccess"] = result.Response?.Success;
        return Json(200, answer);
    }

    private JsonObject StateJson()
    {
        lock (_lock)
        {
            var sensors = new JsonObject();
            foreach (var (sensor, value) in _sensors) sensors[sensor] = JsonValue.Create(value);
            return new JsonObject
            {
                // Named for what the host actually hands a plugin here: the same value on every replica,
                // so the run tells the three apart by the port it asked, never by this.
                ["pluginHostReplicaId"] = host.ReplicaId,
                ["instanceId"] = _instanceId.ToString(),
                ["applied"] = JsonValue.Create(_applied),
                ["sensors"] = sensors,
            };
        }
    }

    private static HttpEndpointResponse Json(int status, JsonObject body) =>
        new(status, new Dictionary<string, string>(StringComparer.Ordinal) { ["Content-Type"] = "application/json" },
            body.ToJsonString());

    private static JsonObject? Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try { return JsonNode.Parse(body)?.AsObject(); }
        catch (JsonException) { return null; }
    }

    /// <summary>The state frame as it reaches an observer: the wire payload of a DeviceStateMessage, verbatim.</summary>
    private static (string? ExternalId, long Value) ReadState(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, 0);
            var externalId = root.TryGetProperty("externalId", out var e) ? e.GetString() : null;
            var value = root.TryGetProperty("telemetry", out var telemetry)
                && telemetry.ValueKind == JsonValueKind.Object
                && telemetry.TryGetProperty("value", out var v)
                && v.TryGetInt64(out var parsed) ? parsed : 0;
            return (externalId, value);
        }
        catch (JsonException)
        {
            return (null, 0);
        }
    }

    private static long ValueOf(IDictionary<string, object>? telemetry)
    {
        if (telemetry is null || !telemetry.TryGetValue("value", out var raw) || raw is null) return 0;
        return raw switch
        {
            long l => l,
            int i => i,
            double d => (long)d,
            JsonElement element when element.TryGetInt64(out var parsed) => parsed,
            _ => long.TryParse(raw.ToString(), out var text) ? text : 0,
        };
    }

    private static (string? Sensor, long Value) Read(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, 0);
            var sensor = root.TryGetProperty("sensor", out var s) ? s.GetString() : null;
            var value = root.TryGetProperty("value", out var v) && v.TryGetInt64(out var parsed) ? parsed : 0;
            return (sensor, value);
        }
        catch (JsonException)
        {
            return (null, 0);
        }
    }
}
