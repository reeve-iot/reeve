using Reeve.Application.Configuration;

namespace Reeve.Infrastructure.Configuration.Features;

internal sealed class TableBackedFeatureConfig<TConfig>(string feature) : IFeatureConfig<TConfig>
    where TConfig : class
{
    public string Feature { get; } = feature;

    public bool IsManaged => false;

    public TConfig? TryGet() => null;

    public void EnsureWritable()
    {
    }
}
