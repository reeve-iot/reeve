using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;

namespace Reeve.Infrastructure.Applications;

public static class ApplicationProductImages
{
    public const string MatterBridgeComponent = "matter-bridge";

    public const string MatterBridgeRef = "ghcr.io/reeve-iot/reeve-matter-bridge";

    public const string PluginPoolComponent = "plugin-pool";

    public const string PluginPoolRef = "ghcr.io/reeve-iot/reeve-plugin-pool";

    public const string MediaPlaneComponent = "media-plane";

    public const string MediaPlaneRef = "ghcr.io/reeve-iot/reeve-media-plane";

    public static void Apply(ProductImageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Default(options, MatterBridgeComponent, MatterBridgeRef);
        Default(options, PluginPoolComponent, PluginPoolRef);
        Default(options, MediaPlaneComponent, MediaPlaneRef);
    }

    private static void Default(ProductImageOptions options, string component, string reference)
    {
        var entry = options.Get(component);
        if (entry is null)
        {
            entry = new ProductImageEntry();
            options.Components[component] = entry;
        }

        entry.Ref = string.IsNullOrWhiteSpace(entry.Ref) ? reference : entry.Ref;
        entry.Tag = string.IsNullOrWhiteSpace(entry.Tag) && string.IsNullOrWhiteSpace(entry.Digest) ? HostVersion.Current : entry.Tag;
    }
}
