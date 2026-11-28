using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Plugins;

internal readonly record struct StateChange(string Key, string Previous, string Current);

internal readonly record struct RefusedStateChange(string Key, int KeyLength, int ValueLength);

internal sealed record StateEventDiffResult(IReadOnlyList<StateChange> Changes, IReadOnlyList<RefusedStateChange> Refused);

internal static class StateEventDiff
{
    private static readonly StateEventDiffResult Nothing = new([], []);

    public static bool HoldsRecordableValue(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> map)
    {
        foreach (var value in map.Values)
        {
            if (Text(value) is not null)
            {
                return true;
            }
        }

        return false;
    }

    public static StateEventDiffResult Between(
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> previous,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> current)
    {
        List<StateChange>? changes = null;
        List<RefusedStateChange>? refused = null;
        foreach (var (key, now) in current)
        {
            if (now is null || !previous.TryGetValue(key, out var before) || before is null || before.Kind != now.Kind)
            {
                continue;
            }

            if (Text(now) is not { } currentText || Text(before) is not { } previousText
                || string.Equals(currentText, previousText, StringComparison.Ordinal))
            {
                continue;
            }

            if (key.Length > DeviceStateEvent.MaxStatePropertyLength
                || currentText.Length > DeviceStateEvent.MaxValueLength
                || previousText.Length > DeviceStateEvent.MaxValueLength)
            {
                (refused ??= []).Add(new RefusedStateChange(key, key.Length, Math.Max(currentText.Length, previousText.Length)));
                continue;
            }

            (changes ??= []).Add(new StateChange(key, previousText, currentText));
        }

        return changes is null && refused is null ? Nothing : new StateEventDiffResult(changes ?? [], refused ?? []);
    }

    private static string? Text(CanonicalCapabilityStateValue? value) => value switch
    {
        { Kind: CapabilityKind.Toggle, Toggle: { } flag } => flag ? "true" : "false",
        { Kind: CapabilityKind.Enum or CapabilityKind.OpenEnum, Text: { } token } => token,
        _ => null,
    };
}
