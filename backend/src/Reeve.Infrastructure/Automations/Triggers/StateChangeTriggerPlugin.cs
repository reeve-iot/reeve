using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reeve.Application.Abstractions;
using Reeve.Application.Devices.Canonical;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Helpers;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Automations.Triggers;

public sealed partial class StateChangeTriggerPlugin(
    IDeviceStateFeed stateFeed,
    IReadOnlyDictionary<string, string> config,
    IServiceScopeFactory? scopeFactory = null,
    ISystemClock? clock = null,
    TimeSpan staleTtl = default,
    ILogger<StateChangeTriggerPlugin>? logger = null,
    TimeSpan sourceTimeWindow = default) : ITriggerPlugin
{
    private const string HelperSourceIdPrefix = "helper:";

    private readonly ISystemClock? _clock = clock;
    private readonly TimeSpan _staleTtl = staleTtl;
    private readonly TimeSpan _sourceTimeWindow = sourceTimeWindow;
    private readonly ILogger<StateChangeTriggerPlugin>? _logger = logger;

    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private TriggerContext? _context;
    private Guid _deviceId;
    private Guid _helperId;
    private bool _isHelper;
    private string? _capabilityKey;
    private string? _canonicalCapabilityKey;
    private StateChangeValue _fromValue = StateChangeValue.Of(null, StateChangeValueForm.Text);
    private StateChangeValue _toValue = StateChangeValue.Of(null, StateChangeValueForm.Text);
    private string _operator = StateChangeComparison.Equal;
    private bool _configRefused;
    private string? _lastValue;
    private bool _initialized;
    private (Guid Source, long Version)? _seenWrite;

    public Task StartAsync(TriggerContext context, CancellationToken cancellationToken)
    {
        _context = context;
        if (config.TryGetValue("helperId", out var helperIdString) && Guid.TryParse(helperIdString, out var parsedHelperId))
        {
            _isHelper = true;
            _helperId = parsedHelperId;
        }
        else
        {
            _isHelper = false;
            _deviceId = Guid.Parse(config["deviceId"]);
        }
        _capabilityKey = config.GetValueOrDefault("capabilityKey") ?? (_isHelper ? "value" : null);
        _canonicalCapabilityKey = _isHelper ? null : config.GetValueOrDefault("canonicalCapabilityKey");
        var form = _isHelper
            ? StateChangeValueForm.HelperJson
            : StateChangeValue.FormOfCapability(_canonicalCapabilityKey);
        _fromValue = StateChangeValue.Of(config.GetValueOrDefault("fromValue"), form);
        _toValue = StateChangeValue.Of(config.GetValueOrDefault("toValue"), form);
        ResolveOperator(config.GetValueOrDefault(StateChangeComparison.OperatorConfigKey));

        Subscribe();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Unsubscribe();
        return Task.CompletedTask;
    }

    private void Subscribe()
    {
        if (stateFeed is IDeviceStateWriteFeed writeFeed) writeFeed.Subscribe(OnStateChangedAsync);
        else stateFeed.Subscribe(OnStateChangedAsync);
    }

    private void Unsubscribe()
    {
        if (stateFeed is IDeviceStateWriteFeed writeFeed) writeFeed.Unsubscribe(OnStateChangedAsync);
        else stateFeed.Unsubscribe(OnStateChangedAsync);
    }

    private Task OnStateChangedAsync(DeviceStateSnapshot snapshot, CancellationToken cancellationToken) =>
        OnStateChangedAsync(snapshot, null, cancellationToken);

    private async Task OnStateChangedAsync(DeviceStateSnapshot snapshot, DeviceStateWrite? write, CancellationToken cancellationToken)
    {
        bool edge;
        await _stateLock.WaitAsync(cancellationToken);
        try
        {
            edge = await DetectEdgeAsync(snapshot, write, cancellationToken);
        }
        finally
        {
            _stateLock.Release();
        }

        if (edge && _context is { } context)
        {
            await context.FireAsync(FireDedupKey.ForState(snapshot), null, cancellationToken);
        }
    }

    private async Task<bool> DetectEdgeAsync(DeviceStateSnapshot snapshot, DeviceStateWrite? write, CancellationToken cancellationToken)
    {
        var isHelperEvent = !string.IsNullOrEmpty(snapshot.SourceId)
            && snapshot.SourceId.StartsWith(HelperSourceIdPrefix, StringComparison.Ordinal);

        if (_isHelper)
        {
            if (!isHelperEvent) return false;
            if (snapshot.LogicalDeviceId != _helperId) return false;

            return EvaluateHelper(snapshot);
        }

        if (isHelperEvent) return false;
        if (snapshot.LogicalDeviceId != _deviceId) return false;

        if (IsStaleForFiring(snapshot))
        {
            NoteWrite(write);
            return false;
        }

        var edge = await EvaluateDeviceAsync(snapshot, write, cancellationToken);
        NoteWrite(write);
        return edge;
    }

    private void NoteWrite(DeviceStateWrite? write)
    {
        if (write is null) return;
        if (_seenWrite is not { } seen || seen.Source != write.DeviceSourceId || write.Version > seen.Version)
        {
            _seenWrite = (write.DeviceSourceId, write.Version);
        }
    }

    private bool IsStaleForFiring(DeviceStateSnapshot snapshot)
    {
        if (!StateFreshnessGate.IsStale(snapshot, _clock, _staleTtl, _sourceTimeWindow, out var age)) return false;

        if (_logger is not null)
        {
            LogStaleStateDropped(_logger, snapshot.LogicalDeviceId, age.TotalSeconds, _staleTtl.TotalSeconds);
        }
        return true;
    }

    private bool EvaluateHelper(DeviceStateSnapshot snapshot)
    {
        if (_capabilityKey == null) return false;
        if (!HelperEventState.TryParse(snapshot.StateJson, out var envelope) || envelope is null) return false;

        return IsTransition(envelope.PreviousValue, envelope.NewValue);
    }

    private async Task<bool> EvaluateDeviceAsync(DeviceStateSnapshot snapshot, DeviceStateWrite? write, CancellationToken cancellationToken)
    {
        if (_canonicalCapabilityKey is null) return false;

        if (snapshot.CanonicalState is { } carried
            && carried.TryGetValue(_canonicalCapabilityKey, out var carriedValue))
        {
            return Evaluate(carriedValue, write);
        }

        return await TryResolveCanonicalValueAsync(snapshot.LogicalDeviceId, cancellationToken) is { } canonicalResult
            && Evaluate(canonicalResult.Value, write);
    }

    private bool Evaluate(string? currentValue, DeviceStateWrite? write)
    {
        if (TryTakeReplacedReference(write, out var replacedValue))
        {
            _lastValue = replacedValue;
            _initialized = true;
        }

        if (!_initialized)
        {
            _lastValue = currentValue;
            _initialized = true;
            return false;
        }

        var matches = IsTransition(_lastValue, currentValue);
        _lastValue = currentValue;
        return matches;
    }

    private bool TryTakeReplacedReference(DeviceStateWrite? write, out string? value)
    {
        value = null;
        if (write?.Replaced is not { } read || _canonicalCapabilityKey is null) return false;

        var missedWrites = _seenWrite is { } seen && seen.Source == write.DeviceSourceId && write.Version - 1 > seen.Version;
        if (_initialized && !missedWrites) return false;

        var (found, replaced) = read(_canonicalCapabilityKey);
        value = replaced;
        return found;
    }

    private bool IsTransition(string? previous, string? current)
    {
        if (string.IsNullOrEmpty(_fromValue.Raw))
        {
            return Satisfies(current) && !Satisfies(previous);
        }

        return StateChangeComparison.SameValue(previous, _fromValue) && StateChangeComparison.SameValue(current, _toValue);
    }

    private bool Satisfies(string? value) =>
        !_configRefused && StateChangeComparison.Satisfies(_operator, value, _toValue);

    private void ResolveOperator(string? raw)
    {
        if (!StateChangeComparison.TryResolveOperator(raw, out var resolved))
        {
            _configRefused = true;
            _logger?.LogWarning(
                "StateChange trigger: unrecognised operator '{Operator}'; this trigger will never fire. "
                + "Supported operators are {Supported}.",
                raw, string.Join(", ", StateChangeComparison.SupportedOperators));
            return;
        }

        _operator = resolved;

        if (!string.IsNullOrEmpty(_fromValue.Raw) && !string.Equals(_operator, StateChangeComparison.Equal, StringComparison.Ordinal))
        {
            _configRefused = true;
            _logger?.LogWarning(
                "StateChange trigger: operator '{Operator}' cannot be combined with a fromValue; this trigger "
                + "will never fire. Drop one of the two.",
                _operator);
        }
    }

    private Task<CanonicalCapabilityValue?> TryResolveCanonicalValueAsync(Guid logicalDeviceId, CancellationToken cancellationToken) =>
        CanonicalCapabilityValueReader.TryReadAsync(scopeFactory, logicalDeviceId, _canonicalCapabilityKey, cancellationToken);

    public ValueTask DisposeAsync()
    {
        Unsubscribe();
        _stateLock.Dispose();
        return ValueTask.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "StateChange trigger: dropping stale state for device {DeviceId} before firing (source age {AgeSeconds:F1}s > TTL {TtlSeconds:F0}s).")]
    private static partial void LogStaleStateDropped(ILogger logger, Guid deviceId, double ageSeconds, double ttlSeconds);
}

public sealed class StateChangeTriggerPluginFactory(
    IDeviceStateFeed stateFeed,
    IServiceScopeFactory? scopeFactory = null,
    ISystemClock? clock = null,
    TimeSpan staleTtl = default,
    ILogger<StateChangeTriggerPlugin>? logger = null,
    TimeSpan sourceTimeWindow = default) : ITriggerPluginFactory
{
    public string TriggerTypeId => "StateChange";
    public string DisplayName => "State Change Trigger";
    public string Description => "Triggers when a device capability state (or helper value) changes.";

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => new[]
    {
        new PluginConfigField("deviceId", "Device ID", PluginConfigFieldType.Text, false, false, null, "The unique ID of the device to observe. Omit and provide helperId instead to observe a helper."),
        new PluginConfigField("helperId", "Helper ID", PluginConfigFieldType.Text, false, false, null, "The unique ID of the helper to observe. Mutually exclusive with deviceId."),
        new PluginConfigField("capabilityKey", "Capability Key", PluginConfigFieldType.Text, false, false, null, "The helper value key (defaults to 'value'). A device trigger ignores it and observes canonicalCapabilityKey."),
        new PluginConfigField("canonicalCapabilityKey", "Canonical Capability Key", PluginConfigFieldType.Text, false, false, null, "Optional canonical capability path (e.g. 'switch.channels[0].isOn', 'sensor.temperature'). When set, the trigger reads canonical device state and fromValue/toValue are canonical values."),
        new PluginConfigField("fromValue", "From Value", PluginConfigFieldType.Text, false, false, null, "Optional. The state value to change FROM. Cannot be combined with an operator other than 'eq'."),
        new PluginConfigField("operator", "Operator", PluginConfigFieldType.Text, false, false, "eq", "How the observed value is compared with To Value: 'eq' (default), 'ne', 'gt', 'gte', 'lt', 'lte'. The four numeric operators require both sides to parse as numbers. The trigger fires when the comparison STARTS holding, so a threshold fires on the crossing and not again while the value stays past it."),
        new PluginConfigField("toValue", "To Value", PluginConfigFieldType.Text, true, false, null, "The state value to change TO."),
    };

    public ITriggerPlugin Create(IReadOnlyDictionary<string, string> config) =>
        new StateChangeTriggerPlugin(stateFeed, config, scopeFactory, clock, staleTtl, logger, sourceTimeWindow);
}
