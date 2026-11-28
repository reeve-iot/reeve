namespace Reeve.Contracts.Devices.Canonical;

/// <summary>A canonical capability assignment: key + <see cref="CapabilityKind"/> + exactly one canonical value in
/// the kind-matching member. Never a vendor wire value — translation to wire format happens inside the plugin.</summary>
public sealed record DeviceCommandValue(
    string Key,
    CapabilityKind Kind,
    bool? BoolValue = null,
    string? TokenValue = null,
    double? NumberValue = null,
    string? TextValue = null,
    ColorValue? ColorValue = null)
{
    /// <summary>Creates a <see cref="CapabilityKind.Toggle"/> command value carrying a canonical <see cref="bool"/>.</summary>
    public static DeviceCommandValue Toggle(string key, bool value) =>
        new(key, CapabilityKind.Toggle, BoolValue: value);

    /// <summary>Creates a <see cref="CapabilityKind.Enum"/> command value carrying a canonical token from the
    /// capability's <c>*Tokens</c> class — never a vendor string.</summary>
    public static DeviceCommandValue Enum(string key, string token) =>
        new(key, CapabilityKind.Enum, TokenValue: token);

    /// <summary>Creates a <see cref="CapabilityKind.Number"/> command value carrying a canonical-unit number.</summary>
    public static DeviceCommandValue Number(string key, double value) =>
        new(key, CapabilityKind.Number, NumberValue: value);

    /// <summary>Creates a <see cref="CapabilityKind.Text"/> command value carrying an opaque canonical string.</summary>
    public static DeviceCommandValue Text(string key, string value) =>
        new(key, CapabilityKind.Text, TextValue: value);

    /// <summary>Creates a <see cref="CapabilityKind.OpenEnum"/> command value carrying a driver-supplied option
    /// string (wire-identical to <see cref="Text"/> — the value rides in <see cref="TextValue"/>).</summary>
    public static DeviceCommandValue OpenEnum(string key, string value) =>
        new(key, CapabilityKind.OpenEnum, TextValue: value);

    /// <summary>The chosen tokens for a <see cref="CapabilityKind.TokenSet"/>.</summary>
    public IReadOnlyList<string>? TokensValue { get; init; }

    /// <summary>Creates a <see cref="CapabilityKind.TokenSet"/> command value. An empty set is legitimate and
    /// capability-specific — for a vacuum it asks for the whole home.</summary>
    public static DeviceCommandValue TokenSet(string key, IReadOnlyList<string> tokens) =>
        new(key, CapabilityKind.TokenSet) { TokensValue = tokens };

    /// <summary>Creates a <see cref="CapabilityKind.Color"/> command value carrying a canonical <see cref="Canonical.ColorValue"/>.</summary>
    public static DeviceCommandValue Color(string key, ColorValue value) =>
        new(key, CapabilityKind.Color, ColorValue: value);
}

/// <summary>A canonical command for a device: a <see cref="DeviceType"/> plus an ordered list of
/// <see cref="DeviceCommandValue"/> — the intent passed to a plugin, which translates it to vendor wire format.</summary>
public sealed record DeviceCommand(
    DeviceType DeviceType,
    IReadOnlyList<DeviceCommandValue> Values)
{
    /// <summary>Creates a <see cref="DeviceCommand"/> for a single canonical capability assignment.</summary>
    public static DeviceCommand Single(DeviceType deviceType, DeviceCommandValue value) =>
        new(deviceType, new[] { value });
}
