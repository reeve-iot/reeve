namespace Reeve.Contracts.Devices.Canonical;

/// <summary>One entry of the derived type-schema catalog: a capability a device of a given
/// <see cref="DeviceType"/> could expose. Deliberately carries no <c>Controllable</c> flag or presence semantics — those are per-instance, declared by the plugin at runtime via <see cref="CapabilityAvailability"/>, never derived from the type.</summary>
public sealed record CanonicalCapabilityDescriptor(
    string Key,
    CapabilityKind Kind,
    string Label,
    string? Unit = null,
    double? Min = null,
    double? Max = null,
    double? Step = null,
    IReadOnlyList<string>? AllowedTokens = null)
{
    /// <summary>The catalogue-declared role; null means undeclared, see <see cref="CanonicalCapabilityRoles.Resolve"/>.</summary>
    public CapabilityRole? Role { get; init; }

    /// <summary>Declared by <see cref="CanonicalCommandAttribute"/>: writing it issues a command, so only a value in
    /// <see cref="RestingTokens"/> is a state to restore.</summary>
    public bool IsCommand { get; init; }

    /// <summary>The tokens of a command capability that also name a resting state; null when none do.</summary>
    public IReadOnlyList<string>? RestingTokens { get; init; }

    /// <summary>The key of a capability that states this command's resting state more precisely; null when none does.</summary>
    public string? SupersededBy { get; init; }
}
