using System.Diagnostics.CodeAnalysis;
using Reeve.Application.Automations;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Infrastructure.Automations.Blocks;

namespace Reeve.Infrastructure.Workflows.Waking;

internal static class PropertyWakes
{
    public static string[] WakingProperties(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?> state) =>
        [.. state.Where(pair => TryReadWakingValue(pair.Value, out _)).Select(pair => pair.Key)];

    public static bool TryReadWakingValue(CanonicalCapabilityStateValue? held, [NotNullWhen(true)] out object? value) =>
        PropertyValues.TryToClr(held, out value) && (value is not double number || double.IsFinite(number));

    public static Dictionary<string, object?> Variables(object value) =>
        new(StringComparer.Ordinal) { [WaitForPropertyBlockFactory.ValueVariable] = value };
}
