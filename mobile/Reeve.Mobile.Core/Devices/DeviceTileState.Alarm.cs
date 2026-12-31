using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public sealed partial record DeviceTileState
{
    private const string NormalAlarmState = "normal";

    private static readonly string[] AlarmStateKeys = ["smokecodetector.alarmState", "gasdetector.alarmState"];

    private static readonly string[] HazardOrder = ["smokeDetected", "coDetected", "gasDetected"];

    private static Lead? AlarmLead(
        TypedDeviceSummaryResponse s,
        DeviceCategory category,
        IReadOnlyDictionary<string, (string True, string False)> words)
    {
        if (category is not (DeviceCategory.SmokeCoDetector or DeviceCategory.GasDetector or DeviceCategory.Sensor))
        {
            return null;
        }

        var detected = StateToggles(s, words)
            .Where(toggle => toggle.On && Leaf(toggle.Key) is not ("isOn" or "isOpen"))
            .OrderBy(toggle => Array.IndexOf(HazardOrder, Leaf(toggle.Key)) is var rank && rank < 0 ? HazardOrder.Length : rank)
            .Select(toggle => (toggle.Key, toggle.Text))
            .ToList();
        var states = AlarmStateKeys
            .Select(key => (Key: key, Token: ReadToken(s, key)))
            .Where(alarm => alarm.Token is not null && (detected.Count > 0 || alarm.Token != NormalAlarmState))
            .Select(alarm => (alarm.Key, Text: alarm.Token == NormalAlarmState
                ? string.Empty
                : CanonicalValueFormatter.Token(alarm.Token, NoValue)));
        var parts = detected.Concat(states).ToList();

        return parts.Count == 0
            ? null
            : new Lead(
                string.Join(ClauseSeparator, parts.Select(part => part.Text).Where(text => text.Length > 0)),
                [.. parts.Select(part => part.Key)]);
    }

    private static bool IsHazardDetected(TypedDeviceSummaryResponse s, DeviceCategory category) =>
        category is DeviceCategory.SmokeCoDetector or DeviceCategory.GasDetector or DeviceCategory.Sensor
        && StateToggles(s, StateToggleWords).Any(toggle =>
            toggle.On && (HazardOrder.Contains(Leaf(toggle.Key)) || Leaf(toggle.Key) == "leakDetected"));

    private static IEnumerable<(string Key, string Text, bool On)> StateToggles(
        TypedDeviceSummaryResponse s,
        IReadOnlyDictionary<string, (string True, string False)> words)
    {
        foreach (var cap in s.AvailabilityDescriptor?.Capabilities.Where(c => c.Kind == CapabilityKind.Toggle) ?? [])
        {
            var name = Leaf(cap.Key);
            if (!StateToggleWords.ContainsKey(name) && !name.EndsWith("Detected", StringComparison.Ordinal))
            {
                continue;
            }

            if (ReadToggle(s, cap.Key) is not bool flag)
            {
                continue;
            }

            var pair = words.TryGetValue(name, out var own) ? own
                : StateToggleWords.TryGetValue(name, out var shared) ? shared
                : (True: "Detected", False: ClearWord);
            var text = flag ? pair.True : pair.False;
            if (text.Length > 0)
            {
                yield return (cap.Key, text, flag);
            }
        }
    }
}
