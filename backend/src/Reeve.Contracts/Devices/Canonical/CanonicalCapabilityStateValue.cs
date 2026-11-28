namespace Reeve.Contracts.Devices.Canonical;

/// <summary>The current canonical value of one capability — a kind-tagged closed union (exactly one member set
/// per <see cref="Kind"/>; <see cref="CapabilityKind.Channel"/> has none). A present-but-valueless capability (e.g. a light that's off) is null here, not absent from the map.</summary>
public sealed record CanonicalCapabilityStateValue(
    CapabilityKind Kind,
    bool? Toggle = null,
    double? Number = null,
    string? Text = null,
    ColorValue? Color = null)
{
    /// <summary>The chosen tokens for a <see cref="CapabilityKind.TokenSet"/>.</summary>
    public IReadOnlyList<string>? Tokens { get; init; }
}
