using Reeve.Application.Configuration;

namespace Reeve.Infrastructure.Configuration.Managed;

public sealed class ManagedFeatureSet(IEnumerable<string> keys) : IManagedFeatures
{
    public static ManagedFeatureSet None { get; } = new([]);

    public IReadOnlyCollection<string> Keys { get; } = keys.Order(StringComparer.Ordinal).ToArray();
}

internal sealed record ManagedFeatureKey(string Feature, string Section);
