using System.Collections.Frozen;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Infrastructure.Automations.Reconciling;

namespace Reeve.Infrastructure.Automations.Matching;

internal sealed record IndexedTrigger<TMatcher>(EnabledTrigger Row, TMatcher Matcher);

internal sealed partial class AutomationTriggerIndex
{
    private readonly ILookup<Guid, IndexedTrigger<StateChangeMatcher>> onDeviceState;
    private readonly ILookup<Guid, IndexedTrigger<StateChangeMatcher>> onHelperState;
    private readonly ILookup<Guid, IndexedTrigger<IDeviceEventMatcher>> onDeviceEvent;

    private readonly FrozenDictionary<string, EnabledTrigger> webhooks;

    private AutomationTriggerIndex(Entries entries)
    {
        webhooks = entries.Webhooks.ToFrozenDictionary(StringComparer.Ordinal);
        onDeviceState = entries.DeviceState.ToLookup(entry => entry.Watched, entry => entry.Trigger);
        onHelperState = entries.HelperState.ToLookup(entry => entry.Watched, entry => entry.Trigger);
        onDeviceEvent = entries.DeviceEvents.ToLookup(entry => entry.Watched, entry => entry.Trigger);
    }

    public IEnumerable<IndexedTrigger<StateChangeMatcher>> OnDeviceState(Guid deviceId) => onDeviceState[deviceId];

    public IEnumerable<IndexedTrigger<StateChangeMatcher>> OnHelperState(Guid helperId) => onHelperState[helperId];

    public IEnumerable<IndexedTrigger<IDeviceEventMatcher>> OnDeviceEvent(Guid deviceId) => onDeviceEvent[deviceId];

    public EnabledTrigger? Webhook(string webhookId) => webhooks.GetValueOrDefault(webhookId);

    public static AutomationTriggerIndex Build(AutomationState state, ILogger logger) => Build(state.EnabledTriggers, logger);

    public static AutomationTriggerIndex Build(IEnumerable<EnabledTrigger> rows, ILogger logger)
    {
        var entries = new Entries();
        foreach (var row in rows.Where(row =>
            BuiltInTriggerTypes.IsDeviceBound(row.TriggerTypeId) || IsType(row.TriggerTypeId, BuiltInTriggerTypes.Webhook)))
        {
            try
            {
                entries.Add(row, TriggerConfiguration.Parse(row.ConfigurationJson), logger);
            }
            catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException)
            {
                LogLeftOut(logger, row.Id, row.TriggerTypeId, row.AutomationId, exception.Message);
            }
        }

        return new AutomationTriggerIndex(entries);
    }

    public static void Check(string triggerTypeId, IReadOnlyDictionary<string, string> config)
    {
        if (!IsType(triggerTypeId, BuiltInTriggerTypes.StateChange))
        {
            Entries.EventMatcherFor(triggerTypeId, config);
            Entries.DeviceOf(config);
        }
        else if (Guid.TryParse(config.GetValueOrDefault("helperId"), out _))
        {
            StateChangeMatcher.ForHelper(config);
        }
        else
        {
            StateChangeMatcher.ForDevice(config);
            Entries.DeviceOf(config);
        }
    }

    private static bool IsType(string triggerTypeId, string expected) =>
        string.Equals(triggerTypeId, expected, StringComparison.OrdinalIgnoreCase);

    private sealed class Entries
    {
        public List<(Guid Watched, IndexedTrigger<StateChangeMatcher> Trigger)> DeviceState { get; } = [];

        public List<(Guid Watched, IndexedTrigger<StateChangeMatcher> Trigger)> HelperState { get; } = [];

        public List<(Guid Watched, IndexedTrigger<IDeviceEventMatcher> Trigger)> DeviceEvents { get; } = [];

        public Dictionary<string, EnabledTrigger> Webhooks { get; } = new(StringComparer.Ordinal);

        public void Add(EnabledTrigger row, IReadOnlyDictionary<string, string> config, ILogger logger)
        {
            if (IsType(row.TriggerTypeId, BuiltInTriggerTypes.StateChange))
            {
                AddStateChange(row, config);
                return;
            }

            if (IsType(row.TriggerTypeId, BuiltInTriggerTypes.Webhook))
            {
                AddWebhook(row, config);
                return;
            }

            var matcher = EventMatcherFor(row.TriggerTypeId, config);
            DeviceEvents.Add((DeviceOf(config), new(row, matcher)));
            if (matcher.ConfigurationWarning is { } warning)
            {
                LogConfigurationWarning(logger, row.Id, row.TriggerTypeId, row.AutomationId, warning);
            }
        }

        private void AddWebhook(EnabledTrigger row, IReadOnlyDictionary<string, string> config)
        {
            if (config.TryGetValue("webhookId", out var webhookId)
                && (!Webhooks.TryGetValue(webhookId, out var other) || row.Id < other.Id))
            {
                Webhooks[webhookId] = row;
            }
        }

        private void AddStateChange(EnabledTrigger row, IReadOnlyDictionary<string, string> config)
        {
            if (Guid.TryParse(config.GetValueOrDefault("helperId"), out var helperId))
            {
                HelperState.Add((helperId, new(row, StateChangeMatcher.ForHelper(config))));
            }
            else
            {
                DeviceState.Add((DeviceOf(config), new(row, StateChangeMatcher.ForDevice(config))));
            }
        }

        public static IDeviceEventMatcher EventMatcherFor(string triggerTypeId, IReadOnlyDictionary<string, string> config)
        {
            if (IsType(triggerTypeId, BuiltInTriggerTypes.DeviceEvent)) return new DeviceEventMatcher(config);
            if (IsType(triggerTypeId, BuiltInTriggerTypes.CameraObjectDetected)) return new CameraObjectMatcher(config);
            if (IsType(triggerTypeId, BuiltInTriggerTypes.CameraSoundDetected)) return new CameraSoundMatcher(config);
            if (IsType(triggerTypeId, BuiltInTriggerTypes.CameraPlateRecognized)) return new CameraPlateMatcher(config);
            if (IsType(triggerTypeId, BuiltInTriggerTypes.CameraMotion)) return new CameraMotionMatcher(config);
            throw new FormatException($"No device report can start a trigger of the type '{triggerTypeId}'.");
        }

        public static Guid DeviceOf(IReadOnlyDictionary<string, string> config) =>
            Guid.TryParse(config.GetValueOrDefault("deviceId"), out var deviceId)
                ? deviceId
                : throw new FormatException("It names no device to watch.");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Trigger {TriggerId} ({TriggerTypeId}) of automation {AutomationId} is left out and never starts it, because its configuration cannot be used: {Reason} Correct the trigger in the automation and save it.")]
    private static partial void LogLeftOut(ILogger logger, Guid triggerId, string triggerTypeId, Guid automationId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Trigger {TriggerId} ({TriggerTypeId}) of automation {AutomationId}: {Warning}")]
    private static partial void LogConfigurationWarning(ILogger logger, Guid triggerId, string triggerTypeId, Guid automationId, string warning);
}
