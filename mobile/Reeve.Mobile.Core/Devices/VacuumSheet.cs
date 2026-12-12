using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Mobile.Core.Devices;

public sealed record VacuumArea(string Token, string Name, bool IsUnnamed);

public sealed record VacuumChoice(string Token, string Display, bool IsSelected);

public sealed record VacuumExtra(string Label, string Value);

public sealed record VacuumSheet
{
    public const string ActivityKey = "vacuum.activity";
    public const string CommandKey = "vacuum.command";
    public const string FanSpeedKey = "vacuum.fanSpeed";
    public const string BatteryKey = "vacuum.batteryLevel";

    private const double LowBattery = 20;

    private const string CatalogFanSpeedLabel = "Fan speed";

    private static readonly string[] CleanMethodSemantics =
        [VacuumCleanModeSemanticTokens.Vacuum, VacuumCleanModeSemanticTokens.Mop, VacuumCleanModeSemanticTokens.VacuumThenMop, VacuumCleanModeSemanticTokens.DeepClean];

    private static string ChoiceTitle(CapabilityAvailability? capability)
    {
        var declared = capability?.Label;
        if (!string.IsNullOrWhiteSpace(declared) && declared != CatalogFanSpeedLabel)
        {
            return declared;
        }

        var cleansByMethod = capability?.Options?.Any(option => option.Semantics?.Any(meaning => CleanMethodSemantics.Contains(meaning)) == true) == true;
        return cleansByMethod ? "Cleaning mode" : string.IsNullOrWhiteSpace(declared) ? CatalogFanSpeedLabel : declared;
    }

    private static readonly string[] OneTapVerbs =
        [VacuumCommandTokens.Start, VacuumCommandTokens.Pause, VacuumCommandTokens.Stop, VacuumCommandTokens.ReturnToBase, VacuumCommandTokens.Locate];

    private static readonly string[] KnownKeys =
        [ActivityKey, CommandKey, FanSpeedKey, BatteryKey, AreaNaming.SelectedAreasKey, AreaNaming.CurrentAreaKey];

    public static readonly VacuumSheet None = new();

    public string? Activity { get; init; }

    public string StatusText { get; init; } = "Status unknown";

    public string? BatteryText { get; init; }

    public bool BatteryLow { get; init; }

    public string? CurrentAreaText { get; init; }

    public bool IsError => Activity == VacuumActivityTokens.Error;

    public IReadOnlyList<VacuumArea> Areas { get; init; } = [];

    public IReadOnlyList<string> ReportedAreas { get; init; } = [];

    public IReadOnlyList<string>? DeviceSelection { get; init; }

    public bool AreasSelectable { get; init; }

    public IReadOnlyList<string> Verbs { get; init; } = [];

    public bool CanAct { get; init; }

    public string ChoiceLabel { get; init; } = string.Empty;

    public IReadOnlyList<VacuumChoice> Choices { get; init; } = [];

    public bool CanChoose { get; init; }

    public IReadOnlyList<VacuumExtra> Extras { get; init; } = [];

    public bool HasAreas => Areas.Count > 0;

    public bool Shows(string verb) => Verbs.Contains(verb);

    public bool IsEnabled(string verb) => CanAct && Shows(verb) && verb switch
    {
        VacuumCommandTokens.Pause => Activity is null or VacuumActivityTokens.Cleaning or VacuumActivityTokens.Returning,
        VacuumCommandTokens.Stop => Activity is null or VacuumActivityTokens.Cleaning or VacuumActivityTokens.Returning or VacuumActivityTokens.Paused,
        _ => true,
    };

    public static VacuumSheet From(
        CapabilityAvailabilityDescriptor? descriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        AreaNaming areas,
        bool canControl,
        bool isUnreachable,
        ViewMode mode)
    {
        if (descriptor is null || descriptor.DeviceType != DeviceType.Vacuum)
        {
            return None;
        }

        var activity = ReadText(state, ActivityKey);
        var battery = ReadBattery(descriptor, state, isUnreachable);
        var selection = Find(descriptor, AreaNaming.SelectedAreasKey) is { Kind: CapabilityKind.TokenSet } found ? found : null;
        var command = Find(descriptor, CommandKey);
        var verbs = command is { Kind: CapabilityKind.Enum, Controllable: true }
            ? OneTapVerbs.Where(verb => command.AllowedTokens?.Contains(verb, StringComparer.Ordinal) == true).ToArray()
            : [];
        var canAct = canControl && verbs.Length > 0;

        var areaList = (selection?.AllowedTokens ?? [])
            .Distinct(StringComparer.Ordinal)
            .Select(token =>
            {
                var name = areas.NameOf(token);
                return new VacuumArea(token, name, areas.IsFallbackNamed(token));
            })
            .ToArray();
        var deviceSelection = ReadDeviceSelection(state);
        var reported = deviceSelection is null
            ? []
            : areaList.Select(area => area.Token).Where(deviceSelection.Contains).ToArray();

        var choiceCapability = Find(descriptor, FanSpeedKey);
        var reportedChoice = ReadText(state, FanSpeedKey);
        var choices = choiceCapability is { Kind: CapabilityKind.OpenEnum }
            ? (choiceCapability.AllowedTokens ?? [])
                .Select(token => new VacuumChoice(token, CanonicalValueFormatter.Token(token, token), string.Equals(token, reportedChoice, StringComparison.OrdinalIgnoreCase)))
                .ToArray()
            : [];

        var currentArea = ReadCurrentArea(descriptor, state, areas, activity, isUnreachable);

        return new VacuumSheet
        {
            Activity = activity,
            StatusText = isUnreachable ? "Offline" : CanonicalValueFormatter.Token(activity, "Status unknown"),
            BatteryText = battery is double value ? "Battery " + CanonicalValueFormatter.Number(value, "percent") : null,
            BatteryLow = battery is <= LowBattery,
            CurrentAreaText = currentArea,
            Areas = areaList,
            ReportedAreas = reported,
            DeviceSelection = deviceSelection,
            AreasSelectable = canAct && areaList.Length > 0 && verbs.Contains(VacuumCommandTokens.Start)
                && selection is { Controllable: true, IsCritical: false },
            Verbs = verbs,
            CanAct = canAct,
            ChoiceLabel = ChoiceTitle(choiceCapability),
            Choices = choices,
            CanChoose = canControl && choiceCapability is { Controllable: true },
            Extras = mode == ViewMode.Advanced ? BuildExtras(descriptor, state, areas) : [],
        };
    }

    private static double? ReadBattery(
        CapabilityAvailabilityDescriptor descriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        bool isUnreachable) =>
        Find(descriptor, BatteryKey) is not null && ReadNumber(state, BatteryKey) is double level && !isUnreachable
            ? level
            : null;

    private static IReadOnlyList<string>? ReadDeviceSelection(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state) =>
        state is not null
            && state.TryGetValue(AreaNaming.SelectedAreasKey, out var chosen)
            && chosen is { Kind: CapabilityKind.TokenSet, Tokens: { } tokens }
                ? tokens
                : null;

    private static string? ReadCurrentArea(
        CapabilityAvailabilityDescriptor descriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        AreaNaming areas,
        string? activity,
        bool isUnreachable) =>
        Find(descriptor, AreaNaming.CurrentAreaKey) is not null
            && activity == VacuumActivityTokens.Cleaning
            && !isUnreachable
            && ReadText(state, AreaNaming.CurrentAreaKey) is { } room
            && !string.IsNullOrWhiteSpace(room)
                ? "Cleaning " + areas.NameOf(room)
                : null;

    private static VacuumExtra[] BuildExtras(
        CapabilityAvailabilityDescriptor descriptor,
        IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state,
        AreaNaming areas) =>
        descriptor.Capabilities
            .Where(capability => !KnownKeys.Contains(capability.Key, StringComparer.OrdinalIgnoreCase))
            .Select(capability => new VacuumExtra(capability.Label, CanonicalValueFormatter.Value(state, capability.Key, capability.Unit, areas)))
            .ToArray();

    private static CapabilityAvailability? Find(CapabilityAvailabilityDescriptor descriptor, string key)
        => descriptor.Capabilities.FirstOrDefault(capability => string.Equals(capability.Key, key, StringComparison.OrdinalIgnoreCase));

    private static string? ReadText(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key)
        => state is not null && state.TryGetValue(key, out var value) && value is { Kind: CapabilityKind.Enum or CapabilityKind.OpenEnum or CapabilityKind.Text } ? value.Text : null;

    private static double? ReadNumber(IReadOnlyDictionary<string, CanonicalCapabilityStateValue?>? state, string key)
        => state is not null && state.TryGetValue(key, out var value) && value is { Kind: CapabilityKind.Number } ? value.Number : null;
}

public static class VacuumCopy
{
    public static string CleanText(bool areasSelectable, int selected) => !areasSelectable
        ? "Clean"
        : selected switch
        {
            0 => "Clean everywhere",
            1 => "Clean 1 area",
            _ => $"Clean {selected} areas",
        };

    public static string ConfirmText(string? pendingIdentity)
    {
        const string prefix = VacuumSheet.CommandKey + "=";
        return pendingIdentity is not null && pendingIdentity.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? $"Confirm {VerbName(pendingIdentity[prefix.Length..])}?"
            : "Confirm?";
    }

    public static string VerbName(string verb) => verb switch
    {
        VacuumCommandTokens.Start => "Clean",
        VacuumCommandTokens.Pause => "Pause",
        VacuumCommandTokens.Stop => "Stop",
        VacuumCommandTokens.ReturnToBase => "Return to base",
        VacuumCommandTokens.Locate => "Locate",
        _ => CanonicalValueFormatter.Token(verb, verb),
    };

    public static string SelectedText(int selected) => selected == 0 ? "Everywhere" : $"{selected} selected";

    public static string AreasHeading(bool areasSelectable) => areasSelectable ? "Clean these areas" : "Areas";
}
