using Reeve.Contracts.Devices.Canonical;
using Reeve.Contracts.Devices.Canonical.Generated;

namespace Reeve.PluginAuthoring.Building;

/// <summary>Builds a validated per-instance <see cref="CapabilityAvailabilityDescriptor"/>: the catalog owns
/// kind/label/unit, the driver only presence, controllability and narrowing. A convenience layer, not a gate.</summary>
public static class CanonicalAvailability
{
    /// <summary>Begins declaring per-instance availability. Throws when the device type has no catalog entry,
    /// so a descriptor can never be built for <see cref="DeviceType.Unknown"/>.</summary>
    public static CapabilityAvailabilityBuilder For(DeviceType deviceType) => new(deviceType);
}

/// <summary>Fluent builder validating each declared capability against the generated catalog. Presence is
/// inclusion: only declared keys appear in the result, in declaration order.</summary>
public sealed class CapabilityAvailabilityBuilder
{
    private readonly DeviceType _deviceType;
    private readonly IReadOnlyDictionary<string, CanonicalCapabilityDescriptor> _catalogByKey;
    private readonly List<CapabilityAvailability> _capabilities = [];
    private readonly HashSet<string> _declaredKeys = new(StringComparer.Ordinal);
    private readonly List<string> _droppedOptionMetadata = [];

    /// <summary>One entry per capability whose option metadata was partly or wholly dropped, naming the key and why.
    /// For the caller to log: the builder has no logger, and a drop is never worth an exception.</summary>
    public IReadOnlyList<string> DroppedOptionMetadata => _droppedOptionMetadata;

    internal CapabilityAvailabilityBuilder(DeviceType deviceType)
    {
        if (!CanonicalCapabilityCatalog.All.TryGetValue(deviceType, out var descriptors))
        {
            throw new ArgumentException(
                $"Device type '{deviceType}' has no canonical capability catalog entry; " +
                "an availability descriptor can only be built for a real device type " +
                "(one of the catalog's keys, never Unknown).",
                nameof(deviceType));
        }

        _deviceType = deviceType;
        _catalogByKey = descriptors.ToDictionary(d => d.Key, StringComparer.Ordinal);
    }

    /// <summary>Declares a Toggle capability; the label comes from the catalog. Throws when the key is unknown,
    /// already declared, or not a Toggle in the catalog.</summary>
    public CapabilityAvailabilityBuilder Toggle(string key, bool controllable)
    {
        var entry = ResolveAndCheck(key, CapabilityKind.Toggle);
        return Add(new CapabilityAvailability(entry.Key, CapabilityKind.Toggle, controllable, entry.Label));
    }

    /// <summary>Declares a Number capability. The canonical unit and label come from the catalog; min/max/step
    /// are the instance narrowing and must be expressed in that canonical unit.</summary>
    public CapabilityAvailabilityBuilder Number(
        string key,
        bool controllable,
        double? min = null,
        double? max = null,
        double? step = null)
    {
        var entry = ResolveAndCheck(key, CapabilityKind.Number);

        if (min is { } lo && max is { } hi && lo > hi)
        {
            throw new ArgumentOutOfRangeException(
                nameof(min),
                $"Number capability '{key}': min ({lo}) must not exceed max ({hi}).");
        }

        var escapesCatalogRange =
            (entry.Min is { } catalogMin && min is { } providedMin && providedMin < catalogMin) ||
            (entry.Max is { } catalogMax && max is { } providedMax && providedMax > catalogMax);
        if (escapesCatalogRange)
        {
            min = null;
            max = null;
            step = null;
        }

        return Add(new CapabilityAvailability(
            entry.Key, CapabilityKind.Number, controllable, entry.Label,
            Unit: entry.Unit, Min: min, Max: max, Step: step));
    }

    /// <summary>Declares an Enum capability. The allowed tokens must be a non-empty SUBSET of the catalog's
    /// canonical token set for the key — never a vendor string.</summary>
    public CapabilityAvailabilityBuilder Enum(string key, bool controllable, IEnumerable<string> allowedTokens)
    {
        ArgumentNullException.ThrowIfNull(allowedTokens);
        var entry = ResolveAndCheck(key, CapabilityKind.Enum);

        var canonicalTokens = entry.AllowedTokens is { Count: > 0 }
            ? new HashSet<string>(entry.AllowedTokens, StringComparer.Ordinal)
            : throw new InvalidOperationException(
                $"Catalog Enum capability '{key}' has no token set — the catalog is malformed.");

        var instanceTokens = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in allowedTokens)
        {
            if (token is null)
            {
                throw new ArgumentException(
                    $"Enum capability '{key}': allowed tokens must not contain null.", nameof(allowedTokens));
            }

            if (!canonicalTokens.Contains(token))
            {
                throw new ArgumentException(
                    $"Enum capability '{key}': '{token}' is not a canonical token for this capability " +
                    $"(catalog set: {string.Join(", ", canonicalTokens)}). The instance allowed-tokens must be a " +
                    "SUBSET of the canonical *Tokens set — never a vendor string and never an out-of-set token.",
                    nameof(allowedTokens));
            }

            if (seen.Add(token))
            {
                instanceTokens.Add(token);
            }
        }

        if (instanceTokens.Count == 0)
        {
            throw new ArgumentException(
                $"Enum capability '{key}': at least one allowed token must be declared.", nameof(allowedTokens));
        }

        return Add(new CapabilityAvailability(
            entry.Key, CapabilityKind.Enum, controllable, entry.Label, AllowedTokens: instanceTokens));
    }

    /// <summary>Declares a Text capability; the label comes from the catalog.</summary>
    public CapabilityAvailabilityBuilder Text(string key, bool controllable)
    {
        var entry = ResolveAndCheck(key, CapabilityKind.Text);
        return Add(new CapabilityAvailability(entry.Key, CapabilityKind.Text, controllable, entry.Label));
    }

    /// <summary>Declares a Color capability; the label comes from the catalog.</summary>
    public CapabilityAvailabilityBuilder Color(string key, bool controllable)
    {
        var entry = ResolveAndCheck(key, CapabilityKind.Color);
        return Add(new CapabilityAvailability(entry.Key, CapabilityKind.Color, controllable, entry.Label));
    }

    /// <summary>Declares channels by index and label, without stable channel identities.</summary>
    public CapabilityAvailabilityBuilder Channels(string key, bool controllable, IEnumerable<ChannelLabel> labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var channelLabels = labels.ToArray();
        if (channelLabels.Length == 0)
        {
            throw new ArgumentException("At least one channel label must be declared.", nameof(labels));
        }

        var entry = ResolveAndCheck(key, CapabilityKind.Channel);
        return Add(new CapabilityAvailability(
            entry.Key, CapabilityKind.Channel, controllable, entry.Label,
            ChannelLabels: channelLabels));
    }

    /// <summary>Declares plugin-assigned channel numbers and stable identities with their display metadata.</summary>
    public CapabilityAvailabilityBuilder Channels(string key, bool controllable, IEnumerable<ChannelDeclaration> channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var declarations = channels.ToArray();
        if (declarations.Length == 0)
        {
            throw new ArgumentException("At least one channel declaration must be provided.", nameof(channels));
        }

        var entry = ResolveAndCheck(key, CapabilityKind.Channel);
        var labels = declarations.Select(channel => new ChannelLabel(channel.Number, channel.Label)).ToArray();
        return Add(new CapabilityAvailability(entry.Key, CapabilityKind.Channel, controllable, entry.Label,
            ChannelLabels: labels)
        {
            Channels = declarations,
        });
    }

    /// <summary>Options are free device strings written through WITHOUT catalog-subset validation, informational
    /// only. A real closed enum must still go through <see cref="Enum"/> — this is not a mapping loophole.</summary>
    public CapabilityAvailabilityBuilder OpenEnum(string key, bool controllable, IEnumerable<string>? options) =>
        OpenEnum(key, controllable, options, optionMetadata: null);

    /// <summary><see cref="OpenEnum(string, bool, IEnumerable{string})"/> plus per-option source ids and meaning. Invalid
    /// metadata is dropped and listed in <see cref="DroppedOptionMetadata"/>; the capability is always kept.</summary>
    public CapabilityAvailabilityBuilder OpenEnum(
        string key, bool controllable, IEnumerable<string>? options, IEnumerable<CapabilityOption>? optionMetadata)
    {
        var entry = ResolveAndCheck(key, CapabilityKind.OpenEnum);

        var optionTokens = NamedOptions(options);

        return Add(new CapabilityAvailability(
            entry.Key, CapabilityKind.OpenEnum, controllable, entry.Label,
            AllowedTokens: optionTokens.Count > 0 ? optionTokens : null)
        {
            Options = FilteredOptions(key, optionTokens, optionMetadata),
        });
    }

    /// <summary>Declares the options a <see cref="CapabilityKind.TokenSet"/> offers, of which several may be chosen
    /// at once. Free device strings written through WITHOUT catalog-subset validation, exactly as <see cref="OpenEnum(string, bool, IEnumerable{string})"/>.</summary>
    public CapabilityAvailabilityBuilder TokenSet(string key, bool controllable, IEnumerable<string>? options) =>
        TokenSet(key, controllable, options, optionMetadata: null);

    /// <summary><see cref="TokenSet(string, bool, IEnumerable{string})"/> plus per-option source ids and meaning, filtered
    /// exactly as the <see cref="OpenEnum(string, bool, IEnumerable{string}, IEnumerable{CapabilityOption})"/> overload.</summary>
    public CapabilityAvailabilityBuilder TokenSet(
        string key, bool controllable, IEnumerable<string>? options, IEnumerable<CapabilityOption>? optionMetadata)
    {
        var entry = ResolveAndCheck(key, CapabilityKind.TokenSet);

        var optionTokens = NamedOptions(options);

        return Add(new CapabilityAvailability(
            entry.Key, CapabilityKind.TokenSet, controllable, entry.Label,
            AllowedTokens: optionTokens.Count > 0 ? optionTokens : null)
        {
            Options = FilteredOptions(key, optionTokens, optionMetadata),
        });
    }

    /// <summary>Builds the immutable descriptor, capabilities in declaration order.</summary>
    public CapabilityAvailabilityDescriptor Build() =>
        new(_deviceType, _capabilities.ToArray());

    private CanonicalCapabilityDescriptor ResolveAndCheck(string key, CapabilityKind declaredKind)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (!_catalogByKey.TryGetValue(key, out var entry))
        {
            throw new ArgumentException(
                $"'{key}' is not a canonical capability of device type '{_deviceType}' " +
                $"(known keys: {string.Join(", ", _catalogByKey.Keys)}). A descriptor may only declare keys " +
                "the generated catalog defines — never an invented or vendor key.",
                nameof(key));
        }

        if (entry.Kind != declaredKind)
        {
            throw new ArgumentException(
                $"Capability '{key}' is a {entry.Kind} in the catalog, but was declared as {declaredKind}. " +
                $"Use the {entry.Kind}(...) method for this key.",
                nameof(key));
        }

        if (!_declaredKeys.Add(key))
        {
            throw new ArgumentException(
                $"Capability '{key}' is already declared on this descriptor; each key may appear at most once.",
                nameof(key));
        }

        return entry;
    }

    private CapabilityAvailabilityBuilder Add(CapabilityAvailability capability)
    {
        _capabilities.Add(capability);
        return this;
    }

    private IReadOnlyList<CapabilityOption>? FilteredOptions(
        string key, IReadOnlyCollection<string> allowedTokens, IEnumerable<CapabilityOption>? optionMetadata)
    {
        if (optionMetadata is null)
        {
            return null;
        }

        var reasons = new List<string>();
        var result = CapabilityOptionsFilter.Apply(key, allowedTokens, optionMetadata, reasons);
        if (reasons.Count > 0)
        {
            _droppedOptionMetadata.Add($"{key}: {string.Join("; ", reasons)}");
        }

        return result;
    }

    private static List<string> NamedOptions(IEnumerable<string>? options)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in options ?? [])
        {
            if (!string.IsNullOrWhiteSpace(option) && seen.Add(option))
            {
                result.Add(option);
            }
        }

        return result;
    }

}
