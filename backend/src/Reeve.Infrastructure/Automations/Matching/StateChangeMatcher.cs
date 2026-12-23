using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Helpers;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Automations.Matching;

internal sealed class StateChangeMatcher
{
    private static readonly TriggerMatch Fires = new(Payload: null);

    private readonly string capabilityKey;
    private readonly string @operator;
    private readonly StateChangeValue from;
    private readonly StateChangeValue to;

    private StateChangeMatcher(IReadOnlyDictionary<string, string> config, string capabilityKey, StateChangeValueForm form)
    {
        var rawOperator = config.GetValueOrDefault(StateChangeComparison.OperatorConfigKey);
        var fromValue = config.GetValueOrDefault("fromValue");
        if (StateChangeComparison.DescribeConfigurationRefusal(rawOperator, fromValue) is { } refusal)
        {
            throw new FormatException(refusal);
        }

        StateChangeComparison.TryResolveOperator(rawOperator, out @operator);
        from = StateChangeValue.Of(fromValue, form);
        to = StateChangeValue.Of(config.GetValueOrDefault("toValue"), form);
        this.capabilityKey = capabilityKey;
    }

    public static StateChangeMatcher ForHelper(IReadOnlyDictionary<string, string> config) =>
        new(config, "value", StateChangeValueForm.HelperJson);

    public static StateChangeMatcher ForDevice(IReadOnlyDictionary<string, string> config)
    {
        var key = config.GetValueOrDefault("canonicalCapabilityKey");
        return string.IsNullOrWhiteSpace(key)
            ? throw new FormatException("It names no canonicalCapabilityKey to watch.")
            : new StateChangeMatcher(config, key, StateChangeValue.FormOfCapability(key));
    }

    public TriggerMatch? Match(HelperEventState change) => Transition(change.PreviousValue, change.NewValue);

    public TriggerMatch? Match(DeviceStateSnapshot report, DeviceStateWrite? write)
    {
        if (report.CanonicalState is not { } reported
            || !reported.TryGetValue(capabilityKey, out var current)
            || write?.Replaced is not { } replaced)
        {
            return null;
        }

        var (found, previous) = replaced(capabilityKey);
        return found ? Transition(previous, current) : null;
    }

    private TriggerMatch? Transition(string? previous, string? current)
    {
        var starts = string.IsNullOrEmpty(from.Raw)
            ? Satisfies(current) && !Satisfies(previous)
            : StateChangeComparison.SameValue(previous, from) && StateChangeComparison.SameValue(current, to);
        return starts ? Fires : null;
    }

    private bool Satisfies(string? value) => StateChangeComparison.Satisfies(@operator, value, to);
}
