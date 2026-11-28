using System.Text.Json.Serialization;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>What a capability is FOR, owned by the platform catalogue, never declared per driver. Basic shows Control and Reading,
/// folds Setting behind a "Settings" entry and hides Diagnostic; Advanced shows all.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CapabilityRole>))]
public enum CapabilityRole
{
    /// <summary>Something a resident operates day to day: power, brightness, a target temperature.</summary>
    Control = 0,

    /// <summary>A value a resident reads: a temperature, a door contact, a power draw.</summary>
    Reading = 1,

    /// <summary>Configuration set once and rarely changed: image flip, motion sensitivity, a status light.</summary>
    Setting = 2,

    /// <summary>Health of the device or its link rather than of the home: battery, signal, frame rate.</summary>
    Diagnostic = 3,
}

/// <summary>Declares the <see cref="CapabilityRole"/> of a canonical member, read by the source generator.
/// A member without it is resolved by <see cref="CanonicalCapabilityRoles.Resolve"/> from whether the instance is controllable.</summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class CanonicalRoleAttribute : Attribute
{
    /// <summary>Creates the attribute with the role of the member.</summary>
    /// <param name="role">The role Basic tiers the capability by.</param>
    public CanonicalRoleAttribute(CapabilityRole role) => Role = role;

    /// <summary>The declared role.</summary>
    public CapabilityRole Role { get; }
}
