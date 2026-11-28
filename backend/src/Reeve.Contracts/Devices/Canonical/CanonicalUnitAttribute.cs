namespace Reeve.Contracts.Devices.Canonical;

/// <summary>Declares the canonical unit of a numeric capability property, read by the source generator
/// alongside <see cref="System.ComponentModel.DataAnnotations.RangeAttribute"/> and <see cref="CanonicalStepAttribute"/>; <see cref="Unit"/> should be a <see cref="CanonicalUnits"/> token.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class CanonicalUnitAttribute : Attribute
{
    /// <summary>Creates the attribute with a canonical unit token (see <see cref="CanonicalUnits"/>).</summary>
    /// <param name="unit">A canonical unit token, e.g. <see cref="CanonicalUnits.Celsius"/>.</param>
    public CanonicalUnitAttribute(string unit) => Unit = unit;

    /// <summary>The canonical unit token (one of <see cref="CanonicalUnits"/>).</summary>
    public string Unit { get; }
}

/// <summary>Declares the canonical step (granularity) of a numeric capability, complementing
/// <see cref="CanonicalUnitAttribute"/> and the range attribute. Optional; also used by UI sliders/steppers.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class CanonicalStepAttribute : Attribute
{
    /// <summary>Creates the attribute with a canonical step in the capability's canonical unit.</summary>
    /// <param name="step">The smallest meaningful increment, in the capability's canonical unit.</param>
    public CanonicalStepAttribute(double step) => Step = step;

    /// <summary>The canonical step (granularity), in the capability's canonical unit.</summary>
    public double Step { get; }
}

/// <summary>Declares the canonical token class backing an Enum capability property — the CLR type is
/// <see cref="string"/> for both Enum and Text, so this is what tells them apart. Describes the type's schema; a device instance's actual subset is declared separately on <see cref="CapabilityAvailability.AllowedTokens"/>.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class CanonicalEnumAttribute : Attribute
{
    /// <summary>Creates the attribute with the canonical token class backing this Enum capability.</summary>
    /// <param name="tokensType">The <c>*Tokens</c> class (e.g. <c>typeof(LockStateTokens)</c>) whose <c>All</c> set defines the canonical tokens.</param>
    public CanonicalEnumAttribute(Type tokensType) => TokensType = tokensType;

    /// <summary>The canonical token class backing this Enum capability (exposes a static <c>All</c> token set).</summary>
    public Type TokensType { get; }
}

/// <summary>Marks a <see cref="string"/> capability as an OpenEnum: a free string whose suggested options
/// come from the per-instance availability descriptor, not a closed canonical <c>*Tokens</c> set (unlike <see cref="CanonicalEnumAttribute"/>).</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class CanonicalOpenEnumAttribute : Attribute
{
}

/// <summary>Marks an <see cref="IReadOnlyList{T}"/> of <see cref="string"/> as a TokenSet: several of the
/// per-instance suggested options at once. Without it such a member would be read as plain <c>Text</c>.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class CanonicalTokenSetAttribute : Attribute
{
}

/// <summary>Marks a member whose write issues a command (open, stop, start) rather than setting a state the device
/// keeps. A value outside <see cref="RestingTokens"/> is the last command or a motion, never a state to restore.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class CanonicalCommandAttribute : Attribute
{
    /// <summary>Tokens that also name a resting state a scene can restore, such as a cover's open and close.</summary>
    public string[] RestingTokens { get; set; } = [];

    /// <summary>A sibling member of the same record that states the rest more precisely, such as a cover's position.</summary>
    public string? SupersededBy { get; set; }
}
