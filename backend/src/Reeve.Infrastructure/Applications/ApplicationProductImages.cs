using Reeve.Infrastructure.Plugins;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;

namespace Reeve.Infrastructure.Applications;

public static class ApplicationProductImages
{
    public const string MatterBridgeComponent = "matter-bridge";

    public const string MatterBridgeRef = "ghcr.io/reeve-iot/reeve-matter-bridge";

    public static void Apply(ProductImageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var entry = options.Get(MatterBridgeComponent);
        if (entry is null)
        {
            entry = new ProductImageEntry();
            options.Components[MatterBridgeComponent] = entry;
        }

        entry.Ref = string.IsNullOrWhiteSpace(entry.Ref) ? MatterBridgeRef : entry.Ref;
        entry.Tag = string.IsNullOrWhiteSpace(entry.Tag) && string.IsNullOrWhiteSpace(entry.Digest) ? HostVersion.Current : entry.Tag;
    }
}
