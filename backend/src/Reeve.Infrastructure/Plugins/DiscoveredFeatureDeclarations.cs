using Reeve.Contracts.Devices.Canonical.Generated;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.Building;

using CapabilityAvailabilityDescriptor = Reeve.Contracts.Devices.Canonical.CapabilityAvailabilityDescriptor;
using CanonicalDeviceType = Reeve.Contracts.Devices.Canonical.DeviceType;
using ChannelDeclaration = Reeve.Contracts.Devices.Canonical.ChannelDeclaration;

namespace Reeve.Infrastructure.Plugins;

internal sealed class DiscoveredFeatureDeclarations(CanonicalDeviceType deviceType)
{
    private readonly CapabilityAvailabilityBuilder builder = CanonicalAvailability.For(deviceType);

    public IReadOnlyList<string> DroppedOptionMetadata => builder.DroppedOptionMetadata;

    public CapabilityAvailabilityDescriptor Build() => builder.Build();

    public DiscoveredFeatureDeclarations Toggle(string key, DiscoveredToggleFeature? feature)
    {
        if (feature is not null) builder.Toggle(key, feature.IsControllable);
        return this;
    }

    public DiscoveredFeatureDeclarations RequiredToggle(string key, DiscoveredToggleFeature? feature) =>
        Toggle(key, Required(key, feature));

    public DiscoveredFeatureDeclarations RequiredNumber(string key, DiscoveredNumericFeature? feature) =>
        Number(key, Required(key, feature));

    public DiscoveredFeatureDeclarations RequiredEnum(string key, DiscoveredEnumFeature? feature) =>
        Enum(key, Required(key, feature));

    public DiscoveredFeatureDeclarations Number(string key, DiscoveredNumericFeature? feature) =>
        feature is null ? this : Number(key, feature, feature.IsControllable);

    public DiscoveredFeatureDeclarations ReadOnlyNumber(string key, DiscoveredNumericFeature? feature) =>
        feature is null ? this : Number(key, feature, controllable: false);

    public DiscoveredFeatureDeclarations Enum(string key, DiscoveredEnumFeature? feature) =>
        feature is null ? this : Enum(key, feature, feature.IsControllable);

    public DiscoveredFeatureDeclarations ReadOnlyEnum(string key, DiscoveredEnumFeature? feature) =>
        feature is null ? this : Enum(key, feature, controllable: false);

    public DiscoveredFeatureDeclarations OpenEnum(string key, DiscoveredEnumFeature? feature)
    {
        if (feature is not null) builder.OpenEnum(key, feature.IsControllable, feature.AllowedValues);
        return this;
    }

    public DiscoveredFeatureDeclarations OpenEnumWithOptions(string key, DiscoveredEnumFeature? feature) =>
        feature is null ? this : OpenEnumWithOptions(key, feature, feature.IsControllable);

    public DiscoveredFeatureDeclarations ReadOnlyOpenEnumWithOptions(string key, DiscoveredEnumFeature? feature) =>
        feature is null ? this : OpenEnumWithOptions(key, feature, controllable: false);

    public DiscoveredFeatureDeclarations TokenSet(string key, DiscoveredTokenSetFeature? feature)
    {
        if (feature is not null) builder.TokenSet(key, feature.IsControllable, feature.AllowedValues, feature.Options);
        return this;
    }

    public DiscoveredFeatureDeclarations Text(string key, DiscoveredTextFeature? feature)
    {
        if (feature is not null) builder.Text(key, feature.IsControllable);
        return this;
    }

    public DiscoveredFeatureDeclarations ReadOnlyText(string key, DiscoveredTextFeature? feature)
    {
        if (feature is not null) builder.Text(key, false);
        return this;
    }

    public DiscoveredFeatureDeclarations Color(string key, DiscoveredColorFeature? feature)
    {
        if (feature is not null) builder.Color(key, feature.IsControllable);
        return this;
    }

    public DiscoveredFeatureDeclarations Channels(string key, IReadOnlyCollection<DiscoveredSwitchChannel> channels)
    {
        if (channels.Count > 0)
        {
            var declarations = channels.Select(channel => channel.ToChannelDeclaration()).ToArray();
            builder.Channels(key, AnyControllable(declarations), declarations);
        }
        return this;
    }

    public DiscoveredFeatureDeclarations ApplianceChannels(string key, IReadOnlyList<DiscoveredApplianceChannel>? channels)
    {
        if (channels is { Count: > 0 })
        {
            var declarations = channels.Select(channel => channel.ToChannelDeclaration()).ToArray();
            builder.Channels(key, AnyControllable(declarations), declarations);
        }
        return this;
    }

    private static bool AnyControllable(IEnumerable<ChannelDeclaration> declarations) =>
        declarations.Any(declaration => declaration.Members is { } members
            ? members.Any(member => member.Controllable)
            : declaration.Controllable);

    public DiscoveredFeatureDeclarations ReadOnlyChannels(string key, IReadOnlyList<DiscoveredSceneControllerChannel>? channels)
    {
        if (channels is { Count: > 0 })
        {
            builder.Channels(key, false,
                channels.Select(channel => new ChannelDeclaration(channel.Index, channel.SourceId, channel.Name, Controllable: false)));
        }
        return this;
    }

    private DiscoveredFeatureDeclarations Number(string key, DiscoveredNumericFeature feature, bool controllable)
    {
        builder.Number(key, controllable, feature.MinValue, feature.MaxValue, feature.Step);
        return this;
    }

    private DiscoveredFeatureDeclarations Enum(string key, DiscoveredEnumFeature feature, bool controllable)
    {
        builder.Enum(key, controllable, NarrowedTokens(key, feature));
        return this;
    }

    private DiscoveredFeatureDeclarations OpenEnumWithOptions(string key, DiscoveredEnumFeature feature, bool controllable)
    {
        builder.OpenEnum(key, controllable, feature.AllowedValues, feature.Options);
        return this;
    }

    private T Required<T>(string key, T? feature) where T : class =>
        feature ?? throw new ArgumentException(
            $"The discovered {deviceType} device reports no '{key}' feature, which every {deviceType} must declare; the plugin has to report it.",
            nameof(feature));

    private IReadOnlyList<string> NarrowedTokens(string key, DiscoveredEnumFeature feature)
    {
        var canonical = CanonicalTokens(key);
        var reported = new HashSet<string>(feature.AllowedValues, StringComparer.Ordinal);
        var narrowed = canonical.Where(reported.Contains).ToArray();
        return narrowed.Length > 0 ? narrowed : canonical;
    }

    private IReadOnlyList<string> CanonicalTokens(string key)
    {
        var entry = CanonicalCapabilityCatalog.All[deviceType].First(d => d.Key == key);
        return entry.AllowedTokens
            ?? throw new InvalidOperationException(
                $"Catalog Enum capability '{key}' ({deviceType}) has no token set — the catalog is malformed.");
    }
}
