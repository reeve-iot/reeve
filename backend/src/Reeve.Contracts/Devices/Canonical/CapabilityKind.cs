using System.Text.Json.Serialization;

namespace Reeve.Contracts.Devices.Canonical;

/// <summary>The canonical value-kind of a device capability. A CLOSED core set (new kinds are a Contracts PR, never
/// a plugin concern) — serialises as its member-name string over JSON, but DB storage overrides to a numeric converter (ordinals below are on-disk format).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CapabilityKind>))]
public enum CapabilityKind
{
    /// <summary>A boolean on/off capability. CLR type: <see cref="bool"/>. Never a vendor wire string —
    /// those are coerced by the plugin before crossing the driver boundary.</summary>
    Toggle = 0,

    /// <summary>A capability whose value is one of a finite set of canonical string tokens. Per-instance allowed
    /// tokens live in <see cref="CapabilityAvailability.AllowedTokens"/>; the full set is in the matching <c>*Tokens</c> class.</summary>
    Enum = 1,

    /// <summary>A numeric capability. CLR type: <see cref="double"/>. Per-instance constraints (unit, min, max, step)
    /// live in <see cref="CapabilityAvailability.Unit"/>/<see cref="CapabilityAvailability.Min"/>/<see cref="CapabilityAvailability.Max"/>/<see cref="CapabilityAvailability.Step"/>.</summary>
    Number = 2,

    /// <summary>An opaque string capability (e.g. a schedule payload, firmware version). No value constraints beyond type.</summary>
    Text = 3,

    /// <summary>A structured colour capability. Canonical type <see cref="ColorValue"/> (sRGB baseline; optional
    /// HS/XY — see its XML docs). No extra constraint fields are used.</summary>
    Color = 4,

    /// <summary>A list of on/off sub-states modelling a multi-gang switch or outlet. Addressed per instance, e.g.
    /// <c>outlet.channels[1].isOn</c> (plugin-assigned stable number); individual channel members follow the <see cref="Toggle"/> kind.</summary>
    Channel = 5,

    /// <summary>An extensible enum: driver-suggested options (<see cref="CapabilityAvailability.AllowedTokens"/>) but
    /// ANY string is accepted — no closed <c>*Tokens</c> set. Pinned at ordinal 6 (trailing), not beside <see cref="Enum"/>, to avoid shifting existing ordinals.</summary>
    OpenEnum = 6,

    /// <summary>A SET of driver-supplied tokens, offered per instance via <see cref="CapabilityAvailability.AllowedTokens"/>
    /// exactly as for <see cref="OpenEnum"/>. The value is a list, and an EMPTY list is a value, not an absent one.</summary>
    TokenSet = 7,
}
